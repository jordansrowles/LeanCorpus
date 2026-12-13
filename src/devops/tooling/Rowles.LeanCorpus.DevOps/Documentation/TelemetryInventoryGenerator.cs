using System.Text.Json;

namespace Rowles.LeanCorpus.DevOps.Documentation;

internal static class TelemetryInventoryGenerator
{
    internal static void Generate(string repository, string content)
    {
        string directory = Path.Combine(content, "observability");
        if (!Directory.Exists(directory))
            return;

        var root = TelemetryInventoryReader.Read(repository);
        Render("08-instrument-inventory.md", "instruments", ["displayKind", "unit", "tags", "level", "recording", "cost"]);
        Render("09-activity-inventory.md", "activities", ["tags", "recording"]);

        void Render(string file, string key, string[] fields)
        {
            string path = Path.Combine(directory, file);
            string text = File.ReadAllText(path);
            foreach (var group in root.GetProperty(key).EnumerateArray()
                .Where(item => item.TryGetProperty("section", out _))
                .GroupBy(item => item.GetProperty("section").GetString()))
            {
                string marker = $"<!-- telemetry: {group.Key} -->";
                if (!text.Contains(marker, StringComparison.Ordinal))
                    throw new InvalidDataException($"Missing {marker} in {file}");
                var rows = group.Select(item => "| `" + item.GetProperty("name").GetString() + "` | "
                    + string.Join(" | ", fields.Select(field => item.GetProperty(field).GetString())) + " |");
                text = text.Replace(marker, string.Join("\n", rows), StringComparison.Ordinal);
            }
            File.WriteAllText(path, text);
        }
    }
}
