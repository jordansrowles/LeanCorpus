using System.Text;
using System.Text.Json;
using Rowles.LeanCorpus.Lab.Workload;
using Rowles.LeanCorpus.Labs;

namespace Rowles.LeanCorpus.DevOps.ProcessTestChild;

internal static class LabTestChild
{
    internal static async Task<int> RunAsync(string[] arguments)
    {
        var input = LabProtocol.Read<LabInput>(arguments[0]);
        File.WriteAllText(Path.Combine(input.OutputDirectory, "pid.txt"), Environment.ProcessId.ToString());
        var mode = input.Parameters.TryGetValue("mode", out var value) ? value.GetString() : "pass";
        if (mode == "sleep") await Task.Delay(TimeSpan.FromSeconds(60));
        if (mode == "exit") return 23;
        if (mode == "missing") return 0;
        if (mode == "malformed") { File.WriteAllText(arguments[1], "{broken"); return 0; }
        var result = new LabEvidence
        {
            SchemaVersion = 1, RunId = input.RunId, Scenario = input.Scenario, Profile = input.Profile,
            InputSha256 = LabProtocol.Hash(File.ReadAllBytes(arguments[0])),
            Correctness = new("passed", LabProtocol.Hash(Encoding.UTF8.GetBytes("test-control")), "test-control"),
            Configuration = RuntimeAttestation.Observe(input.RuntimeConfig),
            Runtime = new(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription, Environment.Version.ToString(), Environment.ProcessId),
            Metrics = new() { ["operations"] = 1 }
        };
        File.WriteAllBytes(arguments[1], JsonSerializer.SerializeToUtf8Bytes(result, LabProtocol.Json));
        return 0;
    }
}
