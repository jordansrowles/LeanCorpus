using System.Runtime;
using System.Text.Json;
using Rowles.LeanCorpus.Labs;

namespace Rowles.LeanCorpus.Lab.Workload;

internal static class RuntimeAttestation
{
    public static LabConfiguration Observe(Dictionary<string, JsonElement> requested)
    {
        var variables = GC.GetConfigurationVariables();
        Console.WriteLine(JsonSerializer.Serialize(new { processId = Environment.ProcessId, serverGc = GCSettings.IsServerGC, gcConfiguration = variables }));
        var observed = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["System.GC.Server"] = JsonSerializer.SerializeToElement(GCSettings.IsServerGC)
        };
        foreach (var (name, value) in variables)
        {
            if (name.Equals("ConcurrentGC", StringComparison.OrdinalIgnoreCase))
                observed["System.GC.Concurrent"] = JsonSerializer.SerializeToElement(Convert.ToBoolean(value));
            if (name.Equals("GCDynamicAdaptationMode", StringComparison.OrdinalIgnoreCase) || name.Equals("DynamicAdaptationMode", StringComparison.OrdinalIgnoreCase))
                observed["System.GC.DynamicAdaptationMode"] = JsonSerializer.SerializeToElement(Convert.ToInt32(value));
        }
        foreach (var (key, value) in requested)
        {
            if (!observed.TryGetValue(key, out var actual)) return new("unverified", observed);
            if (actual.GetRawText() != value.GetRawText()) return new("mismatch", observed);
        }
        return new("verified", observed);
    }
}

internal sealed record LabWorkResult(LabCorrectness Correctness, Dictionary<string, double> Metrics, object Details);
