using System.Diagnostics;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Diagnostics;

/// <summary>Store snapshots and the bounded Store trace (ADR055).</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Diagnostics)]
public sealed class StoreSnapshotTests : IDisposable
{
    private readonly string _dir;

    public StoreSnapshotTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "store_snapshot_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose() => TestDirectoryFixture.TryDeleteDirectory(_dir);

    [Fact(DisplayName = "Store Snapshot: Compound Member Slices Are Grouped Under Their Physical Mapping")]
    public void CompoundMemberSlices_AreGroupedUnderTheirPhysicalMapping()
    {
        var config = new IndexWriterConfig { UseCompoundFile = true, MergePolicy = NoMergePolicy.Instance };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            AddDocuments(writer, 5);
            writer.Commit();
        }

        using var directory = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(5, searcher.Search(new TermQuery("body", "snapshot"), 10, TestContext.Current.CancellationToken).TotalHits);

        var snapshot = directory.CaptureDiagnostics(new StoreSnapshotOptions { IncludeFiles = true });

        var compound = Assert.Single(snapshot.Files, static file => file.IsCompound);
        Assert.Equal(1, compound.MappingOwners);
        // Resident readers keep member slices open over the one container mapping between queries.
        Assert.True(compound.SharedSlices >= 1, $"Expected member slices over the container, saw {compound.SharedSlices}.");
        Assert.True(compound.Leases >= 1);
        Assert.True(compound.MappedBytes > 0);
        Assert.True(snapshot.SharedSlices >= compound.SharedSlices);
        Assert.True(snapshot.ActiveMappings >= 1);
        Assert.Equal(snapshot.Files.Sum(static file => file.MappedBytes), snapshot.MappedBytes);
        Assert.Null(snapshot.DirectoryPath);
        Assert.Equal(nameof(MMapDirectory), snapshot.DirectoryImplementation);
        // One physical file, however many members are read from it.
        Assert.True(compound.SharedSlices > 1, $"Expected several member slices over the container, saw {compound.SharedSlices}.");
        Assert.Equal(snapshot.Files.Sum(static file => file.SharedSlices), snapshot.SharedSlices);
        Assert.Equal(new FileInfo(Directory.GetFiles(_dir, "*.cfs").Single()).Length, compound.MappedBytes);
    }

    [Fact(DisplayName = "Store Snapshot: A Leased Delete Shows As Pending On Its File")]
    public void LeasedDelete_ShowsAsPendingOnItsFile()
    {
        using var directory = new MMapDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "pending.bin"), new byte[4096]);
        using (var input = directory.OpenInput("pending.bin"))
        {
            directory.DeleteFile("pending.bin");

            var snapshot = directory.CaptureDiagnostics(new StoreSnapshotOptions { IncludeFiles = true, IncludePaths = true });

            Assert.Equal(1, snapshot.PendingDeletes);
            Assert.Equal(1, snapshot.OpenInputs);
            Assert.Equal(_dir, snapshot.DirectoryPath);
            var file = Assert.Single(snapshot.Files);
            Assert.Equal("pending.bin", file.FileName);
            Assert.True(file.DeletePending);
            Assert.Equal(1, file.Leases);
            Assert.Equal(1, file.MappingOwners);
            Assert.Equal(4096, file.MappedBytes);
            Assert.Contains("delete pending", snapshot.Format(), StringComparison.Ordinal);
        }

        var after = directory.CaptureDiagnostics(new StoreSnapshotOptions { IncludeFiles = true });
        Assert.Equal(0, after.PendingDeletes);
        Assert.Equal(0, after.OpenInputs);
        Assert.Empty(after.Files);
    }

    [Fact(DisplayName = "Store Snapshot: Writer Capture Includes The Last Commit And Baseline Without File Names")]
    public void WriterCapture_IncludesTheLastCommitAndBaselineWithoutFileNames()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { DurableCommits = true });
        Assert.Equal(DirectoryPersistenceCapability.Unknown, writer.CaptureStoreDiagnostics().DirectoryPersistence);

        AddDocuments(writer, 3);
        writer.Commit();
        var snapshot = writer.CaptureStoreDiagnostics();

        Assert.Same(writer.LastCommitDiagnostics, snapshot.LastCommit);
        Assert.Equal(-1, snapshot.DurabilityBaseline!.Value.OpenedGeneration);
        Assert.NotEqual(DirectoryPersistenceCapability.Unknown, snapshot.DirectoryPersistence);
        Assert.Empty(snapshot.Files);
        Assert.Empty(snapshot.Trace);
        Assert.Null(snapshot.DirectoryPath);

        string text = snapshot.Format();
        Assert.Contains("Last commit:", text, StringComparison.Ordinal);
        Assert.Contains("DataFilePersistence", text, StringComparison.Ordinal);
        Assert.DoesNotContain(_dir, text, StringComparison.Ordinal);
        Assert.All(Directory.GetFiles(_dir), path => Assert.DoesNotContain(Path.GetFileName(path), text, StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Store Snapshot: Checkpoint Trace Records Flush, Pack And Commit Boundaries In Order")]
    public void CheckpointTrace_RecordsFlushPackAndCommitBoundariesInOrder()
    {
        var config = new IndexWriterConfig
        {
            DurableCommits = true,
            UseCompoundFile = true,
            MergePolicy = NoMergePolicy.Instance,
            StoreTraceLevel = StoreTraceLevel.Checkpoints,
        };
        using var writer = new IndexWriter(new MMapDirectory(_dir), config);
        AddDocuments(writer, 3);
        writer.Commit();

        var trace = writer.CaptureStoreDiagnostics().Trace;
        Assert.Equal(
        [
            StoreCheckpoint.SegmentFilesComplete,
            StoreCheckpoint.CompoundTemporaryClosed,
            StoreCheckpoint.CompoundPublished,
            StoreCheckpoint.CompoundLooseMembersDeleted,
            StoreCheckpoint.DurabilityCandidatesSelected,
            StoreCheckpoint.DataFilesPersisted,
            StoreCheckpoint.CommitMarkerTemporaryWritten,
            StoreCheckpoint.CommitMarkerTemporaryPersisted,
            StoreCheckpoint.BeforeCommitPublication,
            StoreCheckpoint.AfterCommitPublication,
            StoreCheckpoint.AfterPublicationDirectoryPersist,
            StoreCheckpoint.CommitReturned,
        ], trace.Select(static entry => entry.Checkpoint!.Value));
        Assert.All(trace.Take(4), static entry => Assert.Null(entry.Operation));
        Assert.All(trace.Skip(4), static entry =>
        {
            Assert.Equal(CommitOperation.Commit, entry.Operation);
            Assert.Equal(1, entry.Generation);
        });
        Assert.DoesNotContain(trace, static entry => entry.FileName is not null);
    }

    [Fact(DisplayName = "Store Snapshot: Verbose Trace Names Each Persisted Data File")]
    public void VerboseTrace_NamesEachPersistedDataFile()
    {
        var config = new IndexWriterConfig { DurableCommits = true, StoreTraceLevel = StoreTraceLevel.Verbose };
        using var writer = new IndexWriter(new MMapDirectory(_dir), config);
        AddDocuments(writer, 3);
        writer.Commit();

        var files = writer.CaptureStoreDiagnostics().Trace.Where(static entry => entry.FileName is not null).ToArray();
        Assert.Equal(writer.LastCommitDiagnostics!.Durability.PersistedFiles, files.Length);
        Assert.Equal(writer.LastCommitDiagnostics.Durability.PersistedBytes, files.Sum(static entry => entry.Bytes));
        // Segment files and the commit's statistics file are the commit's data files.
        Assert.All(files, static entry => Assert.True(
            entry.FileName!.StartsWith("seg_", StringComparison.Ordinal) || entry.FileName.StartsWith("stats_", StringComparison.Ordinal),
            entry.FileName));
        Assert.All(files, static entry => Assert.True(entry.Bytes > 0));
        // Every file of the commit but the commit file itself, each once and with its own size.
        Assert.Equal(
            Directory.GetFiles(_dir).Select(static path => (Name: Path.GetFileName(path), new FileInfo(path).Length))
                .Where(static file => file.Name.StartsWith("seg_", StringComparison.Ordinal) || file.Name.StartsWith("stats_", StringComparison.Ordinal))
                .OrderBy(static file => file.Name, StringComparer.Ordinal),
            files.Select(static entry => (Name: entry.FileName!, Length: entry.Bytes)).OrderBy(static file => file.Name, StringComparer.Ordinal));
    }

    [Fact(DisplayName = "Store Snapshot: Trace Is Bounded And Counts What It Drops")]
    public void Trace_IsBoundedAndCountsWhatItDrops()
    {
        // A background merge would add its own checkpoint after the last commit.
        var config = new IndexWriterConfig
        {
            DurableCommits = false, StoreTraceLevel = StoreTraceLevel.Checkpoints, MergePolicy = NoMergePolicy.Instance
        };
        using var writer = new IndexWriter(new MMapDirectory(_dir), config);
        // Each non-durable commit reaches at least four checkpoints.
        for (int i = 0; i < (StoreTrace.Capacity / 4) + 10; i++)
        {
            AddDocuments(writer, 1);
            writer.Commit();
        }

        var snapshot = writer.CaptureStoreDiagnostics();
        Assert.Equal(StoreTrace.Capacity, snapshot.Trace.Count);
        Assert.True(snapshot.DroppedTraceEvents > 0);
        Assert.Equal(StoreCheckpoint.CommitReturned, snapshot.Trace[^1].Checkpoint);
        Assert.Equal(writer.LastCommitDiagnostics!.Generation, snapshot.Trace[^1].Generation);
    }

    [Fact(DisplayName = "Store Snapshot: Capture Performs No Filesystem Operations")]
    public void Capture_PerformsNoFilesystemOperations()
    {
        using var directory = new MMapDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "observed.bin"), new byte[128]);
        using var input = directory.OpenInput("observed.bin");

        // Filesystem operations are traced on their own source; capture must start none on this thread.
        int thread = Environment.CurrentManagedThreadId;
        var observed = new List<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Rowles.LeanCorpus.FileSystem",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = activity =>
            {
                if (Environment.CurrentManagedThreadId == thread)
                    lock (observed) observed.Add(activity.OperationName);
            },
        };
        ActivitySource.AddActivityListener(listener);

        using (var files = new Fixtures.FileOperationLog(_dir))
        {
            _ = directory.CaptureDiagnostics(new StoreSnapshotOptions { IncludeFiles = true, IncludePaths = true });
            Assert.True(files.IsEmpty);
        }

        Assert.Empty(observed);
        // Windows does not move a folder with an open file in it.
        if (OperatingSystem.IsWindows())
            return;
        // The open file is described from memory: it is still there when the folder is not.
        string moved = _dir + "-moved";
        Directory.Move(_dir, moved);
        try
        {
            Assert.Equal(128, Assert.Single(directory.CaptureDiagnostics(new StoreSnapshotOptions { IncludeFiles = true }).Files).MappedBytes);
        }
        finally
        {
            Directory.Move(moved, _dir);
        }
    }

    [Fact(DisplayName = "Store Snapshot: Capture Tolerates Concurrent Open And Close")]
    public async Task Capture_ToleratesConcurrentOpenAndClose()
    {
        using var directory = new MMapDirectory(_dir);
        for (int i = 0; i < 4; i++)
            await File.WriteAllBytesAsync(Path.Combine(_dir, $"churn{i}.bin"), new byte[8192], TestContext.Current.CancellationToken);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var churn = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var input = directory.OpenInput($"churn{i}.bin");
                using var slice = input.OpenSharedSlice(0, 1024);
            }
        }, TestContext.Current.CancellationToken)).ToArray();

        int captures = 0;
        while (!stop.IsCancellationRequested)
        {
            var snapshot = directory.CaptureDiagnostics(new StoreSnapshotOptions { IncludeFiles = true });
            Assert.InRange(snapshot.OpenInputs, 0, 4);
            Assert.True(snapshot.SharedSlices >= 0);
            Assert.True(snapshot.FileLeases >= 0);
            Assert.All(snapshot.Files, static file => Assert.InRange(file.MappingOwners, 0, 1));
            captures++;
        }

        await Task.WhenAll(churn);
        Assert.True(captures > 0);
        Assert.Equal(0, directory.CaptureDiagnostics().OpenInputs);
    }

    private static void AddDocuments(IndexWriter writer, int count)
    {
        for (int i = 0; i < count; i++)
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", $"snapshot document {i}"));
            writer.AddDocument(document);
        }
    }
}
