using System.Text.Json;

namespace Rowles.LeanCorpus.DevOps.Benchmarks;

/// <summary>
/// Collects and validates the Store evidence records a benchmark child wrote (ADR055). Each line of
/// <c>store-evidence/*.ndjson</c> is one workload cell: its commit diagnostics, derived lifecycles and
/// filesystem deltas. A malformed record fails the run, as a malformed result file would.
/// </summary>
internal static class StoreEvidenceFiles
{
    internal const int SchemaVersion = 1;
    internal const string DirectoryName = "store-evidence";

    private static readonly string[] RequiredStrings = ["environmentInstanceId", "benchmark", "scenario"];
    private static readonly string[] RequiredObjects = ["parameters", "fileSystem"];
    private static readonly string[] RequiredArrays = ["commits", "lifecycles"];

    /// <summary>Adds valid evidence files to <paramref name="artifacts"/>; returns a failure or null.</summary>
    internal static string? Collect(string runDirectory, string projectDirectory, List<string> artifacts)
    {
        var directory = Path.Combine(projectDirectory, DirectoryName);
        if (!Directory.Exists(directory))
            return null;

        foreach (var file in Directory.EnumerateFiles(directory, "*.ndjson").Order(StringComparer.Ordinal))
        {
            var failure = Validate(file);
            if (failure is not null)
                return failure;
            artifacts.Add(Path.GetRelativePath(runDirectory, file).Replace('\\', '/'));
        }

        return null;
    }

    internal static string? Validate(string path)
    {
        int lineNumber = 0, records = 0;
        foreach (var line in File.ReadLines(path))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            records++;
            var failure = ValidateRecord(line);
            if (failure is not null)
                return $"Store evidence '{path}' line {lineNumber}: {failure}";
        }

        return records == 0 ? $"Store evidence '{path}' is empty." : null;
    }

    private static string? ValidateRecord(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return "the record is not an object.";
            if (!root.TryGetProperty("schemaVersion", out var version) || !version.TryGetInt32(out var number) || number != SchemaVersion)
                return $"schemaVersion must be {SchemaVersion}.";
            foreach (var name in RequiredStrings)
            {
                if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                    return $"'{name}' is missing.";
            }
            foreach (var name in RequiredObjects)
            {
                if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object)
                    return $"'{name}' is missing.";
            }
            foreach (var name in RequiredArrays)
            {
                if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
                    return $"'{name}' is missing.";
            }

            var commits = root.GetProperty("commits");
            if (commits.GetArrayLength() != root.GetProperty("lifecycles").GetArrayLength())
                return "every commit needs a lifecycle.";
            foreach (var commit in commits.EnumerateArray())
            {
                if (commit.ValueKind != JsonValueKind.Object ||
                    !commit.TryGetProperty("phases", out var phases) || phases.ValueKind != JsonValueKind.Array ||
                    !commit.TryGetProperty("durability", out var durability) || durability.ValueKind != JsonValueKind.Object)
                {
                    return "a commit lacks its phases or durability evidence.";
                }
            }

            return null;
        }
        catch (JsonException exception)
        {
            return $"the record is not valid JSON ({exception.Message}).";
        }
    }
}
