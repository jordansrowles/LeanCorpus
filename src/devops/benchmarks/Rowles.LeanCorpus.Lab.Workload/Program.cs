using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using Rowles.LeanCorpus.Lab.Workload;
using Rowles.LeanCorpus.Labs;

if (args.Length != 2) { Console.Error.WriteLine("Expected input.json and results.json paths."); return 2; }
try
{
    var input = LabProtocol.Read<LabInput>(args[0]);
    if (input.SchemaVersion != 1 || input.RuntimeVersion != Environment.Version.ToString() ||
        !Path.IsPathFullyQualified(input.OutputDirectory) ||
        Path.GetFullPath(args[1]) != Path.Combine(input.OutputDirectory, "results.json"))
        throw new InvalidDataException("Invalid workload envelope/runtime/output identity.");
    foreach (var (path, expected) in input.Fixtures)
    {
        using var stream = File.OpenRead(path);
        if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream)) != expected)
            throw new InvalidDataException($"Fixture hash changed: {path}");
    }
    var configuration = RuntimeAttestation.Observe(input.RuntimeConfig);
    var result = input.Scenario switch
    {
        "V02" => HistoricalVectorWorkload.Run(input),
        var scenario when scenario.StartsWith('V') => VectorWorkload.Run(input),
        _ => await GcWorkload.RunAsync(input)
    };
    var evidence = new LabEvidence
    {
        SchemaVersion = 1, RunId = input.RunId, Scenario = input.Scenario, Profile = input.Profile,
        InputSha256 = LabProtocol.Hash(await File.ReadAllBytesAsync(args[0])),
        Correctness = result.Correctness, Configuration = configuration,
        Runtime = new(RuntimeInformation.FrameworkDescription, Environment.Version.ToString(), Environment.ProcessId),
        Metrics = result.Metrics, Details = JsonSerializer.SerializeToElement(result.Details, LabProtocol.Json)
    };
    var temporary = args[1] + ".tmp";
    await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(evidence, LabProtocol.Json));
    File.Move(temporary, args[1], overwrite: true);
    return configuration.Status == "verified" ? 0 : 1;
}
catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
