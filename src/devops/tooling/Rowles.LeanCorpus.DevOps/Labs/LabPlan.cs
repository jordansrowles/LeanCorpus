using System.Text.Json;
using Rowles.LeanCorpus.Labs;

namespace Rowles.LeanCorpus.DevOps.Labs;

internal sealed record LabPlaylist(int SchemaVersion, string Name, LabReference[] Labs);
internal sealed record LabReference(string Definition);
internal sealed record LabWorkload(string Project, string Framework, string Entrypoint);
internal sealed record LabScenario(string Id, int TimeoutSeconds, Dictionary<string, JsonElement>? Parameters = null);
internal sealed record LabProfile(string Id, Dictionary<string, JsonElement>? RuntimeConfig = null, Dictionary<string, JsonElement>? Parameters = null);
internal sealed record LabStep(string Scenario, string Profile, string? Label = null);
internal sealed record LabDefinition(int SchemaVersion, string Name, LabWorkload Workload, LabScenario[] Scenarios,
    LabProfile[] Profiles, int RepeatBlocks, LabStep[] Sequence, string? SourceRevision = null, string[]? Fixtures = null);
internal sealed record LabPlannedChild(int Ordinal, string DefinitionPath, string Lab, LabWorkload Workload,
    string Scenario, string Profile, string? Label, int TimeoutSeconds,
    Dictionary<string, JsonElement> Parameters, Dictionary<string, JsonElement> RuntimeConfig, Dictionary<string, string> Fixtures);
internal sealed record LabPlan(string Name, string SourceCommit, bool SourceDirty, string SourceFingerprint,
    Dictionary<string, string> Inputs, LabPlannedChild[] Runs)
{
    public long MaximumChildSeconds => Runs.Sum(r => (long)r.TimeoutSeconds);
}

internal static class LabPlanner
{
    public const int MaximumRuns = 10_000;
    public const long MaximumChildSeconds = 7 * 24 * 60 * 60;

    public static LabPlan Resolve(string repositoryRoot, string playlistPath, string commit, bool dirty, string sourceFingerprint)
    {
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        var playlistFile = Path.GetFullPath(playlistPath);
        var playlist = Read<LabPlaylist>(playlistFile, inputs);
        Require(playlist.SchemaVersion == 1, "Unsupported playlist schema version.");
        RequireId(playlist.Name);
        Require(playlist.Labs is { Length: > 0 and <= 100 }, "A playlist requires 1 to 100 lab references.");
        var children = new List<LabPlannedChild>();
        long seconds = 0;
        foreach (var reference in playlist.Labs)
        {
            Require(!string.IsNullOrWhiteSpace(reference?.Definition), "Missing lab definition path.");
            var definitionFile = Path.GetFullPath(reference!.Definition, Path.GetDirectoryName(playlistFile)!);
            var definition = Read<LabDefinition>(definitionFile, inputs);
            Require(definition.SchemaVersion == 1, "Unsupported lab schema version.");
            RequireId(definition.Name);
            Require(definition.SourceRevision is null || definition.SourceRevision == commit, "Lab sourceRevision does not match HEAD.");
            Require(definition.Workload is not null, "Missing workload.");
            var workload = definition.Workload!;
            Require(!Path.IsPathRooted(workload.Project ?? "") && workload.Project?.EndsWith(".csproj", StringComparison.Ordinal) == true,
                "Workload project must be a checkout-relative .csproj path.");
            var project = OwnedPath(repositoryRoot, workload.Project!);
            workload = workload with { Project = Path.GetRelativePath(repositoryRoot, project).Replace('\\', '/') };
            Require(File.Exists(project), $"Missing workload project: {project}");
            Require(workload.Framework is "net10.0" or "net11.0", "Only net10.0 and net11.0 console workloads are supported.");
            Require(!string.IsNullOrWhiteSpace(workload.Entrypoint) && Path.GetFileName(workload.Entrypoint) == workload.Entrypoint &&
                !workload.Entrypoint.Contains('\\') && workload.Entrypoint.EndsWith(".dll", StringComparison.Ordinal), "Entrypoint must be a DLL filename.");
            Require(definition.Scenarios is { Length: > 0 and <= 100 } && definition.Profiles is { Length: > 0 and <= 100 }, "Missing or excessive scenarios/profiles.");
            var scenarios = new Dictionary<string, LabScenario>(StringComparer.Ordinal);
            foreach (var scenario in definition.Scenarios!)
            {
                RequireId(scenario?.Id);
                Require(scenario!.TimeoutSeconds is >= 1 and <= 86_400, "Child timeout must be 1 to 86400 seconds.");
                Require(scenarios.TryAdd(scenario.Id, scenario), $"Duplicate scenario: {scenario.Id}");
                CheckParameters(scenario.Parameters);
            }
            var profiles = new Dictionary<string, LabProfile>(StringComparer.Ordinal);
            foreach (var profile in definition.Profiles!)
            {
                RequireId(profile?.Id);
                Require(profiles.TryAdd(profile!.Id, profile), $"Duplicate profile: {profile.Id}");
                CheckRuntimeConfig(profile.RuntimeConfig);
                CheckParameters(profile.Parameters);
            }
            var fixtures = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var fixture in definition.Fixtures ?? [])
            {
                Require(!string.IsNullOrWhiteSpace(fixture), "Empty fixture path.");
                var path = Path.GetFullPath(fixture, Path.GetDirectoryName(definitionFile)!);
                Require(File.Exists(path), $"Missing fixture: {path}");
                Require(fixtures.TryAdd(path, HashFile(path)), $"Duplicate fixture: {path}");
                inputs[path] = fixtures[path];
            }
            Require(definition.RepeatBlocks is > 0 and <= MaximumRuns && definition.Sequence is { Length: > 0 and <= MaximumRuns }, "Invalid block count or empty/excessive sequence.");
            Require((long)children.Count + (long)definition.RepeatBlocks * definition.Sequence!.Length <= MaximumRuns, "Expanded plan exceeds 10000 children.");
            for (var block = 0; block < definition.RepeatBlocks; block++)
                foreach (var step in definition.Sequence)
                {
                    Require(step is not null && scenarios.ContainsKey(step.Scenario ?? "") && profiles.ContainsKey(step.Profile ?? ""), "Unresolved scenario/profile in sequence.");
                    if (step!.Label is not null) RequireId(step.Label);
                    var scenario = scenarios[step.Scenario!];
                    var profile = profiles[step.Profile!];
                    var parameters = new Dictionary<string, JsonElement>(scenario.Parameters ?? [], StringComparer.Ordinal);
                    foreach (var pair in profile.Parameters ?? []) parameters[pair.Key] = pair.Value;
                    seconds = checked(seconds + scenario.TimeoutSeconds);
                    Require(seconds <= MaximumChildSeconds, "Maximum child budget exceeds seven days.");
                    children.Add(new(children.Count + 1, definitionFile, definition.Name, workload, scenario.Id, profile.Id,
                        step.Label, scenario.TimeoutSeconds, parameters, new(profile.RuntimeConfig ?? []), fixtures));
                }
        }
        return new(playlist.Name, commit, dirty, sourceFingerprint, inputs, children.ToArray());
    }

    public static void CheckRuntimeConfig(Dictionary<string, JsonElement>? config)
    {
        foreach (var (key, value) in config ?? [])
        {
            switch (key)
            {
                case "System.GC.Server":
                case "System.GC.Concurrent":
                    Require(value.ValueKind is JsonValueKind.True or JsonValueKind.False, $"{key} requires a boolean.");
                    break;
                case "System.GC.DynamicAdaptationMode":
                    Require(value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var mode) && mode is 0 or 1, "DATAS mode must be 0 or 1.");
                    break;
                default:
                    throw new InvalidDataException($"Unsupported runtime setting: {key}. V1 supports Server, Concurrent and DynamicAdaptationMode only; stress and hard limits are disabled.");
            }
        }
    }

    public static string OwnedPath(string root, string relative)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        Require(!relative.Split(['/', '\\']).Contains("..", StringComparer.Ordinal), "Path traversal is not allowed.");
        var path = Path.GetFullPath(relative, fullRoot);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        Require(path.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison), "Path escapes its owner.");
        var current = fullRoot;
        foreach (var component in Path.GetRelativePath(fullRoot, path).Split(Path.DirectorySeparatorChar))
        {
            Require(component is not "..", "Path traversal is not allowed.");
            current = Path.Combine(current, component);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(true)?.FullName ?? throw new InvalidDataException("Unresolved link.");
                Require(target.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison), "Link escapes its owner.");
            }
        }
        return path;
    }

    public static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private static T Read<T>(string path, Dictionary<string, string> inputs)
    {
        var result = LabProtocol.Read<T>(path);
        inputs[path] = HashFile(path);
        return result;
    }

    private static void CheckParameters(Dictionary<string, JsonElement>? parameters)
    {
        Require(parameters is null || parameters.Count <= 100, "Too many workload parameters.");
        foreach (var key in parameters is null ? Enumerable.Empty<string>() : parameters.Keys) RequireId(key);
    }

    private static void RequireId(string? value) => Require(!string.IsNullOrWhiteSpace(value) && value.Length <= 100 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'), "IDs must use 1 to 100 ASCII letters, digits, dot, dash or underscore.");
    internal static void Require(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
}
