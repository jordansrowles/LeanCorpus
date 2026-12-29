using Rowles.LeanCorpus.Tests.Core.Index;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Diagnostics;

/// <summary>Commit phase, checkpoint, durability and pack evidence from <see cref="IndexWriter.LastCommitDiagnostics"/> (ADR055).</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Diagnostics)]
public sealed class CommitDiagnosticsTests : IDisposable
{
    private readonly string _dir;

    public CommitDiagnosticsTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "commit_diagnostics_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose() => TestDirectoryFixture.TryDeleteDirectory(_dir);

    [Fact(DisplayName = "Commit Diagnostics: Durable Commit Reaches Every Checkpoint In Protocol Order")]
    public void DurableCommit_ReachesEveryCheckpointInProtocolOrder()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { DurableCommits = true });
        Assert.Null(writer.LastCommitDiagnostics);

        AddDocuments(writer, 3);
        writer.Commit();

        Assert.Equal(
        [
            StoreCheckpoint.DurabilityCandidatesSelected,
            StoreCheckpoint.DataFilesPersisted,
            StoreCheckpoint.CommitMarkerTemporaryWritten,
            StoreCheckpoint.CommitMarkerTemporaryPersisted,
            StoreCheckpoint.BeforeCommitPublication,
            StoreCheckpoint.AfterCommitPublication,
            StoreCheckpoint.AfterPublicationDirectoryPersist,
            StoreCheckpoint.CommitReturned,
        ], writer.LastCommitCheckpoints.Select(static record => record.Checkpoint));
        Assert.True(writer.LastCommitCheckpoints.Zip(writer.LastCommitCheckpoints.Skip(1))
            .All(static pair => pair.First.OffsetStopwatchTicks <= pair.Second.OffsetStopwatchTicks));

        var diagnostics = writer.LastCommitDiagnostics!;
        Assert.Equal(CommitOperation.Commit, diagnostics.Operation);
        Assert.Equal(1, diagnostics.Generation);
        Assert.True(diagnostics.Succeeded);
        Assert.Null(diagnostics.FailedPhase);
        Assert.True(diagnostics.Durable);
        Assert.Equal(Enum.GetValues<CommitPhase>(), diagnostics.Phases.Select(static phase => phase.Phase));

        CommitPhase[] completed =
        [
            CommitPhase.Flush, CommitPhase.MetadataPreparation, CommitPhase.DurabilitySelection,
            CommitPhase.DataFilePersistence, CommitPhase.PrePublicationDirectoryPersistence, CommitPhase.MarkerWrite,
            CommitPhase.MarkerPersistence, CommitPhase.Publication, CommitPhase.PostPublicationDirectoryPersistence,
            CommitPhase.Cleanup,
        ];
        foreach (var phase in completed)
            Assert.Equal(CommitPhaseStatus.Completed, diagnostics.GetPhase(phase).Status);
        Assert.Equal(CommitPhaseStatus.NotApplicable, diagnostics.GetPhase(CommitPhase.ApplyDeletes).Status);
        Assert.Equal(CommitPhaseStatus.NotApplicable, diagnostics.GetPhase(CommitPhase.Merge).Status);
        Assert.True(diagnostics.Duration >= diagnostics.Phases.Max(static phase => phase.Duration));

        var durability = diagnostics.Durability;
        Assert.True(durability.CandidateFiles > 0);
        Assert.True(durability.CandidateBytes > 0);
        Assert.Equal(durability.CandidateFiles, durability.PersistenceRequests);
        Assert.Equal(durability.CandidateFiles, durability.PersistedFiles);
        Assert.Equal(durability.CandidateBytes, durability.PersistedBytes);
        Assert.Equal(0, durability.MissingFiles);
        Assert.True(diagnostics.CommitMarkerBytes > 0);
        Assert.Equal("atomic-move", diagnostics.PublicationStrategy);
        Assert.Contains(diagnostics.PrePublicationDirectoryPersistence, ObservedDirectoryResults);
        Assert.Contains(diagnostics.PostPublicationDirectoryPersistence, ObservedDirectoryResults);
        Assert.Equal(-1, diagnostics.DurabilityBaseline.OpenedGeneration);
        Assert.False(diagnostics.DurabilityBaseline.Required);
    }

    [Fact(DisplayName = "Commit Diagnostics: Non-durable Commit Marks Durability Phases Not Applicable")]
    public void NonDurableCommit_MarksDurabilityPhasesNotApplicable()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { DurableCommits = false });
        AddDocuments(writer, 2);
        writer.Commit();

        var diagnostics = writer.LastCommitDiagnostics!;
        Assert.True(diagnostics.Succeeded);
        Assert.False(diagnostics.Durable);
        foreach (var phase in new[]
        {
            CommitPhase.DurabilitySelection, CommitPhase.DataFilePersistence, CommitPhase.PrePublicationDirectoryPersistence,
            CommitPhase.MarkerPersistence, CommitPhase.PostPublicationDirectoryPersistence,
        })
        {
            Assert.Equal(CommitPhaseStatus.NotApplicable, diagnostics.GetPhase(phase).Status);
        }

        Assert.Equal(CommitPhaseStatus.Completed, diagnostics.GetPhase(CommitPhase.Publication).Status);
        Assert.Equal(default, diagnostics.Durability);
        Assert.Equal(DirectoryPersistenceResult.NotApplicable, diagnostics.PrePublicationDirectoryPersistence);
        Assert.Equal(DirectoryPersistenceResult.NotApplicable, diagnostics.PostPublicationDirectoryPersistence);
        Assert.Equal(
        [
            StoreCheckpoint.CommitMarkerTemporaryWritten,
            StoreCheckpoint.BeforeCommitPublication,
            StoreCheckpoint.AfterCommitPublication,
            StoreCheckpoint.CommitReturned,
        ], writer.LastCommitCheckpoints.Select(static record => record.Checkpoint));
    }

    [Fact(DisplayName = "Commit Diagnostics: Compound Packing Inside Commit Is Attributed To The Operation")]
    public void CompoundPackingInsideCommit_IsAttributedToTheOperation()
    {
        var config = new IndexWriterConfig { DurableCommits = true, UseCompoundFile = true, MergePolicy = NoMergePolicy.Instance };
        using var writer = new IndexWriter(new MMapDirectory(_dir), config);
        AddDocuments(writer, 4);
        writer.Commit();

        var diagnostics = writer.LastCommitDiagnostics!;
        Assert.True(diagnostics.CompoundFiles);
        Assert.Equal(1, diagnostics.CompoundPackingDuringOperation.Packs);
        Assert.True(diagnostics.CompoundPackingDuringOperation.Members > 1);
        Assert.True(diagnostics.CompoundPackingDuringOperation.InputBytes > 0);
        Assert.True(diagnostics.CompoundPackingDuringOperation.OutputBytes > diagnostics.CompoundPackingDuringOperation.InputBytes);
        Assert.Equal(default, diagnostics.CompoundPackingBeforeOperation);

        // The pack removed loose members, so the durable commit persisted fewer objects.
        Assert.True(diagnostics.Durability.CandidateFiles < diagnostics.CompoundPackingDuringOperation.Members);
    }

    [Fact(DisplayName = "Commit Diagnostics: Background Flush Packing Is Attributed Before Or During The Operation")]
    public void BackgroundFlushPacking_IsAttributedBeforeOrDuringTheOperation()
    {
        var config = new IndexWriterConfig
        {
            DurableCommits = true,
            UseCompoundFile = true,
            MaxBufferedDocs = 2,
            MergePolicy = NoMergePolicy.Instance,
        };
        using var writer = new IndexWriter(new MMapDirectory(_dir), config);
        AddDocuments(writer, 2);
        writer.Commit();
        var first = writer.LastCommitDiagnostics!;

        AddDocuments(writer, 6);
        writer.Commit();
        var second = writer.LastCommitDiagnostics!;

        int packs = second.CompoundPackingBeforeOperation.Packs + second.CompoundPackingDuringOperation.Packs;
        Assert.True(packs >= 3, $"Expected at least three packs for six documents at two per flush, saw {packs}.");
        Assert.Equal(2, second.Generation);
        // The first background flush can finish before Commit starts as well as during it.
        Assert.Equal(1, first.CompoundPackingBeforeOperation.Packs + first.CompoundPackingDuringOperation.Packs);
    }

    [Fact(DisplayName = "Commit Diagnostics: Reopen Baseline Is Reported And Consumed By The First Durable Commit")]
    public void ReopenBaseline_IsReportedAndConsumedByTheFirstDurableCommit()
    {
        var config = new IndexWriterConfig { DurableCommits = true };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            AddDocuments(writer, 3);
            writer.Commit();
        }

        int files = Directory.GetFiles(_dir).Count(static file => Path.GetFileName(file).StartsWith("seg_", StringComparison.Ordinal));

        // A new process has no record of the generation being durable.
        DirtyFileTracker.ForgetDirectory(_dir);

        using (var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { DurableCommits = true }))
        {
            AddDocuments(writer, 1);
            writer.Commit();
            var first = writer.LastCommitDiagnostics!;
            Assert.Equal(1, first.DurabilityBaseline.OpenedGeneration);
            Assert.True(first.DurabilityBaseline.Required);
            Assert.Equal(files, first.DurabilityBaseline.FilesExamined);
            Assert.Equal(first.DurabilityBaseline.FilesExamined, first.DurabilityBaseline.FilesRegistered);
            Assert.True(first.DurabilityBaseline.ConsumedByOperation);
            Assert.True(first.Durability.CandidateFiles > first.DurabilityBaseline.FilesRegistered);

            AddDocuments(writer, 1);
            writer.Commit();
            var second = writer.LastCommitDiagnostics!;
            Assert.True(second.DurabilityBaseline.Required);
            Assert.False(second.DurabilityBaseline.ConsumedByOperation);
            Assert.True(second.Durability.CandidateFiles < first.Durability.CandidateFiles);
        }

        // The same process already made the generation durable, so reopening needs no baseline.
        using (var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { DurableCommits = true }))
        {
            AddDocuments(writer, 1);
            writer.Commit();
            Assert.Equal(3, writer.LastCommitDiagnostics!.DurabilityBaseline.OpenedGeneration);
            Assert.False(writer.LastCommitDiagnostics.DurabilityBaseline.Required);
        }
    }

    [Fact(DisplayName = "Commit Diagnostics: Prepared Commit Publishes Only On The Second Phase")]
    public void PreparedCommit_PublishesOnlyOnTheSecondPhase()
    {
        using (var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { DurableCommits = true }))
            PrepareAndPublish(writer);

        // The published commit is known to be on disk, so the next writer has nothing to flush again.
        using var next = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { DurableCommits = true });
        AddDocuments(next, 1);
        next.Commit();
        Assert.False(next.LastCommitDiagnostics!.DurabilityBaseline.Required);
    }

    private void PrepareAndPublish(IndexWriter writer)
    {
        AddDocuments(writer, 2);

        writer.PrepareCommit();
        var prepared = writer.LastCommitDiagnostics!;
        Assert.Equal(CommitOperation.PrepareCommit, prepared.Operation);
        Assert.True(prepared.Succeeded);
        Assert.Equal(CommitPhaseStatus.Completed, prepared.GetPhase(CommitPhase.DataFilePersistence).Status);
        Assert.Equal(CommitPhaseStatus.NotApplicable, prepared.GetPhase(CommitPhase.Cleanup).Status);
        Assert.DoesNotContain(writer.LastCommitCheckpoints, static record => record.Checkpoint == StoreCheckpoint.BeforeCommitPublication);

        // A reader does not see it yet.
        Assert.Equal(0, CommittedDocuments());

        writer.Commit();
        Assert.Equal(2, CommittedDocuments());
        var published = writer.LastCommitDiagnostics!;
        Assert.Equal(CommitOperation.PublishPreparedCommit, published.Operation);
        Assert.Equal(prepared.Generation, published.Generation);
        Assert.Equal(CommitPhaseStatus.NotApplicable, published.GetPhase(CommitPhase.Flush).Status);
        Assert.Equal(CommitPhaseStatus.Completed, published.GetPhase(CommitPhase.Publication).Status);
        Assert.Equal(CommitPhaseStatus.Completed, published.GetPhase(CommitPhase.Cleanup).Status);
        Assert.Empty(DirtyFileTracker.Snapshot(_dir, static name => name.StartsWith("segments_", StringComparison.Ordinal)));
        Assert.Equal(
        [
            StoreCheckpoint.BeforeCommitPublication,
            StoreCheckpoint.AfterCommitPublication,
            StoreCheckpoint.AfterPublicationDirectoryPersist,
            StoreCheckpoint.CommitReturned,
        ], writer.LastCommitCheckpoints.Select(static record => record.Checkpoint));
    }

    [Fact(DisplayName = "Commit Diagnostics: Failure Inside A Phase Keeps Completed Evidence")]
    public void FailureInsideAPhase_KeepsCompletedEvidence()
    {
        var config = new IndexWriterConfig
        {
            DurableCommits = true,
            PreparedCommitPublicationSync = static _ => throw new IOException("injected publication barrier failure"),
        };
        var writer = new IndexWriter(new MMapDirectory(_dir), config);
        try
        {
            AddDocuments(writer, 2);
            writer.PrepareCommit();
            Assert.Throws<IOException>(writer.Commit);

            var diagnostics = writer.LastCommitDiagnostics!;
            Assert.Equal(CommitOperation.PublishPreparedCommit, diagnostics.Operation);
            Assert.False(diagnostics.Succeeded);
            Assert.Equal(CommitPhase.PostPublicationDirectoryPersistence, diagnostics.FailedPhase);
            Assert.Equal(nameof(IOException), diagnostics.FailureType);
            Assert.Equal(CommitPhaseStatus.Completed, diagnostics.GetPhase(CommitPhase.Publication).Status);
            Assert.Equal(CommitPhaseStatus.Failed, diagnostics.GetPhase(CommitPhase.PostPublicationDirectoryPersistence).Status);
            Assert.Equal(CommitPhaseStatus.NotReached, diagnostics.GetPhase(CommitPhase.Cleanup).Status);
            Assert.Equal(DirectoryPersistenceResult.Failed, diagnostics.PostPublicationDirectoryPersistence);
            Assert.DoesNotContain(writer.LastCommitCheckpoints, static record => record.Checkpoint == StoreCheckpoint.CommitReturned);
        }
        finally
        {
            try { writer.Dispose(); } catch (Exception) { /* The writer is failed by design. */ }
        }
    }

    [Fact(DisplayName = "Commit Diagnostics: Failure Between Phases Marks Later Phases Not Reached")]
    public void FailureBetweenPhases_MarksLaterPhasesNotReached()
    {
        var config = new IndexWriterConfig
        {
            DurableCommits = true,
        };
        var writer = new IndexWriter(new MMapDirectory(_dir), config);
        using var hooks = new WriterTestHooks(writer)
        {
            CommitBeforePublication = static _ => throw new InvalidOperationException("injected before publication")
        };
        try
        {
            AddDocuments(writer, 2);
            Assert.Throws<InvalidOperationException>(writer.Commit);

            var diagnostics = writer.LastCommitDiagnostics!;
            Assert.False(diagnostics.Succeeded);
            Assert.Null(diagnostics.FailedPhase);
            Assert.Equal(nameof(InvalidOperationException), diagnostics.FailureType);
            Assert.Equal(CommitPhaseStatus.Completed, diagnostics.GetPhase(CommitPhase.Flush).Status);
            Assert.Equal(CommitPhaseStatus.Completed, diagnostics.GetPhase(CommitPhase.MetadataPreparation).Status);
            Assert.Equal(CommitPhaseStatus.NotReached, diagnostics.GetPhase(CommitPhase.DataFilePersistence).Status);
            Assert.Equal(CommitPhaseStatus.NotReached, diagnostics.GetPhase(CommitPhase.Publication).Status);
            Assert.Equal(DirectoryPersistenceResult.NotReached, diagnostics.PrePublicationDirectoryPersistence);
        }
        finally
        {
            try { writer.Dispose(); } catch (Exception) { /* The writer may be failed by design. */ }
        }
    }

    [Fact(DisplayName = "Commit Diagnostics: Compaction Without A Merge Leaves The Last Commit Unchanged")]
    public void CompactionWithoutAMerge_LeavesTheLastCommitUnchanged()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { DurableCommits = true });
        AddDocuments(writer, 2);
        writer.Commit();
        var committed = writer.LastCommitDiagnostics;

        string[] files = [.. Directory.GetFiles(_dir).Order(StringComparer.Ordinal)];

        Assert.Equal(0, writer.Compact());
        Assert.Same(committed, writer.LastCommitDiagnostics);
        Assert.Equal(files, Directory.GetFiles(_dir).Order(StringComparer.Ordinal));

        // Nothing waits for the next commit either.
        AddDocuments(writer, 1);
        writer.Commit();
        using var directory = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal([2, 1], searcher.GetSegmentReaders().Select(static reader => reader.MaxDoc));
    }

    [Fact(DisplayName = "Commit Diagnostics: Compaction Reports Its Merge Phase")]
    public void Compaction_ReportsItsMergePhase()
    {
        var config = new IndexWriterConfig { DurableCommits = true, MergePolicy = NoMergePolicy.Instance };
        using var writer = new IndexWriter(new MMapDirectory(_dir), config);
        for (int i = 0; i < 3; i++)
        {
            AddDocuments(writer, 2);
            writer.Commit();
        }

        Assert.True(writer.Compact() >= 2);
        var diagnostics = writer.LastCommitDiagnostics!;
        Assert.Equal(CommitOperation.Compact, diagnostics.Operation);
        Assert.Equal(4, diagnostics.Generation);
        Assert.Equal(CommitPhaseStatus.Completed, diagnostics.GetPhase(CommitPhase.Merge).Status);
        Assert.Equal(CommitPhaseStatus.Completed, diagnostics.GetPhase(CommitPhase.Publication).Status);
        using var directory = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(6, Assert.Single(searcher.GetSegmentReaders()).MaxDoc);
    }

    [Fact(DisplayName = "Commit Diagnostics: Commit Metrics Use Only Bounded Tags")]
    public void CommitMetrics_UseOnlyBoundedTags()
    {
        var measurements = new ConcurrentBag<(string Instrument, KeyValuePair<string, object?>[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "Rowles.LeanCorpus" &&
                (instrument.Name.StartsWith("leancorpus.store.", StringComparison.Ordinal) ||
                 instrument.Name.StartsWith("leancorpus.index.commit.", StringComparison.Ordinal)))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => measurements.Add((instrument.Name, tags.ToArray())));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => measurements.Add((instrument.Name, tags.ToArray())));
        listener.Start();

        var config = new IndexWriterConfig { DurableCommits = true, UseCompoundFile = true, MergePolicy = NoMergePolicy.Instance };
        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            AddDocuments(writer, 3);
            writer.Commit();
            // The files of the first two commits go away, and one commit fails.
            AddDocuments(writer, 3);
            writer.Commit();
            Assert.Equal(2, writer.Compact());
            AddDocuments(writer, 1);
            using var hooks = new WriterTestHooks(writer)
            {
                CommitBeforePublication = static _ => throw new InvalidOperationException("injected before publication")
            };
            Assert.Throws<InvalidOperationException>(() => writer.Commit());
        }

        var observed = measurements.ToArray();
        string[] expected =
        [
            "leancorpus.index.commit.phase.duration",
            "leancorpus.index.commit.operations",
            "leancorpus.store.durability.candidate_files",
            "leancorpus.store.durability.candidate_bytes",
            "leancorpus.store.persistence.requests",
            "leancorpus.store.persistence.duration",
            "leancorpus.store.compound.packs",
            "leancorpus.store.compound.pack.duration",
        ];
        foreach (string name in expected)
            Assert.Contains(observed, measurement => measurement.Instrument == name);

        var allowedTagValues = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            // The documented vocabulary (docs/content/observability/08-instrument-inventory.md).
            ["phase"] = Enum.GetValues<CommitPhase>().Select(static phase => CommitPhaseNames.Get(phase)).ToHashSet(StringComparer.Ordinal),
            ["operation"] = Enum.GetValues<CommitOperation>().Select(static operation => CommitPhaseNames.Get(operation))
                .Concat(["open", "delete", "move", "copy", "move_directory", "delete_directory", "sync"])
                .ToHashSet(StringComparer.Ordinal),
            ["result"] = ["success", "failure", "unsupported", "skipped_unsupported", "deleted", "missing"],
            ["target"] = ["file", "directory"],
            ["origin"] = ["flush", "merge", "migration"],
            ["kind"] = ["mapped", "shared_slice"],
            ["durable"] = ["True", "False"],
        };
        Assert.Contains(observed, static measurement => measurement.Tags.Any(static tag => tag is { Key: "result", Value: "failure" }));
        Assert.Contains(observed, static measurement => measurement.Instrument == "leancorpus.store.deletes");
        foreach (var (instrument, tags) in observed)
        {
            foreach (var tag in tags)
            {
                Assert.True(allowedTagValues.TryGetValue(tag.Key, out var values), $"{instrument} has unexpected tag '{tag.Key}'.");
                Assert.Contains(Convert.ToString(tag.Value, System.Globalization.CultureInfo.InvariantCulture), values);
            }
        }
    }

    private static readonly DirectoryPersistenceResult[] ObservedDirectoryResults =
    [
        DirectoryPersistenceResult.Succeeded,
        DirectoryPersistenceResult.Unsupported,
        DirectoryPersistenceResult.SkippedUnsupported,
    ];

    /// <summary>How many documents a new reader of the folder sees.</summary>
    private int CommittedDocuments()
    {
        using var directory = new MMapDirectory(_dir);
        using var searcher = new IndexSearcher(directory);
        return searcher.Count(new MatchAllDocsQuery());
    }

    private static void AddDocuments(IndexWriter writer, int count)
    {
        for (int i = 0; i < count; i++)
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", $"commit diagnostics document {i}"));
            writer.AddDocument(document);
        }
    }
}
