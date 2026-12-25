using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Loggers;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Validators;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Benchmarks.Compression;

#region B1: codec on real blocks

/// <summary>
/// B1. Compresses and decompresses the real raw blocks the stored-fields writer produces for each
/// dataset, for every shipping codec and the benchmark-only level variants. <c>all</c> samples blocks
/// across the dataset; <c>small</c> takes the smallest blocks to expose fixed per-call cost.
/// Times are per block.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(StoredFieldBenchmarkConfig))]
public class RealBlockCodecBenchmarks
{
    internal const int SampleBlocks = 256;

    private byte[][] _blocks = [];
    private byte[][] _compressed = [];
    private IFieldCompressionCodec _codec = null!;

    /// <summary>Codec display name, including benchmark-only level variants.</summary>
    [ParamsSource(nameof(Codecs))]
    public string Codec { get; set; } = "Deflate";

    /// <summary>DataForge dataset.</summary>
    [ParamsSource(nameof(Datasets))]
    public string Dataset { get; set; } = "multilingual";

    /// <summary>Block selection.</summary>
    [Params("all", "small")]
    public string Blocks { get; set; } = "all";

    public static IEnumerable<string> Codecs => ExperimentalCodecs.All.Select(static codec => codec.Name);

    public static IEnumerable<string> Datasets => StoredFieldWorkload.DatasetNames;

    [GlobalSetup]
    public void Setup()
    {
        ExperimentalCodecs.RegisterAll();
        _codec = CompressionCodecRegistry.Get((FieldCompressionPolicy)ExperimentalCodecs.PolicyByteFor(Codec));
        _blocks = Sample(Dataset, Blocks);
        _compressed = _blocks.Select(block => _codec.Compress(block)).ToArray();
        for (int i = 0; i < _blocks.Length; i++)
        {
            if (!_codec.Decompress(_compressed[i], _blocks[i].Length).AsSpan().SequenceEqual(_blocks[i]))
                throw new InvalidDataException($"{Codec} did not round-trip a {Dataset} block.");
        }
    }

    [Benchmark(OperationsPerInvoke = SampleBlocks)]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public long Compress()
    {
        long bytes = 0;
        foreach (var block in _blocks)
            bytes += _codec.Compress(block).Length;
        return bytes;
    }

    [Benchmark(OperationsPerInvoke = SampleBlocks)]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public long Decompress()
    {
        long bytes = 0;
        for (int i = 0; i < _compressed.Length; i++)
            bytes += _codec.Decompress(_compressed[i], _blocks[i].Length).Length;
        return bytes;
    }

    /// <summary>A fixed, deterministic sample of exactly <see cref="SampleBlocks"/> blocks.</summary>
    internal static byte[][] Sample(string dataset, string selection)
    {
        var all = StoredFieldWorkload.RawBlocks(dataset);
        IReadOnlyList<byte[]> pool = selection switch
        {
            "all" => all,
            "small" => all.OrderBy(static block => block.Length).Take(Math.Max(1, all.Length / 10)).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(selection), selection, "Unknown block selection."),
        };
        var sample = new byte[SampleBlocks][];
        for (int i = 0; i < SampleBlocks; i++)
            sample[i] = pool[(int)((long)i * pool.Count / SampleBlocks) % pool.Count];
        return sample;
    }

    internal static (long Raw, long Compressed) SampleSizes(string codec, string dataset, string selection)
    {
        ExperimentalCodecs.RegisterAll();
        var instance = CompressionCodecRegistry.Get((FieldCompressionPolicy)ExperimentalCodecs.PolicyByteFor(codec));
        var sample = Sample(dataset, selection);
        return (sample.Sum(static block => (long)block.Length), sample.Sum(block => (long)instance.Compress(block).Length));
    }
}

#endregion

#region B2: indexing

/// <summary>
/// B2. Indexes the dataset's stored fields with each policy. Each document also carries a
/// docs-only key term so it is a normal indexed document; that cost is identical for every policy.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(StoredFieldBenchmarkConfig))]
[InvocationCount(1)]
public class StoredFieldIndexingBenchmarks
{
    private StoredFieldDataset _dataset = null!;
    private byte _policy;
    private string _path = "";

    [ParamsSource(nameof(Codecs))]
    public string Codec { get; set; } = "Deflate";

    [ParamsSource(nameof(Datasets))]
    public string Dataset { get; set; } = "multilingual";

    public static IEnumerable<string> Codecs => StoredFieldBenchmarkConfig.PolicyCodecs;

    public static IEnumerable<string> Datasets => StoredFieldWorkload.DatasetNames;

    [GlobalSetup]
    public void Setup()
    {
        ExperimentalCodecs.RegisterAll();
        _dataset = StoredFieldWorkload.GetDataset(Dataset);
        _policy = ExperimentalCodecs.PolicyByteFor(Codec);
        StoredFieldWorkload.VerifiedPreflight(Dataset, Codec);
    }

    [IterationSetup]
    public void CreatePath() => _path = StoredFieldWorkload.TemporaryPath($"index-{Dataset}-{Codec}");

    [IterationCleanup]
    public void DeletePath() => StoredFieldWorkload.TryDelete(_path);

    [Benchmark]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Index() => StoredFieldWorkload.BuildIndex(_path, _dataset, _policy);
}

#endregion

#region B3: warm retrieval

/// <summary>
/// B3. Fetches stored fields from a prebuilt single-segment index, warm, for a fixed doc ID stream:
/// uniform, or a Zipf-distributed hot set. Times are per fetch.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(StoredFieldBenchmarkConfig))]
public class StoredFieldRetrievalBenchmarks
{
    internal const int Fetches = 1024;

    private string _path = "";
    private MMapDirectory? _directory;
    private IndexSearcher? _searcher;
    private int[] _docIds = [];

    [ParamsSource(nameof(Codecs))]
    public string Codec { get; set; } = "Deflate";

    [ParamsSource(nameof(Datasets))]
    public string Dataset { get; set; } = "multilingual";

    [Params("uniform", "zipf")]
    public string Access { get; set; } = "uniform";

    public static IEnumerable<string> Codecs => StoredFieldBenchmarkConfig.PolicyCodecs;

    public static IEnumerable<string> Datasets => StoredFieldWorkload.DatasetNames;

    [GlobalSetup]
    public void Setup()
    {
        ExperimentalCodecs.RegisterAll();
        StoredFieldWorkload.VerifiedPreflight(Dataset, Codec);
        _path = StoredFieldWorkload.TemporaryPath($"retrieval-{Dataset}-{Codec}");
        StoredFieldWorkload.BuildIndex(_path, StoredFieldWorkload.GetDataset(Dataset), ExperimentalCodecs.PolicyByteFor(Codec));
        _directory = new MMapDirectory(_path);
        _searcher = new IndexSearcher(_directory);
        _docIds = DocIdStream(Access, StoredFieldWorkload.DocumentCount);
        Fetch();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _searcher?.Dispose();
        _directory?.Dispose();
        StoredFieldWorkload.TryDelete(_path);
    }

    [Benchmark(OperationsPerInvoke = Fetches)]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int Fetch()
    {
        int fields = 0;
        foreach (int docId in _docIds)
            fields += _searcher!.GetStoredFields(docId).Count;
        return fields;
    }

    /// <summary>A seeded doc ID stream. Zipf ranks map through a seeded permutation so hot documents are spread.</summary>
    internal static int[] DocIdStream(string access, int documentCount)
    {
        var random = new Random(146); // NOSONAR S2245: seeded for a reproducible benchmark stream, not for security.
        var ids = new int[Fetches];
        if (access == "uniform")
        {
            for (int i = 0; i < ids.Length; i++)
                ids[i] = random.Next(documentCount);
            return ids;
        }

        if (access != "zipf")
            throw new ArgumentOutOfRangeException(nameof(access), access, "Unknown access pattern.");

        const double exponent = 1.1;
        var cumulative = new double[documentCount];
        double total = 0;
        for (int rank = 0; rank < documentCount; rank++)
        {
            total += 1.0 / Math.Pow(rank + 1, exponent);
            cumulative[rank] = total;
        }

        var permutation = Enumerable.Range(0, documentCount).ToArray();
        random.Shuffle(permutation);
        for (int i = 0; i < ids.Length; i++)
        {
            int rank = Array.BinarySearch(cumulative, random.NextDouble() * total);
            ids[i] = permutation[rank < 0 ? ~rank : rank];
        }

        return ids;
    }
}

#endregion

#region B4: merge recompression

/// <summary>B4. Force-merges eight stored-field segments to one, recompressing every block.</summary>
[MemoryDiagnoser]
[Config(typeof(StoredFieldBenchmarkConfig))]
[InvocationCount(1)]
public class StoredFieldMergeBenchmarks
{
    internal const int SourceSegments = 8;

    private static readonly ConcurrentDictionary<string, long> MergedBytes = new(StringComparer.Ordinal);

    private string _template = "";
    private string _work = "";

    [ParamsSource(nameof(Codecs))]
    public string Codec { get; set; } = "Deflate";

    [ParamsSource(nameof(Datasets))]
    public string Dataset { get; set; } = "multilingual";

    public static IEnumerable<string> Codecs => StoredFieldBenchmarkConfig.PolicyCodecs;

    public static IEnumerable<string> Datasets => StoredFieldWorkload.DatasetNames;

    [GlobalSetup]
    public void Setup()
    {
        ExperimentalCodecs.RegisterAll();
        StoredFieldWorkload.VerifiedPreflight(Dataset, Codec, SourceSegments);
        _template = StoredFieldWorkload.TemporaryPath($"merge-template-{Dataset}-{Codec}");
        StoredFieldWorkload.BuildIndex(_template, StoredFieldWorkload.GetDataset(Dataset),
            ExperimentalCodecs.PolicyByteFor(Codec), SourceSegments);
    }

    [GlobalCleanup]
    public void Cleanup() => StoredFieldWorkload.TryDelete(_template);

    [IterationSetup]
    public void CopyTemplate()
    {
        _work = StoredFieldWorkload.TemporaryPath($"merge-{Dataset}-{Codec}");
        Directory.CreateDirectory(_work);
        foreach (string file in Directory.GetFiles(_template))
            File.Copy(file, Path.Combine(_work, Path.GetFileName(file)));
    }

    [IterationCleanup]
    public void DeleteWork() => StoredFieldWorkload.TryDelete(_work);

    [Benchmark]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void ForceMerge() => Merge(_work, ExperimentalCodecs.PolicyByteFor(Codec));

    internal static void Merge(string path, byte policy)
    {
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            CompressionPolicy = (FieldCompressionPolicy)policy,
            MergePolicy = NoMergePolicy.Instance,
            UseCompoundFile = false,
        });
        writer.ForceMerge(1);
        writer.Commit();
    }

    /// <summary>Stored-field bytes after merging, measured once per process outside the timed region.</summary>
    internal static long MergedStoredBytes(string dataset, string codec)
        => MergedBytes.GetOrAdd($"{dataset}|{codec}", _ =>
        {
            ExperimentalCodecs.RegisterAll();
            string path = StoredFieldWorkload.TemporaryPath($"merge-measure-{dataset}-{codec}");
            try
            {
                byte policy = ExperimentalCodecs.PolicyByteFor(codec);
                StoredFieldWorkload.BuildIndex(path, StoredFieldWorkload.GetDataset(dataset), policy, SourceSegments);
                Merge(path, policy);
                StoredFieldWorkload.SemanticHash(path);
                var live = IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false)!.SegmentIds;
                return live.Sum(segment =>
                    new FileInfo(Path.Combine(path, segment + ".fdt")).Length +
                    new FileInfo(Path.Combine(path, segment + ".fdx")).Length);
            }
            finally
            {
                StoredFieldWorkload.TryDelete(path);
            }
        });
}

#endregion

#region Configuration and columns

/// <summary>Shared configuration and size columns for the stored-field benchmarks.</summary>
internal sealed class StoredFieldBenchmarkConfig : ManualConfig
{
    /// <summary>Codecs compared through the stored-fields path: the shipping policies, plus BCL Zstandard on .NET 11.</summary>
    internal static IReadOnlyList<string> PolicyCodecs { get; } =
#if NET11_0_OR_GREATER
        ["None", "Deflate", "Brotli", "Lz4", "Snappy", "Zstandard", "Bcl-Zstandard-L3"];
#else
        ["None", "Deflate", "Brotli", "Lz4", "Snappy", "Zstandard"];
#endif

    public StoredFieldBenchmarkConfig()
    {
        AddColumnProvider(DefaultColumnProviders.Instance);
        AddColumn(StatisticColumn.Min);
        AddColumn(StatisticColumn.Max);
        AddColumn(new SizeColumn("RawBytes"));
        AddColumn(new SizeColumn("EncodedBytes"));
        AddColumn(new SizeColumn("SizeRatio"));
        AddColumn(new SizeColumn("DocsPerSecond"));
        AddExporter(MarkdownExporter.GitHub);
        AddExporter(HtmlExporter.Default);
        AddLogger(ConsoleLogger.Default);
        AddValidator(JitOptimizationsValidator.FailOnError);
        AddValidator(ExecutionValidator.FailOnError);
    }

    /// <summary>
    /// Size facts measured outside the timed region: raw and encoded bytes (B1 per sample, B2 and B3
    /// the stored-field files, B4 the merged files), their size ratio, and B2 indexing rate.
    /// </summary>
    private sealed class SizeColumn(string metric) : IColumn
    {
        public string Id => "StoredField" + metric;
        public string ColumnName => metric;
        public bool AlwaysShow => true;
        public ColumnCategory Category => ColumnCategory.Custom;
        public int PriorityInCategory => 2;
        public bool IsNumeric => true;
        public UnitType UnitType => UnitType.Dimensionless;
        public string Legend => metric switch
        {
            "SizeRatio" => "Raw block bytes / encoded bytes; a size ratio, not a speed ratio",
            "DocsPerSecond" => "Documents indexed per second (B2 only)",
            _ => "Exact byte count measured outside the timed region",
        };

        public string GetValue(Summary summary, BenchmarkCase benchmarkCase)
        {
            string? codec = Parameter(benchmarkCase, "Codec") as string;
            string? dataset = Parameter(benchmarkCase, "Dataset") as string;
            if (codec is null || dataset is null)
                return "N/A";

            var type = benchmarkCase.Descriptor.Type;
            if (metric == "DocsPerSecond")
            {
                if (type != typeof(StoredFieldIndexingBenchmarks) || summary[benchmarkCase]?.ResultStatistics is not { Mean: > 0 } stats)
                    return "N/A";
                return (StoredFieldWorkload.DocumentCount / (stats.Mean / 1e9)).ToString("F0", CultureInfo.InvariantCulture);
            }

            long raw;
            long encoded;
            if (type == typeof(RealBlockCodecBenchmarks))
            {
                (raw, encoded) = RealBlockCodecBenchmarks.SampleSizes(codec, dataset,
                    Parameter(benchmarkCase, "Blocks") as string ?? "all");
            }
            else
            {
                raw = StoredFieldWorkload.RawBlocks(dataset).Sum(static block => (long)block.Length);
                encoded = type == typeof(StoredFieldMergeBenchmarks)
                    ? StoredFieldMergeBenchmarks.MergedStoredBytes(dataset, codec)
                    : StoredFieldWorkload.Preflight(dataset, codec).StoredBytes;
            }

            return metric switch
            {
                "RawBytes" => raw.ToString(CultureInfo.InvariantCulture),
                "EncodedBytes" => encoded.ToString(CultureInfo.InvariantCulture),
                "SizeRatio" => ((double)raw / encoded).ToString("F3", CultureInfo.InvariantCulture),
                _ => throw new InvalidOperationException($"Unknown stored-field metric '{metric}'."),
            };
        }

        public string GetValue(Summary summary, BenchmarkCase benchmarkCase, SummaryStyle style)
            => GetValue(summary, benchmarkCase);

        public bool IsAvailable(Summary summary) => true;

        public bool IsDefault(Summary summary, BenchmarkCase benchmarkCase) => false;

        private static object? Parameter(BenchmarkCase benchmarkCase, string name)
        {
            foreach (var item in benchmarkCase.Parameters.Items)
            {
                if (item.Definition.Name == name)
                    return item.Value;
            }

            return null;
        }
    }
}

#endregion
