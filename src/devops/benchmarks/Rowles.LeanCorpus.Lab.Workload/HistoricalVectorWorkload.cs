using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Migration;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Labs;

namespace Rowles.LeanCorpus.Lab.Workload;

// Exercise frozen package-generated Int8 bytes without invoking a retired writer.
internal static class HistoricalVectorWorkload
{
    public static LabWorkResult Run(LabInput input)
    {
        Parameters.Check(input, "archiveFile", "representation", "repeats");
        var archive = Path.GetFullPath(Parameters.Text(input, "archiveFile", ""));
        if (!input.Fixtures.ContainsKey(archive)) throw new InvalidDataException("Historical archive must be a declared hashed fixture.");
        var representation = Parameters.Text(input, "representation", "int8");
        if (representation is not "int8" and not "float32") throw new InvalidDataException("Unsupported historical representation.");
        var repeats = Parameters.Number(input, "repeats", 100, 1, 10_000);
        var root = Path.Combine(input.OutputDirectory, "historical");
        Directory.CreateDirectory(root);
        using (var compressed = new MemoryStream(Convert.FromBase64String(File.ReadAllText(archive))))
        using (var gzip = new GZipStream(compressed, CompressionMode.Decompress))
        using (var tar = new TarReader(gzip))
        {
            long extracted = 0;
            while (tar.GetNextEntry() is { } entry)
            {
                var path = Path.GetFullPath(entry.Name, root);
                if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || entry.EntryType is not (TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                    throw new InvalidDataException("Unsafe historical archive entry.");
                extracted = checked(extracted + entry.Length);
                if (extracted > 64 * 1024 * 1024) throw new InvalidDataException("Historical fixture exceeds 64 MiB.");
                if (entry.EntryType == TarEntryType.Directory) Directory.CreateDirectory(path);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var file = File.Create(path);
                    entry.DataStream!.CopyTo(file);
                }
            }
        }
        // Frozen 3.1.1 sparse fixture: logical IDs 2 and 5 have no vector; 0 is explicitly zero.
        float[][] source = [[0, 0], [1, 0], [0, 1], [1, 1]];
        var logical = new[] { "0", "1", "3", "4" };
        float[][] queries = [[1, 0], [0, 1], [1, 1], [-1, 0]];
        var truth = queries.Select(q => VectorOracle.Search(source, q, 2)).ToArray();
        var index = Path.Combine(root, representation + "-loose");
        using var directory = new MMapDirectory(index);
        var samples = new List<double>();
        var observations = new List<int[]>();
        void Read(bool measured)
        {
            using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { EnableQueryCache = false, ParallelSearch = false });
            for (var repeat = 0; repeat < (measured ? repeats : 1); repeat++)
                for (var i = 0; i < queries.Length; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    var hits = searcher.Search(new VectorQuery("embedding", queries[i], topK: 2), 2).ScoreDocs;
                    var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    var ids = hits.Select(h => Array.IndexOf(logical, searcher.GetStoredFields(h.DocId)["id"].Single())).ToArray();
                    if (VectorOracle.Recall(source, queries[i], truth[i], ids) != 1) throw new InvalidDataException("Historical engine retrieval differs from the hand-computed sparse fixture oracle.");
                    for (var j = 0; j < hits.Length; j++)
                        if (Math.Abs(hits[j].Score - VectorOracle.Cosine(queries[i], source[ids[j]])) > 1e-5)
                            throw new InvalidDataException("Historical decoded score differs from scalar fixture reference.");
                    if (measured) { samples.Add(elapsed); observations.Add(ids); }
                }
        }
        Read(false); // Warmup.
        Read(true);
        Read(false); // Reopen.
        var migration = IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions { DryRun = false });
        File.WriteAllBytes(Path.Combine(input.OutputDirectory, "historical-migration.json"), JsonSerializer.SerializeToUtf8Bytes(migration, LabProtocol.Json));
        if (!migration.Succeeded)
            throw new InvalidDataException("Historical codec migration failed: " + string.Join("; ", migration.Issues.Select(issue => issue.Message)));
        Read(false); // Supported structural migration precedes mutation of older codec files.
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { BuildHnswOnFlush = false }))
        { writer.ForceMerge(1); writer.Commit(); }
        Read(false); // Ordinary Int8 merge materialises decoded Float32.
        File.WriteAllBytes(Path.Combine(input.OutputDirectory, "historical-samples.json"), JsonSerializer.SerializeToUtf8Bytes(new { source, logical, queries, truth, samples, observations }, LabProtocol.Json));
        var ordered = samples.Order().ToArray();
        return new(new("passed", LabProtocol.Hash(JsonSerializer.SerializeToUtf8Bytes(observations, LabProtocol.Json)), "frozen-sparse-v1"),
            new() { ["operations"] = samples.Count, ["elapsedMilliseconds"] = samples.Sum(), ["recallAt2"] = 1,
                ["p50Milliseconds"] = ordered[(int)Math.Ceiling(ordered.Length * 0.5) - 1],
                ["p95Milliseconds"] = ordered[(int)Math.Ceiling(ordered.Length * 0.95) - 1],
                ["p99Milliseconds"] = ordered[(int)Math.Ceiling(ordered.Length * 0.99) - 1] },
            new { representation, source = "Frozen LeanCorpus 3.1.1 package sparse-HNSW fixture", queries = queries.Length, repeats,
                cachePolicy = "warm", scope = "Four vector-bearing documents; reader/merge qualification only, no large-corpus Int8 performance claim",
                quantisation = "Known extrema 0/1 are exactly representable in this frozen fixture; no new quantised data is authored." });
    }
}
