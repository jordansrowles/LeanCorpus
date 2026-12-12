using System.Text.Json;

namespace Rowles.LeanCorpus.DevOps.Documentation;

internal static class TelemetryInventoryReader
{
    internal static JsonElement Read(string repository)
    {
        string path = Path.Combine(repository, ".config", "devops", "telemetry-contract.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1)
            throw new InvalidDataException("Unsupported telemetry inventory version.");

        foreach (string key in new[] { "instruments", "activities" })
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in root.GetProperty(key).EnumerateArray())
            {
                string? name = item.GetProperty("name").GetString();
                if (string.IsNullOrWhiteSpace(name) || !names.Add(name))
                    throw new InvalidDataException($"Empty or conflicting entry in {key}: {name}");
                if (key == "instruments" && item.TryGetProperty("section", out _) &&
                    (string.IsNullOrWhiteSpace(item.GetProperty("unit").GetString()) ||
                     string.IsNullOrWhiteSpace(item.GetProperty("description").GetString())))
                    throw new InvalidDataException($"Missing unit or description for {name}.");
            }
        }
        return root.Clone();
    }
}
