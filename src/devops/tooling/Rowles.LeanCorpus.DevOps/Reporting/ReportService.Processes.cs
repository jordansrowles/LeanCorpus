using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Reporting;

internal sealed partial class ReportService
{
    private sealed record ReportChildAttempt(
        int Sequence,
        string Executable,
        IReadOnlyList<string> Arguments,
        string WorkingDirectory,
        DateTimeOffset StartedUtc,
        DateTimeOffset EndedUtc,
        TimeSpan Duration,
        OutcomeKind Outcome,
        int? RawExitCode,
        double? TimeoutMilliseconds,
        string? StandardOutputLogRef,
        string? StandardErrorLogRef,
        IReadOnlyList<string> StandardOutputTail,
        IReadOnlyList<string> StandardErrorTail,
        string? Failure);

    private sealed class ReportProcessRunner(IProcessRunner inner, string runDirectory) : IProcessRunner
    {
        private readonly object _gate = new();
        private readonly List<ReportChildAttempt> _attempts = [];
        private int _nextSequence;

        public IReadOnlyList<string> LogReferences
        {
            get
            {
                lock (_gate)
                {
                    return _attempts
                        .SelectMany(attempt => new[] { attempt.StandardOutputLogRef, attempt.StandardErrorLogRef })
                        .Where(reference => reference is not null)
                        .Select(reference => reference!)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                }
            }
        }

        public IReadOnlyList<int> ChildExitCodes
        {
            get
            {
                lock (_gate)
                {
                    return _attempts.Where(attempt => attempt.RawExitCode.HasValue)
                        .Select(attempt => attempt.RawExitCode!.Value)
                        .ToArray();
                }
            }
        }

        public OutcomeKind? LatestOutcome
        {
            get
            {
                lock (_gate)
                {
                    return _attempts.Count == 0 ? null : _attempts.MaxBy(attempt => attempt.Sequence)!.Outcome;
                }
            }
        }

        public JsonArray ToJsonArray()
        {
            lock (_gate)
            {
                return new JsonArray(_attempts.OrderBy(attempt => attempt.Sequence).Select(attempt => (JsonNode?)new JsonObject
                {
                    ["executable"] = attempt.Executable,
                    ["arguments"] = ReportService.ToJsonArray(attempt.Arguments),
                    ["workingDirectory"] = attempt.WorkingDirectory,
                    ["environmentOverrideNames"] = new JsonArray(),
                    ["startedUtc"] = attempt.StartedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                    ["endedUtc"] = attempt.EndedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                    ["elapsedMs"] = (long)attempt.Duration.TotalMilliseconds,
                    ["timeoutMs"] = attempt.TimeoutMilliseconds,
                    ["outcome"] = attempt.Outcome.ToString(),
                    ["rawExitCode"] = attempt.RawExitCode,
                    ["standardOutputLogRef"] = attempt.StandardOutputLogRef,
                    ["standardErrorLogRef"] = attempt.StandardErrorLogRef,
                    ["standardOutputTail"] = ReportService.ToJsonArray(attempt.StandardOutputTail),
                    ["standardErrorTail"] = ReportService.ToJsonArray(attempt.StandardErrorTail),
                    ["failure"] = attempt.Failure
                }).ToArray());
            }
        }

        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            var started = DateTimeOffset.UtcNow;
            var stopwatch = Stopwatch.StartNew();
            ProcessResult? result = null;
            Exception? exception = null;
            try
            {
                result = await inner.RunAsync(request, cancellationToken).ConfigureAwait(false);
                return result;
            }
            catch (Exception caught)
            {
                exception = caught;
                throw;
            }
            finally
            {
                stopwatch.Stop();
                var ended = DateTimeOffset.UtcNow;
                var attempt = new ReportChildAttempt(
                    Interlocked.Increment(ref _nextSequence),
                    request.ExecutablePath,
                    RedactArguments(request.Arguments),
                    request.WorkingDirectory,
                    started,
                    ended,
                    result?.Duration ?? stopwatch.Elapsed,
                    result?.Outcome ?? OutcomeKind.InfrastructureFailure,
                    result?.RawExitCode,
                    request.Timeout?.TotalMilliseconds,
                    GetLogReference(request.StandardOutputLogPath),
                    GetLogReference(request.StandardErrorLogPath),
                    result?.StandardOutputTail ?? [],
                    result?.StandardErrorTail ?? [],
                    result?.Failure ?? exception?.Message);
                lock (_gate)
                {
                    _attempts.Add(attempt);
                }
            }
        }

        private string? GetLogReference(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var fullPath = Path.GetFullPath(path);
            var relative = Path.GetRelativePath(runDirectory, fullPath);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                return null;
            }

            return relative.Replace('\\', '/');
        }

        private static IReadOnlyList<string> RedactArguments(IReadOnlyList<string> arguments)
        {
            var redacted = new string[arguments.Count];
            var redactNext = false;
            for (var index = 0; index < arguments.Count; index++)
            {
                var argument = arguments[index];
                if (redactNext)
                {
                    redacted[index] = "<redacted>";
                    redactNext = false;
                    continue;
                }

                var separator = argument.IndexOf('=');
                var key = separator < 0 ? argument : argument[..separator];
                if (!IsSensitiveArgument(key))
                {
                    redacted[index] = argument;
                    continue;
                }

                if (separator >= 0)
                {
                    redacted[index] = $"{key}=<redacted>";
                }
                else
                {
                    redacted[index] = argument;
                    redactNext = true;
                }
            }

            return redacted;
        }

        private static bool IsSensitiveArgument(string argument)
        {
            var key = argument.TrimStart('-', '/').Replace('_', '-').ToLowerInvariant();
            return key.Contains("password", StringComparison.Ordinal) ||
                key.Contains("token", StringComparison.Ordinal) ||
                key.Contains("secret", StringComparison.Ordinal) ||
                key.Contains("credential", StringComparison.Ordinal) ||
                key.Contains("api-key", StringComparison.Ordinal) ||
                key.Contains("apikey", StringComparison.Ordinal) ||
                key.Contains("access-key", StringComparison.Ordinal) ||
                key.Contains("authorization", StringComparison.Ordinal);
        }
    }
}
