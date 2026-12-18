using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using Rowles.LeanCorpus.ReleaseBenchmarks;
using Rowles.LeanCorpus.ReleaseBenchmarks.Corpus;
using Rowles.LeanCorpus.ReleaseBenchmarks.Engines;
using Rowles.LeanCorpus.ReleaseBenchmarks.Protocol;
using Rowles.LeanCorpus.ReleaseBenchmarks.Scenarios;

switch (args)
{
    case ["list"]:
        foreach (var scenario in ScenarioCatalog.All)
            Console.WriteLine(scenario.Id);
        return 0;
    case ["smoke-corpus", var recordsPath, var count]:
        ReleaseCorpus.WriteSmoke(recordsPath, int.Parse(count, CultureInfo.InvariantCulture));
        return 0;
    case ["queries", var recordsPath, var queriesPath]:
        ReleaseQueries.Derive(recordsPath).Save(queriesPath);
        return 0;
    case ["run", var requestPath, var resultPath]:
        return RunCell(requestPath, resultPath);
    default:
        Console.Error.WriteLine("Usage: list | smoke-corpus <records> <count> | queries <records> <queries> | run <request> <result>");
        return 2;
}

static int RunCell(string requestPath, string resultPath)
{
    var request = JsonSerializer.Deserialize<ReleaseRunRequest>(File.ReadAllBytes(requestPath), ReleaseProtocol.Json)
        ?? throw new InvalidDataException("The release benchmark request is empty.");
    if (request.SchemaVersion != ReleaseProtocol.SchemaVersion)
        throw new InvalidDataException($"Unsupported release benchmark request schema {request.SchemaVersion}.");
    var engine = EngineFactory.Create(request.Engine);
    var scenario = ScenarioCatalog.Get(request.Scenario);
    string status = ReleaseProtocol.Completed;
    string? failure = null, queriesSha256 = null;
    IReadOnlyList<ReleaseMeasurement> measurements = [];
    ReleaseRun? run = null;
    try
    {
        // "4.1.0+commit" for LeanCorpus and "4.8.0-beta00018 commit:[...]" for Lucene.NET. A mismatch means the
        // wrong build was started.
        if (engine.InformationalVersion.Split('+', ' ')[0] != request.EngineVersion)
            throw new InvalidDataException($"This build contains {request.Engine} {engine.InformationalVersion}, not {request.EngineVersion}.");
        ReleaseQueries? queries = null;
        if (scenario.NeedsQueries)
            (queries, queriesSha256) = ReleaseQueries.Load(request.QueriesPath);
        ReleaseRun.Current = run = new ReleaseRun(request, engine, queries);
        if (scenario.NeedsSharedIndex && !Directory.Exists(run.SharedIndex))
            throw new InvalidOperationException("The version's shared index is missing. The ingest scenario must complete first.");
        if (scenario.IsSupported?.Invoke(engine) == false)
        {
            status = ReleaseProtocol.NotSupported;
        }
        else
        {
            scenario.BeforeBenchmarks?.Invoke();
            if (scenario.BenchmarkType is not null)
                measurements = ReleaseBenchmarkRunner.Run(scenario.BenchmarkType, scenario.Plan, request.Smoke, request.ArtifactsDirectory);
            scenario.CollectAnswers?.Invoke(run);
        }
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine(exception);
        status = ReleaseProtocol.Failed;
        failure = $"{exception.GetType().Name}: {exception.Message}";
        measurements = [];
    }

    var result = new ReleaseRunResult(
        ReleaseProtocol.SchemaVersion, ReleaseProtocol.HarnessVersion, request.Engine, request.EngineVersion, engine.InformationalVersion,
        request.Scenario, status, failure, RuntimeInformation.FrameworkDescription, GCSettings.IsServerGC, queriesSha256, measurements,
        new SortedDictionary<string, double>(run?.Metrics.ToDictionary() ?? [], StringComparer.Ordinal),
        new SortedDictionary<string, ReleaseAnswers>(run?.Answers.ToDictionary() ?? [], StringComparer.Ordinal));
    var temporary = resultPath + ".tmp";
    File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(result, ReleaseProtocol.Json));
    File.Move(temporary, resultPath, overwrite: true);
    return status == ReleaseProtocol.Failed ? 1 : 0;
}
