using System.Diagnostics.Metrics;
using BenchmarkDotNet.Attributes;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Store;
using IODirectory = System.IO.Directory;
using LeanDocument = Rowles.LeanCorpus.Document.LeanDocument;
using LeanIndexWriter = Rowles.LeanCorpus.Index.Indexer.IndexWriter;
using LeanIndexWriterConfig = Rowles.LeanCorpus.Index.Indexer.IndexWriterConfig;
using LeanTextField = Rowles.LeanCorpus.Document.Fields.TextField;

namespace Rowles.LeanCorpus.Benchmarks;

/// <summary>Who is observing the Store while a benchmark runs (ADR055).</summary>
public enum StoreObservation
{
    /// <summary>No listener: the production default.</summary>
    None,

    /// <summary>A meter listener enabled for every <c>Rowles.LeanCorpus</c> instrument.</summary>
    Metrics,

    /// <summary>Metrics plus detailed measurement and, for commits, the verbose Store trace.</summary>
    Detailed,
}

/// <summary>
/// Cost of Store and commit telemetry at each new recording point, with no listener, with metrics
/// enabled and with detailed measurement (ADR055). Compare <see cref="StoreObservation.None"/> across
/// commits to measure the disabled-path cost, and the other modes against it to measure observation.
/// </summary>
[MemoryDiagnoser]
[JsonExporterAttribute.Full]
[MarkdownExporterAttribute.GitHub]
public class StoreTelemetryOverheadBenchmarks
{
    private const int FileBytes = 1 << 20;
    private const int ReadCount = 4096;
    private const int SessionBlock = 128;
    private const int Repetitions = 256;

    [Params(StoreObservation.None, StoreObservation.Metrics, StoreObservation.Detailed)]
    public StoreObservation Observation { get; set; }

    private string _root = string.Empty;
    private MMapDirectory? _directory;
    private IndexInput? _input;
    private MeterListener? _listener;
    private IDisposable? _detailed;
    private byte[] _payload = [];
    private int _commitDirectory;

    [GlobalSetup]
    public void Setup()
    {
        _root = Path.Combine(BenchmarkHelpers.TempRoot, $"lc-store-telemetry-{Guid.NewGuid():N}");
        IODirectory.CreateDirectory(_root);
        _payload = new byte[FileBytes];
        BenchmarkDeterministicRandom.Create("benchmark/store-telemetry/payload").NextBytes(_payload);
        File.WriteAllBytes(Path.Combine(_root, "data.bin"), _payload);
        _directory = new MMapDirectory(_root);
        _input = _directory.OpenInput("data.bin");

        if (Observation != StoreObservation.None)
        {
            _listener = new MeterListener
            {
                InstrumentPublished = static (instrument, listener) =>
                {
                    if (instrument.Meter.Name == "Rowles.LeanCorpus")
                        listener.EnableMeasurementEvents(instrument);
                },
            };
            _listener.SetMeasurementEventCallback<long>(static (_, _, _, _) => { });
            _listener.SetMeasurementEventCallback<int>(static (_, _, _, _) => { });
            _listener.SetMeasurementEventCallback<double>(static (_, _, _, _) => { });
            _listener.Start();
        }

        if (Observation == StoreObservation.Detailed)
            _detailed = FileSystemDiagnostics.BeginDetailedMeasurement();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _detailed?.Dispose();
        _listener?.Dispose();
        _input?.Dispose();
        _directory?.Dispose();
        if (IODirectory.Exists(_root))
            IODirectory.Delete(_root, recursive: true);
    }

    [Benchmark(Description = "Primitive public reads (per-call drain)")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public long PrimitiveReads()
    {
        var input = _input!;
        input.Seek(0);
        long sum = 0;
        for (int i = 0; i < ReadCount; i++)
            sum += input.ReadInt32();
        return sum;
    }

    [Benchmark(Description = "Read-session block decode")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public long ReadSessionDecode()
    {
        var input = _input!;
        long sum = 0;
        long position = 0;
        for (int block = 0; block < ReadCount / SessionBlock; block++)
        {
            var session = input.BeginReadSession();
            for (int i = 0; i < SessionBlock; i++)
                sum += session.ReadByte(ref position);
            session.Dispose();
        }
        return sum;
    }

    [Benchmark(Description = "Shared slice open and close")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int SharedSlices()
    {
        var input = _input!;
        int total = 0;
        for (int i = 0; i < Repetitions; i++)
        {
            using var slice = input.OpenSharedSlice(i * 64, 64);
            total += (int)slice.Length;
        }
        return total;
    }

    [Benchmark(Description = "Operation drain lease acquire and release")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int DrainLeases()
    {
        var drain = new OperationDrain();
        var owner = new object();
        for (int i = 0; i < Repetitions; i++)
        {
            var lease = drain.Acquire(owner);
            lease.Dispose();
        }
        drain.BeginDisposeAndWait();
        return Repetitions;
    }

    [Benchmark(Description = "File lifetime lease acquire and release")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int RegistryLeases()
    {
        var registry = _directory!.FileLifetimeStateForTesting;
        for (int i = 0; i < Repetitions; i++)
            registry.Acquire("data.bin").Dispose();
        return Repetitions;
    }

    [Benchmark(Description = "Buffered output write and close (1 MiB)")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public long BufferedOutput()
    {
        string path = Path.Combine(_root, "output.bin");
        using (var output = new IndexOutput(path))
            output.WriteBytes(_payload);
        long length = new FileInfo(path).Length;
        File.Delete(path);
        return length;
    }

    [Benchmark(Description = "Index ten documents and commit (non-durable)")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int Commit()
    {
        string path = Path.Combine(_root, $"commit-{_commitDirectory++}");
        var config = new LeanIndexWriterConfig
        {
            DurableCommits = false,
            StoreTraceLevel = Observation == StoreObservation.Detailed ? StoreTraceLevel.Verbose : StoreTraceLevel.Summary,
        };
        using (var writer = new LeanIndexWriter(new MMapDirectory(path), config))
        {
            for (int i = 0; i < 10; i++)
            {
                var document = new LeanDocument();
                document.Add(new LeanTextField("body", "store telemetry overhead benchmark document"));
                writer.AddDocument(document);
            }
            writer.Commit();
        }
        IODirectory.Delete(path, recursive: true);
        return 10;
    }
}
