using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Labs;

// Source-linked by the runner, workload and test child. No engine dependency.
internal static class LabProtocol
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static T Read<T>(string path)
    {
        if (new FileInfo(path).Length > 4 * 1024 * 1024)
            throw new InvalidDataException($"Lab JSON exceeds 4 MiB: {path}");
        var bytes = File.ReadAllBytes(path);
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        CheckUniqueProperties(document.RootElement);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException($"Empty lab JSON: {path}");
    }

    private static void CheckUniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException($"Duplicate JSON property: {property.Name}");
                CheckUniqueProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Number && (!value.TryGetDouble(out var number) || !double.IsFinite(number)))
            throw new InvalidDataException("Non-finite or out-of-range JSON number.");
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) CheckUniqueProperties(item);
    }
}

internal sealed record LabInput
{
    public required int SchemaVersion { get; init; }
    public required string RunId { get; init; }
    public required string Scenario { get; init; }
    public required string Profile { get; init; }
    public required string SourceCommit { get; init; }
    public required string PlanSha256 { get; init; }
    public required string OutputDirectory { get; init; }
    public required string RuntimeVersion { get; init; }
    public required Dictionary<string, JsonElement> Parameters { get; init; }
    public required Dictionary<string, JsonElement> RuntimeConfig { get; init; }
    public required Dictionary<string, string> Fixtures { get; init; }
}

internal sealed record LabEvidence
{
    public required int SchemaVersion { get; init; }
    public required string RunId { get; init; }
    public required string Scenario { get; init; }
    public required string Profile { get; init; }
    public required string InputSha256 { get; init; }
    public required LabCorrectness Correctness { get; init; }
    public required LabConfiguration Configuration { get; init; }
    public required LabRuntime Runtime { get; init; }
    public required Dictionary<string, double> Metrics { get; init; }
    // Workload-owned observations remain opaque to DevOps.
    public JsonElement? Details { get; init; }
}

internal sealed record LabCorrectness(string Status, string WorkChecksum, string? ComparisonGroup = null);
internal sealed record LabConfiguration(string Status, Dictionary<string, JsonElement> Observed);
internal sealed record LabRuntime(string FrameworkDescription, string Version, int ProcessId);
