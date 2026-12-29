using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LibGit2Sharp;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Reporting;

internal sealed partial class ReportService(IProcessRunner processRunner, Action<string>? progress = null)
{
    private static readonly Regex AotHostilePattern = new(
        @"\b(dynamic|MakeGenericType|MakeGenericMethod|Assembly\.Load|Marshal\.|Activator\.CreateInstance|Type\.GetType|GetConstructor|GetMethod|Reflection\.Emit)\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexMatchTimeoutPolicy.MatchTimeout);

    private static readonly Regex ConventionalPattern = new(
        @"^(feat|fix|chore|docs|test|refactor|perf|build|ci|style|revert)(\([^)]*\))?!?:",
        RegexOptions.CultureInvariant | RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexMatchTimeoutPolicy.MatchTimeout);
    private const long LargeFileThresholdBytes = 500 * 1024;
    private const int CoChangeMaximumFiles = 20;
    private const int CoChangeMinimumCount = 2;
    private const int RecentWindowDays = 30;
    private static readonly JsonSerializerOptions ReportJsonOptions = new() { WriteIndented = true };

    public async Task<ReportExecutionResult> GenerateAsync(ReportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!RepositoryReportGroupCatalog.TryParse(request.Group, out var group))
        {
            return Invalid(request, $"Unknown report group '{request.Group}'. Valid groups: {string.Join(", ", RepositoryReportGroupCatalog.Names)}.");
        }
        var groupName = RepositoryReportGroupCatalog.GetName(group);
        if (request.Top is < 1 or > 1000)
        {
            return Invalid(request, "Report --top must be between 1 and 1000.");
        }
        if (request.Path is { Length: 0 })
        {
            return Invalid(request, "Report --path must not be empty.");
        }

        var root = Path.GetFullPath(request.Checkout.RepositoryRoot);
        var artifactPaths = new ArtifactPaths(root);
        var runStore = new ArtifactRunStore(artifactPaths, runCategory: "report");
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["group"] = groupName,
            ["top"] = request.Top.ToString(CultureInfo.InvariantCulture),
            ["strict"] = request.Strict.ToString(CultureInfo.InvariantCulture)
        };
        if (request.Path is not null)
        {
            inputs["path"] = request.Path;
        }

        RunManifest? manifest = null;
        GitCommandContext? git = null;
        ReportProcessRunner? processes = null;
        var startedUtc = DateTimeOffset.UtcNow;
        var elapsed = Stopwatch.StartNew();
        try
        {
            using var repository = new LibGit2Sharp.Repository(root);
            var repositorySnapshot = CreateRepositorySnapshot(repository);
            _ = await runStore.ReadAllAsync(cancellationToken).ConfigureAwait(false);
            manifest = await runStore.StartAsync("report", inputs, cancellationToken: cancellationToken).ConfigureAwait(false);
            var runDirectory = artifactPaths.GetRunDirectory("report", manifest.RunId);
            Directory.CreateDirectory(runDirectory);
            processes = new ReportProcessRunner(processRunner, runDirectory);
            git = new GitCommandContext(processes, request.Checkout, runDirectory, progress);

            var sourceCommit = repositorySnapshot.Head;
            var sourceBranch = repositorySnapshot.Branch;
            var sourceDirty = repositorySnapshot.Dirty;
            manifest = await runStore.UpdateRunningAsync(
                manifest,
                sourceCommit,
                sourceBranch,
                sourceDirty,
                toolVersions: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["LibGit2Sharp"] = typeof(LibGit2Sharp.Repository).Assembly.GetName().Version?.ToString() ?? "unknown"
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var started = DateTimeOffset.UtcNow;
            var sections = new JsonObject();
            GitHistory? history = null;
            IReadOnlyList<TrackedFile>? tree = null;
            if (group is RepositoryReportGroup.All or RepositoryReportGroup.Git or RepositoryReportGroup.Files)
            {
                history = await ReadGitHistoryAsync(git, cancellationToken).ConfigureAwait(false);
            }
            if (group is RepositoryReportGroup.All or RepositoryReportGroup.Files)
            {
                tree = await ReadTrackedFilesAsync(git, cancellationToken).ConfigureAwait(false);
            }
            if (group is RepositoryReportGroup.All or RepositoryReportGroup.Git)
            {
                sections["Git"] = await BuildGitReportAsync(repositorySnapshot, git, history!, request.Top, cancellationToken).ConfigureAwait(false);
            }
            if (group is RepositoryReportGroup.All or RepositoryReportGroup.Files)
            {
                sections["Files"] = BuildFileReport(history!, tree!, request.Path, request.Top);
            }
            if (group is RepositoryReportGroup.All or RepositoryReportGroup.Code)
            {
                sections["Code"] = await BuildCodeReportAsync(git, request.Path, request.Top, cancellationToken).ConfigureAwait(false);
            }

            var violations = CountStrictViolations(sections);
            var outcome = request.Strict && violations > 0 ? OutcomeKind.CommandFailure : OutcomeKind.Success;
            var ended = DateTimeOffset.UtcNow;
            elapsed.Stop();
            var document = CreateDocument(manifest, request, groupName, sourceCommit, sourceBranch, sourceDirty,
                outcome, started, ended, elapsed.Elapsed, sections, violations, errors: [], processes,
                warnings: CollectWarnings(sections));
            var reportPath = Path.Combine(runDirectory, "report.json");
            await WriteJsonAtomicallyAsync(reportPath, document, cancellationToken).ConfigureAwait(false);
            var logReferences = processes.LogReferences;
            var finished = await runStore.FinishAsync(
                manifest,
                outcome == OutcomeKind.Success ? RunState.Succeeded : RunState.Failed,
                artifacts: logReferences.Append(Path.GetRelativePath(runDirectory, reportPath)),
                failure: outcome == OutcomeKind.Success ? null : $"{violations} strict report violation(s) were found.",
                cancellationToken: cancellationToken,
                childExitCodes: processes.ChildExitCodes).ConfigureAwait(false);
            _ = finished;
            return new ReportExecutionResult(
                new CommandResult(outcome, outcome == OutcomeKind.Success
                    ? $"Repository report generated. Run evidence: {runDirectory}"
                    : $"{violations} strict report violation(s) were found.", Details: runDirectory),
                document,
                runDirectory);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            elapsed.Stop();
            var runDirectory = manifest is null ? null : artifactPaths.GetRunDirectory("report", manifest.RunId);
            var document = manifest is null ? ErrorDocument(OutcomeKind.Cancelled, "Report generation was cancelled.", request) :
                CreateDocument(manifest, request, groupName, manifest.SourceCommit, manifest.SourceBranch, manifest.SourceDirty,
                    OutcomeKind.Cancelled, startedUtc, DateTimeOffset.UtcNow, elapsed.Elapsed, new JsonObject(), 0,
                    ["Report generation was cancelled."], processes);
            if (manifest is not null)
            {
                if (runDirectory is not null)
                {
                    try
                    {
                        await WriteJsonAtomicallyAsync(Path.Combine(runDirectory, "report.json"), document, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception writeException) when (writeException is IOException or UnauthorizedAccessException)
                    {
                    }
                }
                await runStore.FinishAsync(manifest, RunState.Cancelled,
                    artifacts: processes?.LogReferences.Append("report.json"),
                    failure: "Report generation was cancelled.",
                    cancellationToken: CancellationToken.None,
                    childExitCodes: processes?.ChildExitCodes).ConfigureAwait(false);
            }
            return new ReportExecutionResult(new CommandResult(OutcomeKind.Cancelled, "Report generation was cancelled."), document, runDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or Win32Exception or LibGit2SharpException or JsonException)
        {
            elapsed.Stop();
            var message = $"Could not generate the repository report: {exception.Message}";
            var outcome = cancellationToken.IsCancellationRequested || processes?.LatestOutcome == OutcomeKind.Cancelled
                ? OutcomeKind.Cancelled
                : processes?.LatestOutcome == OutcomeKind.Timeout ? OutcomeKind.Timeout : OutcomeKind.InfrastructureFailure;
            var terminalState = outcome switch
            {
                OutcomeKind.Cancelled => RunState.Cancelled,
                OutcomeKind.Timeout => RunState.TimedOut,
                _ => RunState.Failed
            };
            var runDirectory = manifest is null ? null : artifactPaths.GetRunDirectory("report", manifest.RunId);
            var document = manifest is null ? ErrorDocument(outcome, message, request) :
                CreateDocument(manifest, request, groupName, manifest.SourceCommit, manifest.SourceBranch, manifest.SourceDirty,
                    outcome, startedUtc, DateTimeOffset.UtcNow, elapsed.Elapsed, new JsonObject(), 0, [message], processes);
            if (manifest is not null)
            {
                if (runDirectory is not null)
                {
                    try
                    {
                        var reportPath = Path.Combine(runDirectory, "report.json");
                        await WriteJsonAtomicallyAsync(reportPath, document, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception writeException) when (writeException is IOException or UnauthorizedAccessException)
                    {
                        message += $" Report evidence could not be written: {writeException.Message}";
                    }
                }
                await runStore.FinishAsync(manifest, terminalState,
                    artifacts: processes?.LogReferences.Append("report.json"),
                    failure: message,
                    cancellationToken: CancellationToken.None,
                    childExitCodes: processes?.ChildExitCodes).ConfigureAwait(false);
            }
            return new ReportExecutionResult(new CommandResult(outcome, message, Details: runDirectory), document, runDirectory);
        }
    }

    private static ReportExecutionResult Invalid(ReportRequest request, string message)
        => new(new CommandResult(OutcomeKind.ValidationFailure, message), ErrorDocument(OutcomeKind.ValidationFailure, message, request), null);

    private static JsonObject ErrorDocument(OutcomeKind outcome, string message, ReportRequest? request = null)
    {
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["contractVersion"] = 1,
            ["command"] = "report",
            ["runId"] = null,
            ["sourceIdentity"] = null,
            ["requestSummary"] = request is null ? null : new JsonObject
            {
                ["group"] = request.Group.Trim().ToLowerInvariant(),
                ["top"] = request.Top,
                ["path"] = request.Path,
                ["strict"] = request.Strict
            },
            ["state"] = GetStateName(outcome),
            ["outcome"] = outcome.ToString(),
            ["startedUtc"] = now,
            ["endedUtc"] = now,
            ["elapsedMs"] = 0,
            ["childAttempts"] = new JsonArray(),
            ["logRefs"] = new JsonArray(),
            ["artifactRefs"] = new JsonArray(),
            ["warnings"] = new JsonArray(),
            ["errors"] = new JsonArray(message)
        };
    }

    private static JsonObject CreateDocument(
        RunManifest manifest,
        ReportRequest request,
        string group,
        string? sourceCommit,
        string? sourceBranch,
        bool sourceDirty,
        OutcomeKind outcome,
        DateTimeOffset started,
        DateTimeOffset ended,
        TimeSpan elapsed,
        JsonObject sections,
        int violations,
        IReadOnlyList<string> errors,
        ReportProcessRunner? processes,
        IReadOnlyList<string>? warnings = null)
        => new()
        {
            ["contractVersion"] = 1,
            ["command"] = "report",
            ["runId"] = manifest.RunId.ToString("D"),
            ["sourceIdentity"] = new JsonObject
            {
                ["commit"] = sourceCommit,
                ["branch"] = sourceBranch,
                ["dirty"] = sourceDirty
            },
            ["requestSummary"] = new JsonObject
            {
                ["group"] = group,
                ["top"] = request.Top,
                ["path"] = request.Path,
                ["strict"] = request.Strict
            },
            ["state"] = GetStateName(outcome),
            ["outcome"] = outcome.ToString(),
            ["startedUtc"] = started.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["endedUtc"] = ended.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["elapsedMs"] = (long)elapsed.TotalMilliseconds,
            ["strictViolationCount"] = violations,
            ["childAttempts"] = processes?.ToJsonArray() ?? new JsonArray(),
            ["logRefs"] = ToJsonArray(processes?.LogReferences ?? []),
            ["artifactRefs"] = ToJsonArray((processes?.LogReferences ?? []).Append("report.json")),
            ["report"] = sections,
            ["warnings"] = ToJsonArray(warnings ?? []),
            ["errors"] = new JsonArray(errors.Select(error => (JsonNode?)JsonValue.Create(error)).ToArray())
        };

    private static JsonArray ToJsonArray(IEnumerable<string> values)
        => new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());

    private static IReadOnlyList<string> CollectWarnings(JsonObject sections)
    {
        var warnings = new List<string>();
        if (sections["Git"] is JsonObject git && git["Overview"] is JsonObject overview)
        {
            if (overview["HistoryComplete"]?.GetValue<bool>() == false && overview["HistoryNote"]?.GetValue<string>() is { Length: > 0 } historyNote)
            {
                warnings.Add(historyNote);
            }
            if (overview["RenameAnalysisNote"]?.GetValue<string>() is { Length: > 0 } renameNote)
            {
                warnings.Add(renameNote);
            }
        }
        if (sections.ContainsKey("Code"))
        {
            warnings.Add("C# syntax counts are structural indicators and do not prove runtime or reflection behaviour.");
        }
        return warnings;
    }

    private static string GetStateName(OutcomeKind outcome)
        => outcome switch
        {
            OutcomeKind.Success => "succeeded",
            OutcomeKind.Cancelled => "cancelled",
            OutcomeKind.Timeout => "timedOut",
            _ => "failed"
        };

    private static async Task WriteJsonAtomicallyAsync(string path, JsonObject document, CancellationToken cancellationToken)
    {
        var writer = new AtomicFileWriter();
        await writer.WriteReplaceAsync(path, JsonSerializer.SerializeToUtf8Bytes(document, ReportJsonOptions), cancellationToken).ConfigureAwait(false);
    }

    private static int CountStrictViolations(JsonObject sections)
    {
        var violations = 0;
        if (sections["Files"]?["Illegal"]?["ViolationCount"]?.GetValue<int>() is { } illegal)
        {
            violations += illegal > 0 ? 1 : 0;
        }
        if (sections["Code"]?["GodClasses"]?["SevereCount"]?.GetValue<int>() is { } severe && severe > 0)
        {
            violations++;
        }
        if (sections["Code"]?["AotHygiene"]?["AotFiles"] is JsonArray aotFiles && aotFiles.Count > 0)
        {
            violations++;
        }
        return violations;
    }

    private static JsonObject ToJsonObject<T>(T value)
        => JsonSerializer.SerializeToNode(value, ReportJsonOptions) as JsonObject ?? throw new InvalidOperationException("The report serializer did not produce an object.");

    private readonly record struct FilePair(string Left, string Right)
    {
        public static FilePair Create(string left, string right) => StringComparer.Ordinal.Compare(left, right) <= 0 ? new FilePair(left, right) : new FilePair(right, left);
    }

    private sealed record Contributor(string Email, string Name, int Commits);

    private sealed record RepositoryStatusEntry(string Path, string State);

    private sealed record GitRepositorySnapshot(
        string? Head,
        string Branch,
        bool Dirty,
        RepositoryStatusEntry[] Status,
        string[] Branches,
        string[] Tags);

    private sealed record TrackedFile(string Path, long Size);

    private sealed record FileHistoryRow(string Path, int Touches, DateTimeOffset First, DateTimeOffset Last);

    private sealed record SyntaxType(string Name, string Kind, string Namespace, bool Partial);

    private static StringComparer ProjectPathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static string ResolveProjectReference(string repositoryRoot, string projectPath, string reference)
    {
        var projectDirectory = Path.GetDirectoryName(projectPath) ?? repositoryRoot;
        var normalised = reference.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(projectDirectory, normalised));
        return Path.GetRelativePath(repositoryRoot, fullPath).Replace('\\', '/');
    }

    /// <param name="Path">Repository-relative project path with forward slashes; the unique key.</param>
    /// <param name="Name">Project file name without extension, for display only.</param>
    /// <param name="References">Repository-relative paths of referenced projects.</param>
    private sealed record ProjectDependency(string Path, string Name, string[] References, int PackageCount);

    private sealed record GitHistory(Dictionary<string, FileHistory> Files, List<DateTimeOffset> CommitDates, Dictionary<FilePair, int> CoChange);

    private sealed class FileHistory
    {
        public int Count { get; set; }
        public DateTimeOffset First { get; set; }
        public DateTimeOffset Last { get; set; }
        public int Added { get; set; }
        public int Deleted { get; set; }
        public int Recent { get; set; }

        public FileHistory Clone() => new() { Count = Count, First = First, Last = Last, Added = Added, Deleted = Deleted, Recent = Recent };
    }

    private sealed record CodeFileAnalysis(
        string Path,
        int Lines,
        bool HasBom,
        bool HasCrlf,
        bool HasTrailingWhitespace,
        bool HasTabs,
        string[] AotMatches,
        SyntaxType[] Types,
        int MethodCount,
        int DynamicTypeCount);
}
