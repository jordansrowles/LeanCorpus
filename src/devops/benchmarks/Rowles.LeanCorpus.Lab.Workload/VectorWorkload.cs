using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Labs;

namespace Rowles.LeanCorpus.Lab.Workload;

internal static class VectorWorkload
{
    public static LabWorkResult Run(LabInput input)
    {
        Parameters.Check(input, "seed", "documents", "queries", "dimension", "topK", "distribution", "graph", "efSearch", "oversampling", "memoryMiB", "corpusFile", "queryFile");
        if (input.Scenario != "V01") throw new InvalidDataException("Unknown vector scenario.");
        var count = Parameters.Number(input, "documents", 10_000, 16, 100_000);
        var dimensions = Parameters.Number(input, "dimension", 128, 2, 2048);
        var queryCount = Parameters.Number(input, "queries", 32, 1, 1000);
        var k = Parameters.Number(input, "topK", 10, 1, Math.Min(100, count));
        var seed = Parameters.Number(input, "seed", 42, 0, int.MaxValue);
        var memory = Parameters.Number(input, "memoryMiB", 1024, 128, 65_536);
        if ((long)count * dimensions * sizeof(float) * 3 > (long)memory * 1024 * 1024)
            throw new InvalidDataException("Vector preparation exceeds the declared memory estimate.");
        var distribution = Parameters.Text(input, "distribution", "clustered");
        var graph = Parameters.Number(input, "graph", 0, 0, 1) == 1;
        float[][] corpus, queries;
        if (distribution == "real")
        {
            corpus = ReadVectors(input, "corpusFile", count, dimensions);
            queries = ReadVectors(input, "queryFile", queryCount, dimensions);
        }
        else
        {
            if (distribution is not "uniform" and not "clustered") throw new InvalidDataException("Unknown vector distribution.");
            var random = new Random(seed); // NOSONAR S2245: seeded for a reproducible fixture, not for security.
            var centres = Enumerable.Range(0, 32).Select(_ => RandomVector(random, dimensions)).ToArray();
            corpus = Enumerable.Range(0, count).Select(i => distribution == "uniform" ? RandomVector(random, dimensions)
                : centres[i % centres.Length].Select(v => v + (float)(random.NextDouble() - 0.5) * 0.1f).ToArray()).ToArray();
            queries = Enumerable.Range(0, queryCount).Select(i => corpus[(i * 137 + 17) % count].Select(v => v + (float)(random.NextDouble() - 0.5) * 0.02f).ToArray()).ToArray();
        }
        // Oracle and fixtures are prepared outside measured retrieval.
        var truth = queries.Select(q => VectorOracle.Search(corpus, q, k)).ToArray();
        var corpusHash = HashVectors(corpus);
        var queryHash = HashVectors(queries);
        var oracleBytes = JsonSerializer.SerializeToUtf8Bytes(new { corpusHash, queryHash, metric = "cosine", normalisation = "raw finite Float32", tieTolerance = VectorOracle.TieTolerance, tieOrder = "score descending, logical ordinal ascending", k, truth }, LabProtocol.Json);
        File.WriteAllBytes(Path.Combine(input.OutputDirectory, "oracle.json"), oracleBytes);
        var oracleHash = LabProtocol.Hash(oracleBytes);
        var metricsCollector = new DefaultMetricsCollector();
        using var directory = new MMapDirectory(Path.Combine(input.OutputDirectory, "index"));
        var config = new IndexWriterConfig
        {
            NormaliseVectors = false, BuildHnswOnFlush = graph, HnswSeed = seed,
            MaxBufferedDocs = count, MergeThreshold = 100, MergeThrottleSegments = 100, Metrics = metricsCollector
        };
        var build = Stopwatch.StartNew();
        using (var writer = new IndexWriter(directory, config))
        {
            for (var id = 0; id < corpus.Length; id++)
            {
                var document = new LeanDocument();
                document.Add(new StoredField("ordinal", id));
                document.Add(new VectorField("embedding", corpus[id]));
                writer.AddDocument(document);
                if (id + 1 == count / 2) writer.Commit();
            }
            writer.Commit();
        }
        build.Stop();
        var ef = Parameters.Number(input, "efSearch", 64, 1, 10_000);
        var oversampling = Parameters.Number(input, "oversampling", 1, 1, 10);
        var requests = queries.Select(q => new VectorQuery("embedding", q, topK: k, efSearch: ef, oversamplingFactor: oversampling)).ToArray();
        int[][] Read(bool measured, out double[] elapsed)
        {
            using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { EnableQueryCache = false, ParallelSearch = false, Metrics = metricsCollector });
            // Warm mappings and JIT on the same requests, without measured counters.
            if (measured) foreach (var request in requests) searcher.Search(request, k);
            var latencies = new double[queryCount];
            var ids = new int[queryCount][];
            for (var i = 0; i < queryCount; i++)
            {
                var start = Stopwatch.GetTimestamp();
                var hits = searcher.Search(requests[i], k).ScoreDocs;
                latencies[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                ids[i] = hits.Select(h => int.Parse(searcher.GetStoredFields(h.DocId)["ordinal"].Single(), CultureInfo.InvariantCulture)).ToArray();
                if (ids[i].Length != k) throw new InvalidDataException("Vector result is underfilled.");
                for (var j = 0; j < hits.Length; j++)
                    if (!float.IsFinite(hits[j].Score) || Math.Abs(hits[j].Score - VectorOracle.Cosine(queries[i], corpus[ids[i][j]])) > 1e-5)
                        throw new InvalidDataException("Vector distance differs from independent scalar reference.");
                if (!graph && VectorOracle.Recall(corpus, queries[i], truth[i], ids[i]) < 1)
                    throw new InvalidDataException("Exact vector results omit a required oracle neighbour.");
            }
            elapsed = latencies;
            return ids;
        }
        var allocated = GC.GetTotalAllocatedBytes(true);
        var pauses = GC.GetTotalPauseDuration();
        var actual = Read(true, out var latency);
        var queryAllocated = GC.GetTotalAllocatedBytes(true) - allocated;
        var pauseMs = (GC.GetTotalPauseDuration() - pauses).TotalMilliseconds;
        var recall = actual.Select((ids, i) => VectorOracle.Recall(corpus, queries[i], truth[i], ids)).ToArray();
        // A fresh reader and then a real merge must remain correct over the same logical dataset.
        var reopened = Read(false, out _);
        if (!graph && !actual.SelectMany(x => x).SequenceEqual(reopened.SelectMany(x => x))) throw new InvalidDataException("Exact reopen changed results.");
        var merge = Stopwatch.StartNew();
        using (var writer = new IndexWriter(directory, config)) { writer.ForceMerge(1); writer.Commit(); }
        merge.Stop();
        var merged = Read(false, out _);
        var mergedRecall = merged.Select((ids, i) => VectorOracle.Recall(corpus, queries[i], truth[i], ids)).ToArray();
        if (!graph && !actual.SelectMany(x => x).SequenceEqual(merged.SelectMany(x => x))) throw new InvalidDataException("Exact merge changed logical results.");
        var snapshot = metricsCollector.GetSnapshot();
        using var process = Process.GetCurrentProcess();
        var ordered = latency.Order().ToArray();
        double Quantile(double p) => ordered[(int)Math.Ceiling(p * ordered.Length) - 1];
        var samples = new { latencyMilliseconds = latency, recallAtK = recall, reopened, mergedRecallAtK = mergedRecall, actual };
        File.WriteAllBytes(Path.Combine(input.OutputDirectory, "vector-samples.json"), JsonSerializer.SerializeToUtf8Bytes(samples, LabProtocol.Json));
        return new(new("passed", LabProtocol.Hash(JsonSerializer.SerializeToUtf8Bytes(new { oracleHash, actual }, LabProtocol.Json))),
            new()
            {
                ["operations"] = queryCount, ["elapsedMilliseconds"] = latency.Sum(), ["p50Milliseconds"] = Quantile(0.5),
                ["p95Milliseconds"] = Quantile(0.95), ["p99Milliseconds"] = Quantile(0.99), ["latencySamples"] = queryCount,
                ["recallAtK"] = recall.Average(), ["minimumRecallAtK"] = recall.Min(), ["mergedRecallAtK"] = mergedRecall.Average(),
                ["buildMilliseconds"] = build.Elapsed.TotalMilliseconds, ["mergeMilliseconds"] = merge.Elapsed.TotalMilliseconds,
                ["allocatedBytesIncludingWarmupAndValidation"] = queryAllocated, ["gcPauseMillisecondsIncludingWarmupAndValidation"] = pauseMs,
                ["workingSetBytes"] = process.WorkingSet64, ["managedHeapBytes"] = GC.GetGCMemoryInfo().HeapSizeBytes,
                ["indexBytes"] = Directory.EnumerateFiles(Path.Combine(input.OutputDirectory, "index"), "*", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length),
                ["graphRoutesIncludingValidation"] = snapshot.VectorGraphRouteCount, ["exactRoutesIncludingValidation"] = snapshot.VectorGraphFallbackCount
            },
            new { corpusHash, queryHash, oracleHash, count, dimensions, queryCount, k, seed, distribution,
                cachePolicy = "warm", metric = "cosine", graph, ef, oversampling,
                available = "Float32 exact and opt-in graph with exact candidate rescoring; reopen and merge",
                unavailable = new[] { "new Int8 and BBQ creation are retired; no codec is re-enabled", "visited nodes and pre-rescore shortlist are not exposed by the public API", "allocation counters include warmup and correctness checks; request timings exclude them" },
                snapshot, gc = GC.GetConfigurationVariables() });
    }

    private static float[] RandomVector(Random random, int dimension) => Enumerable.Range(0, dimension).Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray();
    private static string HashVectors(float[][] vectors)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        Span<byte> bytes = stackalloc byte[4];
        foreach (var vector in vectors) foreach (var value in vector)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(bytes, value);
            hash.AppendData(bytes);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    private static float[][] ReadVectors(LabInput input, string parameter, int count, int dimension)
    {
        var path = Path.GetFullPath(Parameters.Text(input, parameter, ""));
        if (!input.Fixtures.ContainsKey(path)) throw new InvalidDataException("Real vector files must be declared hashed fixtures.");
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        var rows = reader.ReadInt32();
        var columns = reader.ReadInt32();
        if (columns != dimension || rows < count || stream.Length != 8L + (long)rows * columns * 4) throw new InvalidDataException("Invalid little-endian count/dimension/Float32 fixture.");
        var result = new float[count][];
        for (var row = 0; row < count; row++)
        {
            result[row] = new float[dimension];
            for (var column = 0; column < dimension; column++)
            {
                var value = reader.ReadSingle();
                if (!float.IsFinite(value)) throw new InvalidDataException("Non-finite real vector.");
                result[row][column] = value;
            }
        }
        return result;
    }
}
