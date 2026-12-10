using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Rowles.LeanCorpus.Benchmark.Workloads;
using Rowles.LeanCorpus.Labs;

namespace Rowles.LeanCorpus.Lab.Workload;

internal static class GcWorkload
{
    public static async Task<LabWorkResult> RunAsync(LabInput input)
    {
        Parameters.Check(input, "seed", "documents", "searches", "concurrency", "durationSeconds", "memoryMiB", "refreshEvery", "warmupDocuments", "cachePolicy", "arrivalRate");
        var cache = Parameters.Text(input, "cachePolicy", "warm");
        if (cache != "warm") throw new InvalidDataException("Only explicitly warm cache is implemented; cold cache requires external verified preparation.");
        if (input.Scenario == "W00")
        {
            var clock = Stopwatch.StartNew();
            var allocated = GC.GetTotalAllocatedBytes(true);
            var pauses = GC.GetTotalPauseDuration();
            await Task.Yield();
            clock.Stop();
            return new(new("passed", LabProtocol.Hash(Encoding.UTF8.GetBytes("W00-empty-v1")), "W00-empty-v1"),
                new() { ["elapsedMilliseconds"] = clock.Elapsed.TotalMilliseconds, ["operations"] = 0,
                    ["allocatedBytes"] = GC.GetTotalAllocatedBytes(true) - allocated,
                    ["gcPauseMilliseconds"] = (GC.GetTotalPauseDuration() - pauses).TotalMilliseconds },
                new { cachePolicy = cache, gc = GC.GetConfigurationVariables(), processorCount = Environment.ProcessorCount, measurement = "empty async host control; publication/startup excluded" });
        }
        var scenario = input.Scenario switch { "W02" => "search-readonly", "W03" => "ingest-throughput", "W10" => "ingest-search-refresh", _ => throw new InvalidDataException("Unknown GC workload.") };
        var request = new WorkloadRequest
        {
            Scenario = scenario, Engine = "leancorpus", SourceCommit = input.SourceCommit,
            Seed = (ulong)Parameters.Number(input, "seed", 42, 0, int.MaxValue),
            DocumentCount = Parameters.Number(input, "documents", 128, 2, 100_000),
            SearchOperations = scenario == "ingest-throughput" ? 0 : Parameters.Number(input, "searches", 512, 1, 1_000_000),
            SearchArrivalRatePerSecond = Parameters.Number(input, "arrivalRate", 0, 0, 100_000),
            RecordAllLatencies = true,
            Concurrency = Parameters.Number(input, "concurrency", 1, 1, 32),
            DurationMilliseconds = checked(Parameters.Number(input, "durationSeconds", 60, 1, 3600) * 1000),
            MemoryBudgetMiB = Parameters.Number(input, "memoryMiB", 512, 128, 65_536),
            RefreshEveryDocuments = Parameters.Number(input, "refreshEvery", 64, 1, 100_000),
            IndexPath = Path.Combine(input.OutputDirectory, "index")
        };
        var warmup = Parameters.Number(input, "warmupDocuments", 16, 2, 1024);
        var warmupResult = await new WorkloadRunner().RunAsync(request with
        {
            SearchArrivalRatePerSecond = 0, DocumentCount = warmup, SearchOperations = scenario == "ingest-throughput" ? 0 : 32,
            IndexPath = Path.Combine(input.OutputDirectory, "warmup")
        });
        if (warmupResult.Outcome != "Completed") throw new InvalidDataException("Warmup failed: " + warmupResult.Failure);
        var result = await new WorkloadRunner().RunAsync(request);
        WorkloadProtocol.WriteResult(Path.Combine(input.OutputDirectory, "gc-workload.json"), result);
        if (result.Outcome != "Completed" || result.FailedOperations != 0 || result.CancelledOperations != 0 ||
            result.VisibleDocuments != request.DocumentCount || result.CompletedSearches != request.SearchOperations)
            throw new InvalidDataException("GC workload failed independent logical work checks: " + result.Failure);
        var checksum = LabProtocol.Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            result.DatasetSha256, result.VerifiedLogicalIds, result.CompletedSearchLogicalIds,
            result.PreloadedDocuments, result.CommittedDocuments, result.CompletedSearches
        }, LabProtocol.Json));
        var group = LabProtocol.Hash(JsonSerializer.SerializeToUtf8Bytes(new { input.Scenario, parameters = input.Parameters.OrderBy(p => p.Key).ToArray() }, LabProtocol.Json));
        var metrics = new Dictionary<string, double>(result.Counters)
        {
            ["elapsedMilliseconds"] = result.MeasuredSeconds * 1000,
            ["operations"] = result.CommittedDocuments + result.CompletedSearches,
            ["documentsPerSecond"] = result.DocumentsPerSecond ?? 0,
            ["searchesPerSecond"] = result.RequestsPerSecond ?? 0
        };
        foreach (var (kind, latency) in result.Latencies)
        {
            metrics[kind + ".samples"] = latency.Samples;
            if (latency.P50 is { } p50) metrics[kind + ".p50Milliseconds"] = p50;
            if (latency.P95 is { } p95) metrics[kind + ".p95Milliseconds"] = p95;
            if (latency.P99 is { } p99) metrics[kind + ".p99Milliseconds"] = p99;
        }
        return new(new("passed", checksum, group), metrics,
            new { cachePolicy = cache, mode = request.SearchArrivalRatePerSecond > 0 ? "fixed-completed-work; fixed-arrival-rate service" : "fixed-completed-work; closed-loop capacity", warmupDocuments = warmup,
                samplePolicy = result.SamplePolicy, result.DatasetSha256, result.QueryContract, result.CompletionBoundary, result.Unavailable,
                gc = GC.GetConfigurationVariables(), processorCount = Environment.ProcessorCount,
                limitation = "No exact allocation stacks or OS-enforced memory/CPU constraints are claimed." });
    }
}

internal static class Parameters
{
    public static int Number(LabInput input, string name, int fallback, int minimum, int maximum)
    {
        if (!input.Parameters.TryGetValue(name, out var value)) return fallback;
        if (!value.TryGetInt32(out var number) || number < minimum || number > maximum) throw new InvalidDataException($"Invalid {name} parameter.");
        return number;
    }
    public static string Text(LabInput input, string name, string fallback) => input.Parameters.TryGetValue(name, out var value) ? value.GetString() ?? throw new InvalidDataException($"Null {name}.") : fallback;
    public static void Check(LabInput input, params string[] allowed)
    {
        foreach (var key in input.Parameters.Keys)
            if (!allowed.Contains(key, StringComparer.Ordinal)) throw new InvalidDataException($"Unknown workload parameter: {key}");
    }
}
