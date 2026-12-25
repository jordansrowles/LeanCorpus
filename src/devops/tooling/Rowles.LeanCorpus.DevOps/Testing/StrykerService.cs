using System.Globalization;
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
        if (options.Concurrency is < 1 || options.Serial && options.Concurrency is not null)
            return new(OutcomeKind.ValidationFailure, "Use either --serial or --concurrency with at least one worker.");
        if (options.Chaos && options.Area is null)
            return new(OutcomeKind.ValidationFailure, "Use --chaos with --area <name>.");
        if (options.Area is null && options.All == (options.File is not null) || options.Area is not null && options.All)
            return new(OutcomeKind.ValidationFailure, "Choose --file <path>, --all or --area <name>. Use 'stryker list' to see the critical profile's paths.");

        string run = Path.Combine(root, "artifacts", "stryker", "runs", Guid.NewGuid().ToString("N"));
        var arguments = new List<string> { "tool", "exec", "dotnet-stryker@5.2.0", "--", "--skip-version-check" };
        string? areaConfig = null;
        string summary = "";
        if (options.Area is { } name)
        {
            if (StrykerArea.Find(name) is not { } area)
                return new(OutcomeKind.ValidationFailure, $"Unknown area '{name}'. Choose one of: {string.Join(", ", StrykerArea.Names)}.");
            if (options.Chaos)
            {
                if (area.WithChaos() is not { } withChaos)
                    return new(OutcomeKind.ValidationFailure, $"The {area.Name} area has no chaos tests to add.");
                area = withChaos;
            }
            var selected = area.Files(root);
            if (options.File is { } paths)
            {
                var chosen = new HashSet<string>(StringComparer.Ordinal);
                foreach (string path in paths.Split(',', StringSplitOptions.TrimEntries))
                {
                    string wanted = path.Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/');
                    var matches = selected.Where(item => item == wanted || item.StartsWith(wanted + "/", StringComparison.Ordinal)).ToArray();
                    if (wanted.Length == 0 || matches.Length == 0)
                        return new(OutcomeKind.ValidationFailure, $"'{path}' is not a file or folder in the {area.Name} area.");
                    chosen.UnionWith(matches);
                }
                selected = [.. selected.Where(chosen.Contains)];
            }
            directory = Path.Combine(root, area.TestProject);
            areaConfig = CreateAreaConfig(profile, area, selected);
            arguments.AddRange(["--config-file", Path.GetRelativePath(directory, Path.Combine(run, "stryker-config.json"))]);
            summary = $"{Environment.NewLine}{area.Name}: {selected.Count} files, tests: {area.TestFilter}";
        }
        else if (options.File is { } file)
        {
            string path = file.Replace(Path.DirectorySeparatorChar, '/');
            if (!files.Contains(path, StringComparer.Ordinal))
                return new(OutcomeKind.ValidationFailure, $"'{file}' is outside the critical profile. Use 'stryker list' to see valid paths.");
            arguments.AddRange(["--mutate", "**/" + path]);
        }
        if ((options.Serial ? 1 : options.Concurrency) is { } workers)
            arguments.AddRange(["--concurrency", workers.ToString(CultureInfo.InvariantCulture)]);
        arguments.AddRange(["--output", run]);
        if (options.DryRun)
            return new(OutcomeKind.Success, $"Working directory: {directory}{Environment.NewLine}dotnet {string.Join(' ', arguments)}{summary}");

        if (areaConfig is not null)
        {
            Directory.CreateDirectory(run);
            await File.WriteAllTextAsync(Path.Combine(run, "stryker-config.json"), areaConfig, token);
        }
        output.WriteLine($"Running {(options.Area is null ? "the critical mutation profile" : "area mutation tests")}. Logs and reports: {run}{summary}");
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

    /// <summary>Copies the critical profile's settings, changing only what is mutated and which tests judge it.</summary>
    private static string CreateAreaConfig(JsonNode profile, StrykerArea area, IReadOnlyList<string> files)
    {
        var settings = profile.DeepClone().AsObject();
        settings["project"] = area.Project;
        settings["mutate"] = new JsonArray([.. files.Select(static file => JsonValue.Create("**/" + file))]);
        settings["test-case-filter"] = area.TestFilter;
        return new JsonObject { ["stryker-config"] = settings }.ToJsonString(new() { WriteIndented = true });
    }
}
