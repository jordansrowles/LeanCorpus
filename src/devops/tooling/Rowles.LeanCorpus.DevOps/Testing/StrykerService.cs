using System.Text.Json.Nodes;
using Rowles.LeanCorpus.DevOps.Commands;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Testing;

internal sealed class StrykerService(IProcessRunner runner, TextWriter output)
{
    internal async Task<CommandResult> ExecuteAsync(string root, StrykerCommandOptions options, CancellationToken token)
    {
        string directory = Path.Combine(root, "src", "devops", "tests", "Rowles.LeanCorpus.Tests.Core");
        string config = Path.Combine(directory, "stryker-config.json");
        var profile = JsonNode.Parse(await File.ReadAllTextAsync(config, token))?["stryker-config"];
        if (profile?["project"]?.GetValue<string>() != "Rowles.LeanCorpus.csproj" ||
            profile["test-runner"]?.GetValue<string>() != "mtp" ||
            profile["test-case-filter"]?.GetValue<string>() != "Scope=Mutation" ||
            profile["coverage-analysis"]?.GetValue<string>() != "perTest" ||
            profile["concurrency"]?.GetValue<int>() != 2 ||
            profile["mutate"] is not JsonArray { Count: > 0 } patterns)
            return new(OutcomeKind.ValidationFailure, "The critical profile must retain the scoped ADR006 settings.");

        var files = new List<string>();
        foreach (var item in patterns)
        {
            string pattern = item?.GetValue<string>() ?? "";
            if (!pattern.StartsWith("**/", StringComparison.Ordinal) || !pattern.EndsWith(".cs", StringComparison.Ordinal) ||
                pattern[3..].IndexOfAny(['*', '?', '[', ']', '{', '}']) >= 0 ||
                !File.Exists(Path.Combine(root, "src", "core", "Rowles.LeanCorpus", pattern[3..])))
                return new(OutcomeKind.ValidationFailure, $"Invalid or missing Core profile file '{pattern}'.");
            files.Add(pattern[3..]);
        }
        if (options.List)
            return new(OutcomeKind.Success, string.Join(Environment.NewLine, files));
        if (options.All == (options.File is not null))
            return new(OutcomeKind.ValidationFailure, "Choose either --file <path> or --all. Use 'stryker list' to see valid paths.");

        var arguments = new List<string> { "tool", "exec", "dotnet-stryker@5.2.0", "--", "--skip-version-check" };
        if (options.File is { } file)
        {
            string path = file.Replace(Path.DirectorySeparatorChar, '/');
            if (!files.Contains(path, StringComparer.Ordinal))
                return new(OutcomeKind.ValidationFailure, $"'{file}' is outside the critical profile. Use 'stryker list' to see valid paths.");
            arguments.AddRange(["--mutate", "**/" + path]);
        }
        if (options.Serial) arguments.AddRange(["--concurrency", "1"]);
        string run = Path.Combine(root, "artifacts", "stryker", "runs", Guid.NewGuid().ToString("N"));
        arguments.AddRange(["--output", run]);
        if (options.DryRun)
            return new(OutcomeKind.Success, $"Working directory: {directory}{Environment.NewLine}dotnet {string.Join(' ', arguments)}");

        output.WriteLine($"Running the Core mutation profile. Logs and reports: {run}");
        var result = await runner.RunAsync(new ProcessRequest
        {
            ExecutablePath = "dotnet",
            Arguments = arguments,
            WorkingDirectory = directory,
            StandardOutputLogPath = Path.Combine(run, "stdout.log"),
            StandardErrorLogPath = Path.Combine(run, "stderr.log"),
            ProgressInterval = TimeSpan.FromSeconds(30),
            Progress = progress => output.WriteLine($"Stryker elapsed {progress.Elapsed:hh\\:mm\\:ss} {progress.LastStandardOutputLine}")
        }, token);
        return new(result.Outcome, $"Stryker {result.Outcome}. Logs and reports: {run}", result.RawExitCode, result.Failure);
    }
}
