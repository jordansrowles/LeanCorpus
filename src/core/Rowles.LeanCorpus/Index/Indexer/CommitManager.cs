using System.Diagnostics;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Index.Compatibility;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// Static helpers for the two-phase commit lifecycle, commit-file I/O, and
/// recovery. All state is accessed via the single <see cref="IndexWriter"/> parameter.
/// </summary>
internal static partial class CommitManager
{
    public static void CommitWithLocks(IndexWriter writer)
    {
        writer.Config.ValidatePlatform();
        lock (writer.MergeIoLock)
        lock (writer.WriteLock)
        {
            // The writer may have failed while this waited, with only part of a change left in it.
            writer.ThrowIfIndexingFailedWithCause();
            if (writer.PreparedGeneration >= 0)
            {
                var publishContext = StartDiagnostics(writer, CommitOperation.PublishPreparedCommit, writer.PreparedGeneration);
                Exception? publishFailure = null;
                try
                {
                    PublishPreparedCommit(writer, publishContext);
                }
                catch (Exception exception)
                {
                    publishFailure = exception;
                    throw;
                }
                finally
                {
                    FinishDiagnostics(writer, publishContext, publishFailure, activity: null);
                }

                Diagnostics.AsyncIndexingDiagnostics.RecordCommit(writer.CommittedSegments.Count);
                return;
            }

            using var activity = Diagnostics.LeanCorpusActivitySource.Source
                .StartActivity(Diagnostics.LeanCorpusActivitySource.Commit);
            activity?.SetTag("index.commit_generation", writer.CommitGeneration + 1);
            activity?.SetTag("index.commit.durable", writer.Config.DurableCommits);
            activity?.SetTag("index.commit.compound", writer.Config.UseCompoundFile);
            activity?.SetTag("store.kind", "mmap");

            var context = StartDiagnostics(writer, CommitOperation.Commit, writer.CommitGeneration + 1);
            Exception? failure = null;
            var sw = Stopwatch.StartNew();
            try
            {
                CommitCore(writer, context);
            }
            catch (Exception exception)
            {
                failure = exception;
                throw;
            }
            finally
            {
                FinishDiagnostics(writer, context, failure, activity);
            }

            sw.Stop();
            writer.Config.Metrics.RecordCommit(sw.Elapsed);
            Diagnostics.AsyncIndexingDiagnostics.RecordCommit(writer.CommittedSegments.Count);

            activity?.SetTag("index.segment_count", writer.CommittedSegments.Count);
        }
    }

    /// <summary>Starts writer-owned diagnostics for a commit-publishing operation (ADR055).</summary>
    private static CommitDiagnosticsContext StartDiagnostics(IndexWriter writer, CommitOperation operation, int generation)
    {
        var context = new CommitDiagnosticsContext(
            operation,
            generation,
            writer.Config.DurableCommits,
            writer.Config.UseCompoundFile,
            writer.CompoundPacks,
            writer.PackTotalsAtLastOperation);
        context.OnPublished = writer.RecordPublication;
        context.TestObserver = writer.CheckpointObserver;
        writer.ActiveCommit = context;
        return context;
    }

    /// <summary>Publishes the operation's diagnostics, keeping partial evidence when it failed.</summary>
    private static void FinishDiagnostics(
        IndexWriter writer,
        CommitDiagnosticsContext context,
        Exception? failure,
        Activity? activity)
    {
        writer.ActiveCommit = null;
        var diagnostics = context.Complete(writer.DurabilityBaseline, failure);
        writer.PackTotalsAtLastOperation = context.PacksAtEnd;
        var checkpoints = context.Checkpoints.ToArray();
        writer.PublishCommitDiagnostics(diagnostics, checkpoints);
        writer.Trace?.AddCommit(diagnostics.Operation, diagnostics.Generation, diagnostics.StartedAt, checkpoints);

        if (activity is null)
            return;
        activity.SetTag("index.commit.succeeded", diagnostics.Succeeded);
        if (diagnostics.FailedPhase is { } failedPhase)
            activity.SetTag("index.commit.failed_phase", CommitPhaseNames.Get(failedPhase));
    }

    /// <summary>Discards diagnostics for an operation that ended without writing a commit.</summary>
    private static void AbandonDiagnostics(IndexWriter writer) => writer.ActiveCommit = null;

    private static void PublishPreparedCommit(IndexWriter writer, CommitDiagnosticsContext context)
    {
        var dirPath = writer.Directory.DirectoryPath;
        var pendingPath = Path.Combine(dirPath, $"segments_{writer.PreparedGeneration}.pending");
        var finalPath = Path.Combine(dirPath, $"segments_{writer.PreparedGeneration}");

        // Files may have gone since the commit was prepared, and publishing lets the last commit be deleted.
        RequireFiles(writer, writer.StagedSegments);

        context.Reach(StoreCheckpoint.BeforeCommitPublication);
        context.BeginPhase(CommitPhase.Publication);
        var publishedCommit = FileOpenRetry.Move(pendingPath, finalPath, overwrite: false);
        context.EndPhase(CommitPhase.Publication);
        context.Reach(StoreCheckpoint.AfterCommitPublication);
        if (!writer.Config.DurableCommits)
            DirtyFileTracker.Forget(finalPath);
        // The rename is the irreversible publication boundary. Establish the published
        // state before doing anything that can throw, so a later failure cannot be rolled
        // back over the commit file that readers can already observe.
        writer.CommitGeneration = writer.PreparedGeneration;
        writer.ContentToken = writer.PreparedContentToken;
        // ContentChangedSinceCommit already tells whether anything changed after preparing. The next commit needs it,
        // or readers would take that commit for this one.
        writer.PreparedGeneration = -1;
        writer.PreparedSegments = null;
        writer.StagedSegments = [];
        writer.ForgetDeletesSincePrepare();

        try
        {
            if (writer.Config.DurableCommits)
            {
                context.BeginPhase(CommitPhase.PostPublicationDirectoryPersistence);
                var publicationSync = writer.Config.PreparedCommitPublicationSync;
                if (publicationSync is not null)
                    publicationSync(dirPath);
                else
                    context.RecordPostPublicationDirectory(DirectoryFsync.Sync(dirPath, strict: true));
                context.EndPhase(CommitPhase.PostPublicationDirectoryPersistence);
                context.Reach(StoreCheckpoint.AfterPublicationDirectoryPersist);
                DirtyFileTracker.MarkSynced(publishedCommit);
                DirtyFileTracker.MarkDurableGeneration(dirPath, writer.CommitGeneration);
            }

            context.BeginPhase(CommitPhase.Cleanup);
            writer.Config.DeletionPolicy.OnCommit(dirPath, writer.CommitGeneration,
                SnapshotManager.GetSnapshotProtectedSegments(writer));
            CleanupObsoleteMergeSegments(writer);
            PruneDeletionGenerations(writer);

            MergeScheduler.ScheduleBackgroundMerge(writer);
            context.EndPhase(CommitPhase.Cleanup);
        }
        catch
        {
            // Publication already happened. Continuing would permit file deletion or a
            // second publication attempt against an in-memory state that cannot be rolled back.
            writer.MarkIndexingFailed();
            throw;
        }
    }

    private static void CommitCore(IndexWriter writer, CommitDiagnosticsContext context)
    {
        context.BeginPhase(CommitPhase.Flush);
        DwptManager.WaitForPendingFlushes(writer);
        DwptManager.FlushDwptPool(writer);
        DwptManager.WaitForPendingFlushes(writer);
        context.EndPhase(CommitPhase.Flush);

        // Apply pending deletes to all committed segments after flush.
        // This covers both: queued deletes targeting previously committed
        // docs, and deletes queued before any segment existed (preFlushCount
        // was 0, so the old pre-flush pass would have skipped them).
        ApplyPendingDeletes(writer, context);

        if (writer.ContentChangedSinceCommit)
            writer.ContentToken++;

        writer.CommitGeneration++;
        context.Generation = writer.CommitGeneration;
        context.BeginPhase(CommitPhase.MetadataPreparation);
        WriteCommitStats(writer);
        context.EndPhase(CommitPhase.MetadataPreparation);
        WriteCommitFile(writer);
        writer.ContentChangedSinceCommit = false;
        context.BeginPhase(CommitPhase.Cleanup);
        writer.Config.DeletionPolicy.OnCommit(writer.Directory.DirectoryPath, writer.CommitGeneration,
            SnapshotManager.GetSnapshotProtectedSegments(writer));
        CleanupObsoleteMergeSegments(writer);
        PruneDeletionGenerations(writer);

        // Schedule background merge after commit is fully written — segment files must
        // remain intact while WriteCommitStats opens them for scanning.
        MergeScheduler.ScheduleBackgroundMerge(writer);
        context.EndPhase(CommitPhase.Cleanup);
    }

    private static void ApplyPendingDeletes(IndexWriter writer, CommitDiagnosticsContext? context)
    {
        if (writer.DeleteQueue.Count == 0)
        {
            writer.ApplyAllPendingDeletes();
            return;
        }

        context?.BeginPhase(CommitPhase.ApplyDeletes);
        writer.ApplyAllPendingDeletes();
        context?.EndPhase(CommitPhase.ApplyDeletes);
    }

    public static void LoadLatestCommit(IndexWriter writer)
    {
        var directory = writer.Directory;
        var config = writer.Config;
        IndexOpenGuard.EnsureNoBlockingMigration(directory, config.CompatibilityMode);
        var recovery = IndexRecovery.RecoverLatestCommit(
            directory.DirectoryPath,
            cleanupOrphans: true,
            catalog: config.CodecCatalog,
            beforeMutation: state => VectorMutationGuard.EnsureCanRewrite(directory, state.SegmentInfos));
        if (recovery is not null)
            VectorMutationGuard.EnsureCanRewrite(directory, recovery.SegmentInfos);
        var occupiedSegmentIds = SegmentFileSet.FindSegmentIds(directory.ListAll(), config.CodecCatalog);
        writer.InitialiseNextSegmentOrdinal(GetNextSegmentOrdinal(
            (recovery?.SegmentIds ?? []).Concat(occupiedSegmentIds)));
        if (recovery is null)
        {
            writer.AnalysisIdentities = AnalysisIdentityTracker.Create(
                config, writer.DefaultAnalyser, new Dictionary<string, string>(StringComparer.Ordinal), hasCommittedSegments: false);
            return;
        }
        IndexOpenGuard.EnsureCanOpenSegments(
            directory,
            recovery.SegmentIds,
            config.CompatibilityMode,
            forWriting: true,
            config.CodecCatalog);

        writer.CommitGeneration = recovery.Generation;
        writer.ContentToken = recovery.ContentToken;
        writer.RecordPublication(recovery.Generation);

        var dirPath = directory.DirectoryPath;
        writer.CommittedSegments.AddRange(recovery.SegmentInfos);
        writer.CheckedSegmentIds.UnionWith(recovery.SegmentIds);
        writer.AnalysisIdentities = AnalysisIdentityTracker.Create(
            config, writer.DefaultAnalyser, recovery.FieldAnalysisIdentities, recovery.SegmentInfos.Count > 0);

        writer.DurabilityBaseline = writer.DurabilityBaseline with { OpenedGeneration = recovery.Generation };
        if (config.DurableCommits)
        {
            var segmentIds = new HashSet<string>(writer.CommittedSegments.Count, StringComparer.Ordinal);
            foreach (var segment in writer.CommittedSegments)
                segmentIds.Add(segment.SegmentId);
            var baseline = DirtyFileTracker.RequireDurabilityBaseline(
                dirPath,
                recovery.Generation,
                directory.ListAll().Where(fileName => BelongsToCommittedSegment(fileName, segmentIds)));
            writer.DurabilityBaseline = new DurabilityBaselineDiagnostics(
                recovery.Generation,
                baseline.Required,
                baseline.FilesExamined,
                baseline.FilesRegistered,
                ConsumedByOperation: false);
            writer.DurabilityBaselinePending = baseline.Required;
        }

#pragma warning disable CS0618 // Deprecated sequence ranges stay supported until 5.0 (ADR061).
        if (config.TrackSequenceNumbers)
        {
            long nextSequenceNumber = 0;
            foreach (var seg in writer.CommittedSegments)
            {
                if (seg.MaxSequenceNumber is long maxSequenceNumber)
                    nextSequenceNumber = Math.Max(nextSequenceNumber, maxSequenceNumber + 1);
            }
            writer.NextSequenceNumberMut = nextSequenceNumber;
        }
#pragma warning restore CS0618
    }

    private static int GetNextSegmentOrdinal(IEnumerable<string> segmentIds)
    {
        int nextOrdinal = 0;
        foreach (string segmentId in segmentIds)
        {
            if (!segmentId.StartsWith("seg_", StringComparison.Ordinal) ||
                !int.TryParse(segmentId.AsSpan("seg_".Length), out int ordinal))
            {
                continue;
            }

            nextOrdinal = Math.Max(nextOrdinal, checked(ordinal + 1));
        }

        return nextOrdinal;
    }

    public static int PrepareCommit(IndexWriter writer)
    {
        writer.Config.ValidatePlatform();
        WaitForBackgroundMerges(writer);
        lock (writer.MergeIoLock)
        lock (writer.WriteLock)
        {
            writer.ThrowIfIndexingFailedWithCause();
            var (rollbackSegments, rollbackContentToken) = CapturePublishedState(writer);
            return RunWithDiagnostics(writer, CommitOperation.PrepareCommit, (w, context) =>
            {
                context.BeginPhase(CommitPhase.Flush);
                DwptManager.WaitForPendingFlushes(w);
                DwptManager.FlushDwptPool(w);
                DwptManager.WaitForPendingFlushes(w);
                context.EndPhase(CommitPhase.Flush);

                ApplyPendingDeletes(w, context);

                if (w.ContentChangedSinceCommit)
                    w.ContentToken++;

                int gen = w.CommitGeneration + 1;
                context.Generation = gen;
                context.BeginPhase(CommitPhase.MetadataPreparation);
                WriteCommitStats(w, generationOverride: gen);
                context.EndPhase(CommitPhase.MetadataPreparation);
                WriteCommitFile(w, pending: true, generationOverride: gen);
                w.ContentChangedSinceCommit = false;

                w.PreparedGeneration = gen;
                w.PreparedSegments = rollbackSegments;
                w.PreparedContentToken = w.ContentToken;
                w.PreparedRollbackContentToken = rollbackContentToken;
                w.StagedSegments = [.. w.CommittedSegments.Select(static segment => segment.DeepCopy())];
                w.KeepDeletesSincePrepare();

                return gen;
            });
        }
    }

    /// <summary>
    /// Runs an operation that may publish a commit. Its diagnostics are published when it wrote a
    /// commit marker or failed, and discarded when it ended without writing one.
    /// </summary>
    private static int RunWithDiagnostics(
        IndexWriter writer,
        CommitOperation operation,
        Func<IndexWriter, CommitDiagnosticsContext, int> body)
    {
        var context = StartDiagnostics(writer, operation, writer.CommitGeneration + 1);
        Exception? failure = null;
        try
        {
            return body(writer, context);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            if (failure is not null || context.WroteCommitMarker)
                FinishDiagnostics(writer, context, failure, activity: null);
            else
                AbandonDiagnostics(writer);
        }
    }

    /// <summary>
    /// Returns to the last published commit, keeping every change made after the abandoned one was prepared. An update
    /// is a delete and a document, so keeping only one of them would lose data.
    /// </summary>
    public static void RollbackPrepared(IndexWriter writer)
    {
        var directoryPath = writer.Directory.DirectoryPath;
        if (writer.PreparedGeneration < 0)
            return;

        var pendingPath = Path.Combine(directoryPath,
            $"segments_{writer.PreparedGeneration}.pending");
        bool pendingRemoved = true;
        try
        {
            FileOpenRetry.Delete(pendingPath);
        }
        catch (Exception ex)
        {
            // Keep the prepared segment files: deleting them while the marker survives would leave a
            // marker that names missing files. Reopen recovery discards the marker and then the files.
            pendingRemoved = false;
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "rollback pending-file delete");
        }

        if (writer.PreparedSegments is not null)
        {
            var rollbackSegments = writer.PreparedSegments;
            var rollbackIds = new HashSet<string>(
                rollbackSegments.Select(static s => s.SegmentId),
                StringComparer.Ordinal);
            var stagedIds = writer.StagedSegments.Select(static segment => segment.SegmentId).ToHashSet(StringComparer.Ordinal);
            var addedSincePrepare = writer.CommittedSegments
                .Where(segment => !stagedIds.Contains(segment.SegmentId))
                .ToList();
            if (pendingRemoved)
                writer.ObsoleteMergeSegments.UnionWith(stagedIds.Except(rollbackIds, StringComparer.Ordinal));

            writer.CommittedSegments.Clear();
            writer.CommittedSegments.AddRange(rollbackSegments);
            writer.CommittedSegments.AddRange(addedSincePrepare);
            writer.ReleaseRolledBackVectorDimensions();
            writer.ContentChangedSinceCommit = writer.RequeueDeletesSincePrepare() || addedSincePrepare.Count > 0;
        }

        writer.ContentToken = writer.PreparedRollbackContentToken;
        writer.PreparedGeneration = -1;
        writer.PreparedSegments = null;
        writer.StagedSegments = [];
        try
        {
            CleanupObsoleteMergeSegments(writer);
            PruneDeletionGenerations(writer);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The rollback is complete. The next commit removes what is left.
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(exception, "rollback file cleanup");
        }
    }

    private static SegmentInfo CloneSegmentInfo(SegmentInfo segment) => segment.DeepCopy();

    private static (List<SegmentInfo> Segments, long ContentToken) CapturePublishedState(IndexWriter writer)
    {
        var recovery = IndexRecovery.RecoverLatestCommit(
            writer.Directory.DirectoryPath,
            cleanupOrphans: false,
            writer.Config.CodecCatalog);
        // Recovery falls back to an older commit when the newest cannot be read. Rolling back to that would drop the
        // changes of the newest.
        if ((recovery?.Generation ?? 0) < writer.CurrentCommitGeneration)
            throw new IOException($"The published commit segments_{writer.CurrentCommitGeneration} could not be read, so no commit was prepared. Try again.");
        if (recovery is null)
            return ([], 0);

        var publishedSegments = new List<SegmentInfo>(recovery.SegmentIds.Count);
        foreach (SegmentInfo segment in recovery.SegmentInfos)
            publishedSegments.Add(CloneSegmentInfo(segment));

        return (publishedSegments, recovery.ContentToken);
    }
}
