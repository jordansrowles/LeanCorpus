using BenchmarkDotNet.Attributes;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Benchmarks;

/// <summary>
/// Measures the issue #59 durability and physical-file-count matrix (written for Windows, runs on every
/// platform). Fresh, repeated and reopened commits cover the lifecycle cells of Discussion #95; each
/// iteration's commit diagnostics and filesystem deltas are written as Store evidence (ADR055) from
/// iteration cleanup, outside the measured region.
/// </summary>
[MemoryDiagnoser]
[HtmlExporter]
[JsonExporterAttribute.Full]
[MarkdownExporterAttribute.GitHub]
[InvocationCount(1)]
public class WindowsFileSystemBenchmarks
{
    private string[] _documents = [];
    private string _path = string.Empty;
    private DefaultMetricsCollector _metrics = new();
    private FileSystemDiagnosticsSnapshot _before;
    private string _scenario = string.Empty;
    private IDisposable? _detailedDiagnostics;
    private readonly List<CommitDiagnostics> _commits = new(capacity: 8);
    private int _iteration;

    public static IEnumerable<int> DocCounts => BenchmarkData.GetDocCounts(BenchmarkData.DefaultDocCount);

    [ParamsSource(nameof(DocCounts))]
    public int DocumentCount { get; set; }

    [Params(false, true)]
    public bool DurableCommits { get; set; }

    [Params(false, true)]
    public bool UseCompoundFile { get; set; }

    [GlobalSetup]
    public void GlobalSetup() => _documents = BenchmarkData.BuildDocuments(DocumentCount);

    [IterationSetup(Targets = new[] { nameof(FreshCommit), nameof(RepeatedSmallCommits) })]
    public void IterationSetup()
    {
        _path = Path.Combine(BenchmarkHelpers.TempRoot, $"windows-filesystem-{Guid.NewGuid():N}");
        BeginMeasurement();
    }

    /// <summary>
    /// Builds the index the reopened scenario opens, outside the measured region, then forgets this
    /// process's durability record for it so the measured writer behaves as a new process would.
    /// </summary>
    [IterationSetup(Target = nameof(ReopenedCommits))]
    public void ReopenedIterationSetup()
    {
        _path = Path.Combine(BenchmarkHelpers.TempRoot, $"windows-filesystem-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_path);
        using (var directory = new MMapDirectory(_path))
        using (var writer = CreateWriter(directory))
        {
            for (int i = 0; i < _documents.Length; i++)
                writer.AddDocument(CreateDocument(i, _documents[i]));
            writer.Commit();
        }

        DirtyFileTracker.ForgetDirectory(_path);
        BeginMeasurement();
    }

    private void BeginMeasurement()
    {
        _metrics = new DefaultMetricsCollector();
        _commits.Clear();
        _detailedDiagnostics = FileSystemDiagnostics.BeginDetailedMeasurement();
        _before = FileSystemDiagnostics.GetSnapshot();
    }

    [IterationCleanup]
    public void IterationCleanup()
    {
        var after = FileSystemDiagnostics.GetSnapshot();
        var metrics = _metrics.GetSnapshot();
        int physicalFiles = Directory.Exists(_path) ? Directory.EnumerateFiles(_path).Count() : 0;
        Console.WriteLine(
            $"LCFS scenario={_scenario} durable={DurableCommits} compound={UseCompoundFile} " +
            $"fsync_ms={after.SyncElapsedMilliseconds - _before.SyncElapsedMilliseconds:F3} " +
            $"fsync_ops={after.SyncOperationCount - _before.SyncOperationCount} " +
            $"file_sync_ms={after.FileSyncElapsedMilliseconds - _before.FileSyncElapsedMilliseconds:F3} " +
            $"file_sync_ops={after.FileSyncCount - _before.FileSyncCount} " +
            $"directory_sync_ms={after.DirectorySyncElapsedMilliseconds - _before.DirectorySyncElapsedMilliseconds:F3} " +
            $"directory_sync_attempts={after.DirectorySyncAttemptCount - _before.DirectorySyncAttemptCount} " +
            $"directory_sync_successes={after.DirectorySyncSuccessCount - _before.DirectorySyncSuccessCount} " +
            $"directory_sync_unsupported={after.DirectorySyncUnsupportedCount - _before.DirectorySyncUnsupportedCount} " +
            $"directory_sync_skipped={after.DirectorySyncSkippedCount - _before.DirectorySyncSkippedCount} " +
            $"dirty_registrations={after.DirtyRegistrations - _before.DirtyRegistrations} " +
            $"dirty_snapshots={after.DirtySnapshotCount - _before.DirtySnapshotCount} " +
            $"dirty_scanned={after.DirtySnapshotEntriesScanned - _before.DirtySnapshotEntriesScanned} " +
            $"dirty_returned={after.DirtySnapshotEntriesReturned - _before.DirtySnapshotEntriesReturned} " +
            $"immediate_durable_atomic_writes={after.ImmediateDurableAtomicWriteCount - _before.ImmediateDurableAtomicWriteCount} " +
            $"index_input_opens={after.IndexInputOpenCount - _before.IndexInputOpenCount} " +
            $"mmf_creations={after.MemoryMappedFileCreationCount - _before.MemoryMappedFileCreationCount} " +
            $"mmf_view_creations={after.MemoryMappedViewCreationCount - _before.MemoryMappedViewCreationCount} " +
            $"active_lifetime_leases={after.ActiveLifetimeLeases} " +
            $"maximum_active_lifetime_leases={after.MaximumActiveLifetimeLeases} " +
            $"changed_sync_files={metrics.FileSyncFileCount} changed_sync_bytes={metrics.FileSyncBytes} " +
            $"retries={after.RetryCount - _before.RetryCount} " +
            $"retry_delay_ms={after.RetryDelayMilliseconds - _before.RetryDelayMilliseconds} " +
            $"files_created={after.FilesCreated - _before.FilesCreated} physical_files={physicalFiles}");
        StoreEvidenceWriter.Append(new StoreEvidenceRecord(
            StoreEvidenceWriter.SchemaVersion,
            StoreEvidenceWriter.EnvironmentInstanceId,
            nameof(WindowsFileSystemBenchmarks),
            _scenario,
            _iteration++,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [nameof(DocumentCount)] = DocumentCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                [nameof(DurableCommits)] = DurableCommits ? "true" : "false",
                [nameof(UseCompoundFile)] = UseCompoundFile ? "true" : "false",
            },
            [.. _commits],
            [.. _commits.Select(StoreEvidenceWriter.ClassifyLifecycle)],
            StoreFileSystemDelta.Between(_before, after),
            physicalFiles));
        _detailedDiagnostics?.Dispose();
        _detailedDiagnostics = null;
        RecentFeatureBenchmarkIndex.Delete(_path);
    }

    [Benchmark]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int FreshCommit()
    {
        _scenario = "fresh";
        Directory.CreateDirectory(_path);
        using var directory = new MMapDirectory(_path);
        using var writer = CreateWriter(directory);

        for (int i = 0; i < _documents.Length; i++)
            writer.AddDocument(CreateDocument(i, _documents[i]));
        writer.Commit();
        _commits.Add(writer.LastCommitDiagnostics!);
        return _documents.Length;
    }

    [Benchmark]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int RepeatedSmallCommits()
    {
        _scenario = "repeated";
        Directory.CreateDirectory(_path);
        using var directory = new MMapDirectory(_path);
        using var writer = CreateWriter(directory);

        int baselineCount = Math.Max(1, _documents.Length - 2);
        for (int i = 0; i < baselineCount; i++)
            writer.AddDocument(CreateDocument(i, _documents[i]));
        writer.Commit();
        _commits.Add(writer.LastCommitDiagnostics!);

        int indexed = baselineCount;
        for (int i = 0; i < 2; i++)
        {
            int sourceIndex = Math.Min(indexed, _documents.Length - 1);
            writer.AddDocument(CreateDocument(indexed, _documents[sourceIndex]));
            indexed++;
            writer.Commit();
            _commits.Add(writer.LastCommitDiagnostics!);
        }

        writer.Commit();
        _commits.Add(writer.LastCommitDiagnostics!);
        return indexed;
    }

    /// <summary>
    /// Opens an existing index as a new process would and commits twice: the first commit persists the
    /// reopen durability baseline (reopened-first), the second does not (reopened-steady).
    /// </summary>
    [Benchmark]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int ReopenedCommits()
    {
        _scenario = "reopened";
        using var directory = new MMapDirectory(_path);
        using var writer = CreateWriter(directory);

        int next = _documents.Length;
        for (int i = 0; i < 2; i++)
        {
            writer.AddDocument(CreateDocument(next + i, _documents[i % _documents.Length]));
            writer.Commit();
            _commits.Add(writer.LastCommitDiagnostics!);
        }

        return 2;
    }

    private IndexWriter CreateWriter(MMapDirectory directory) => new(directory, new IndexWriterConfig
    {
        MaxBufferedDocs = 1_000,
        RamBufferSizeMB = 256,
        DurableCommits = DurableCommits,
        UseCompoundFile = UseCompoundFile,
        MergePolicy = NoMergePolicy.Instance,
        Metrics = _metrics
    });

    private static LeanDocument CreateDocument(int id, string body)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        document.Add(new TextField("body", body, stored: true));
        document.Add(new StringField("category", $"category-{id % 32}"));
        document.Add(new NumericField("rank", id % 1_000));
        return document;
    }
}
