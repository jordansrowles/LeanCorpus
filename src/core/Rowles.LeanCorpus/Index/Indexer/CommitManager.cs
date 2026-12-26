using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Index.Backup;
using Rowles.LeanCorpus.Index.Compatibility;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// Static helpers for the two-phase commit lifecycle, commit-file I/O, and
/// recovery. All state is accessed via the single <see cref="IndexWriter"/> parameter.
/// </summary>
internal static class CommitManager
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

    public static void WriteCommitFile(IndexWriter writer, bool pending = false, int? generationOverride = null)
    {
        int gen = generationOverride ?? writer.CommitGeneration;
        var context = writer.ActiveCommit;
        if (context is not null)
            context.WroteCommitMarker = true;
        context?.BeginPhase(CommitPhase.MetadataPreparation);
        var dirPath = writer.Directory.DirectoryPath;
        var commitFile = Path.Combine(dirPath, $"segments_{gen}");
        if (pending)
            commitFile += ".pending";

        var segmentIds = new List<string>(writer.CommittedSegments.Count);
        foreach (var seg in writer.CommittedSegments)
            segmentIds.Add(seg.SegmentId);
        var commitData = new CommitData
        {
            Segments = segmentIds,
            SegmentStates = writer.CommittedSegments
                .Select(SegmentCommitState.FromSegmentInfo)
                .ToList(),
            Generation = gen,
            ContentToken = writer.ContentToken,
            FieldAnalysisIdentities = writer.AnalysisIdentities.Snapshot()
        };
        var commitJson = JsonSerializer.Serialize(commitData, LeanCorpusJsonContext.Default.CommitData);
        RecordWrittenFiles(writer, segmentIds, RequireCommittedFiles(writer));

        var fileContent = CommitFileFormat.Wrap(commitJson);
        context?.EndPhase(CommitPhase.MetadataPreparation);

        writer.NotifySyncPoint(WriterSyncPoint.CommitBeforePublication, detail: commitFile);

        if (writer.Config.DurableCommits)
        {
            SyncChangedFiles(writer, gen, context);
            context?.BeginPhase(CommitPhase.PrePublicationDirectoryPersistence);
            var directoryResult = DirectoryFsync.Sync(dirPath, strict: true);
            context?.RecordPrePublicationDirectory(directoryResult);
            context?.EndPhase(CommitPhase.PrePublicationDirectoryPersistence);
            IndexAtomicFileWriter.WriteText(commitFile, fileContent, durable: true, syncDirectory: true, context);
            if (!pending)
                DirtyFileTracker.MarkDurableGeneration(dirPath, gen);
        }
        else
        {
            IndexAtomicFileWriter.WriteText(commitFile, fileContent, durable: false, syncDirectory: true, context);
            // Non-durable commit files are publication markers, not inputs to a later
            // durable commit. Retaining every generation would grow process-wide state.
            DirtyFileTracker.Forget(commitFile);
        }

        if (!pending)
        {
            writer.AnalysisIdentities.OnCommitted(hasSegments: writer.CommittedSegments.Count > 0);
            writer.UnpublishedMergeOutputs.Clear();
        }
    }

    /// <summary>
    /// Refuses to publish a commit that could not be opened because one of its files has gone. The last commit stays.
    /// Returns the names of the files in the directory.
    /// </summary>
    private static HashSet<string> RequireCommittedFiles(IndexWriter writer) => RequireFiles(writer, writer.CommittedSegments);

    private static HashSet<string> RequireFiles(IndexWriter writer, IReadOnlyList<SegmentInfo> segments)
    {
        var fileNames = writer.Directory.ListAll().ToHashSet(StringComparer.Ordinal);
        foreach (var segment in segments)
            SegmentStructureValidator.RequireFiles(segment, fileNames);
        return fileNames;
    }

    /// <summary>
    /// Records the files of segments this writer produced as checked. Their checksums were worked out from
    /// the bytes as they were written, so no searcher needs to read them again (ADR066). The record holds the size and
    /// time that each file had then, so one that has changed since does not match it, and is read.
    /// </summary>
    private static void RecordWrittenFiles(IndexWriter writer, List<string> segmentIds, HashSet<string> fileNames)
    {
        var added = segmentIds.Where(segmentId => !writer.CheckedSegmentIds.Contains(segmentId))
            .ToHashSet(StringComparer.Ordinal);
        writer.CheckedSegmentIds.IntersectWith(segmentIds);
        if (added.Count == 0)
            return;

        writer.CheckedSegmentIds.UnionWith(added);
        var directory = writer.Directory;
        foreach (string fileName in fileNames)
        {
            if (!BelongsToCommittedSegment(fileName, added))
                continue;
            if (DirtyFileTracker.TryGetWrittenStamp(directory.DirectoryPath, fileName, out FileStamp written))
                directory.CheckedFiles.RecordValid(fileName, written);
        }
    }

    /// <summary>
    /// Deletes merge output that was adopted but never published, and merge sources that no
    /// retained commit or held snapshot references (ADR057). Runs during disposal after merges
    /// have stopped and after any prepared commit has been rolled back.
    /// </summary>
    internal static void DiscardUnpublishedMergeOutput(IndexWriter writer)
    {
        lock (writer.WriteLock)
        {
            if (writer.PreparedGeneration >= 0)
                return;

            var candidates = new HashSet<string>(writer.UnpublishedMergeOutputs, StringComparer.Ordinal);
            candidates.UnionWith(writer.ObsoleteMergeSegments);
            if (candidates.Count == 0)
                return;

            var retained = IndexRecovery.GetRetainedSegmentIds(writer.Directory.DirectoryPath);
            retained.UnionWith(SnapshotManager.GetSnapshotProtectedSegments(writer));
            foreach (string segmentId in candidates)
            {
                if (retained.Contains(segmentId))
                    continue;
                try
                {
                    DeleteSegmentFiles(segmentId, writer.Directory, writer.Config.CodecCatalog);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "dispose-unpublished-merge-output");
                }
            }
            writer.UnpublishedMergeOutputs.Clear();
            writer.ObsoleteMergeSegments.Clear();
        }
    }

    private static void SyncChangedFiles(IndexWriter writer, int generation, CommitDiagnosticsContext? context)
    {
        var stopwatch = Stopwatch.StartNew();
        long bytes = 0;
        int count = 0;
        context?.BeginPhase(CommitPhase.DurabilitySelection);

        string statsFileName = Path.GetFileName(IndexStats.GetStatsPath(
            writer.Directory.DirectoryPath, generation));
        var segmentIds = new HashSet<string>(writer.CommittedSegments.Count, StringComparer.Ordinal);
        foreach (var segment in writer.CommittedSegments)
            segmentIds.Add(segment.SegmentId);

        var dirtyFiles = DirtyFileTracker.Snapshot(
            writer.Directory.DirectoryPath,
            fileName => fileName.Equals(statsFileName, StringComparison.Ordinal) ||
                        BelongsToCommittedSegment(fileName, segmentIds));

        // Selection and persistence are observed separately (ADR055): candidates are the
        // dirty files this commit owns, requests are the persistence calls actually made.
        var candidates = new List<(DirtyFileTracker.DirtyFile File, long Length)>(dirtyFiles.Count);
        int skippedTemporary = 0;
        long candidateBytes = 0;
        foreach (var dirtyFile in dirtyFiles)
        {
            var fileName = Path.GetFileName(dirtyFile.Path);
            if (SegmentFileSet.IsTemporaryFileName(fileName, writer.Config.CodecCatalog))
            {
                skippedTemporary++;
                continue;
            }

            long length = TryGetFileLength(dirtyFile.Path);
            candidates.Add((dirtyFile, length));
            if (length > 0)
                candidateBytes += length;
        }

        context?.RecordCandidates(candidates.Count, candidateBytes, skippedTemporary);
        context?.EndPhase(CommitPhase.DurabilitySelection);
        context?.Reach(StoreCheckpoint.DurabilityCandidatesSelected);
        context?.BeginPhase(CommitPhase.DataFilePersistence);
        bool traceFiles = context is not null && writer.Trace is { RecordsFiles: true };

        foreach (var (dirtyFile, length) in candidates)
        {
            if (length < 0)
            {
                SkipMissing(dirtyFile, requested: false);
                continue;
            }

            try
            {
                long fileStartedAt = traceFiles ? Stopwatch.GetTimestamp() : 0;
                DirectoryFsync.SyncFile(dirtyFile.Path, strict: true);
                if (traceFiles)
                {
                    writer.Trace!.AddFilePersisted(context!.Operation, context.Generation, Path.GetFileName(dirtyFile.Path),
                        length, Stopwatch.GetTimestamp() - fileStartedAt);
                }
                bytes += length;
                count++;
                DirtyFileTracker.MarkSynced(dirtyFile);
                context?.RecordPersisted(length);
            }
            catch (IOException) when (!FileOpenRetry.FileExists(dirtyFile.Path))
            {
                SkipMissing(dirtyFile, requested: true);
            }
        }

        // Failed merge cleanup and external fault-injection tests can remove a process-written
        // file after the dirty snapshot was taken. Unless the commit needs it, discard only the
        // observed dirty version.
        void SkipMissing(DirtyFileTracker.DirtyFile dirtyFile, bool requested)
        {
            RequireCommittedFiles(writer);
            DirtyFileTracker.MarkSynced(dirtyFile);
            context?.RecordMissing(requested);
        }

        context?.EndPhase(CommitPhase.DataFilePersistence);
        context?.Reach(StoreCheckpoint.DataFilesPersisted);
        if (writer.DurabilityBaselinePending)
        {
            // The inherited files registered when the writer opened are now persisted.
            writer.DurabilityBaselinePending = false;
            context?.MarkBaselineConsumed();
        }

        stopwatch.Stop();
        writer.Config.Metrics.RecordFileSync(stopwatch.Elapsed, bytes, count);
    }

    private static long TryGetFileLength(string path)
    {
        try
        {
            return FileOpenRetry.GetFileLength(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return -1;
        }
    }

    private static bool BelongsToCommittedSegment(string fileName, HashSet<string> segmentIds)
        => SegmentFileSet.IsOwnedByAnySegment(fileName, segmentIds);

    public static void WriteCommitStats(IndexWriter writer, int? generationOverride = null)
    {
        var dirPath = writer.Directory.DirectoryPath;
        var segmentStatsForCommit = new List<SegmentStats>(writer.CommittedSegments.Count);

        foreach (var seg in writer.CommittedSegments)
        {
            var segmentStats = SegmentStats.TryLoadFrom(
                SegmentStats.GetStatsPathForRead(dirPath, seg.SegmentId, seg.DelGeneration));
            if (segmentStats is not null &&
                segmentStats.TotalDocCount == seg.DocCount &&
                segmentStats.LiveDocCount == seg.LiveDocCount)
            {
                segmentStatsForCommit.Add(segmentStats);
            }
            else if (AccumulateSegmentStatsByScan(seg, writer.Directory, writer.Config.CodecCatalog) is { } scannedStats)
            {
                scannedStats.WriteTo(SegmentStats.GetStatsPath(dirPath, seg.SegmentId, seg.DelGeneration));
                segmentStatsForCommit.Add(scannedStats);
            }
        }

        var stats = IndexStats.FromSegmentStats(segmentStatsForCommit);
        stats.WriteTo(IndexStats.GetStatsPath(dirPath, generationOverride ?? writer.CommitGeneration));
    }

    private static SegmentStats? AccumulateSegmentStatsByScan(
        SegmentInfo segment,
        MMapDirectory directory,
        CodecCatalog codecCatalog)
    {
        SegmentReader? reader = null;
        try
        {
            reader = new SegmentReader(directory, segment, codecCatalog);
        }
        catch (FileNotFoundException)
        {
            // A background merge may have deleted this segment's files.
            // Skip the segment rather than failing the commit.
            return null;
        }

        using (reader)
            return SegmentStats.FromSegmentReader(reader);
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

    public static void DeleteSegmentFiles(
        string segId,
        LeanDirectory directory,
        CodecCatalog? catalog = null)
    {
        SegmentFileSet.Enumerate(directory.DirectoryPath, segId, catalog)
            .DeleteAllOwnedFiles(directory, "segment file delete");
    }

    /// <summary>
    /// Deletes the deletion files that no commit and no held snapshot uses. The directory is listed once, and the kept
    /// commits are read once, only when a segment has a file that could go.
    /// </summary>
    internal static void PruneDeletionGenerations(IndexWriter writer)
    {
        string directoryPath = writer.Directory.DirectoryPath;
        CodecCatalog catalog = writer.Config.CodecCatalog;
        var deletionFiles = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string path in FileOpenRetry.EnumerateFiles(directoryPath))
        {
            string fileName = Path.GetFileName(path);
            if (!SegmentFileSet.MayBeGenerationFile(fileName) || !SegmentFileSet.TryGetOwnerCandidate(fileName, out string? owner))
                continue;
            if (!deletionFiles.TryGetValue(owner, out var fileNames))
                deletionFiles.Add(owner, fileNames = []);
            fileNames.Add(fileName);
        }

        var candidates = writer.CommittedSegments.Where(segment =>
            deletionFiles.TryGetValue(segment.SegmentId, out var fileNames)
            && fileNames.Exists(fileName => SegmentFileSet.IsUnselectedGenerationFile(segment.SegmentId, fileName, segment.DelGeneration, catalog))).ToList();
        if (candidates.Count == 0)
            return;

        List<CommitData> commits = IndexRecovery.ReadRetainedCommits(directoryPath, includePrepared: true);
        var snapshotsBySegment = new Dictionary<string, HashSet<int?>>(StringComparer.Ordinal);
        foreach (IndexSnapshot snapshot in writer.HeldSnapshots)
        {
            foreach (SegmentDescriptor segment in snapshot.Segments)
            {
                if (!snapshotsBySegment.TryGetValue(segment.SegmentId, out var generations))
                {
                    generations = [];
                    snapshotsBySegment.Add(segment.SegmentId, generations);
                }
                generations.Add(segment.DelGeneration);
            }
        }

        foreach (SegmentInfo current in candidates)
        {
            var protectedGenerations = new HashSet<int?> { current.DelGeneration };
            if (snapshotsBySegment.TryGetValue(current.SegmentId, out var snapshotGenerations))
                protectedGenerations.UnionWith(snapshotGenerations);
            protectedGenerations.UnionWith(IndexRecovery.GetRetainedDeletionGenerations(commits, current));

            SegmentFileSet.FromFileNames(current.SegmentId, deletionFiles[current.SegmentId], catalog)
                .PruneDeletionFiles(
                    writer.Directory,
                    protectedGenerations,
                    "obsolete deletion generation cleanup");
        }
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

    public static int CompactWithLocks(IndexWriter writer)
    {
        WaitForBackgroundMerges(writer);
        lock (writer.MergeIoLock)
        lock (writer.WriteLock)
        {
            writer.ThrowIfIndexingFailedWithCause();
            if (writer.PreparedGeneration >= 0)
                throw new InvalidOperationException(
                    "Cannot compact while a prepared commit is pending. Call Commit() or Rollback() first.");

            return RunWithDiagnostics(writer, CommitOperation.Compact, static (w, context) => CompactCore(w, context));
        }
    }

    private static int CompactCore(IndexWriter writer, CommitDiagnosticsContext context)
    {
        context.BeginPhase(CommitPhase.Flush);
        DwptManager.FlushDwptPool(writer);
        DwptManager.WaitForPendingFlushes(writer);
        context.EndPhase(CommitPhase.Flush);
        ApplyPendingDeletes(writer, context);

        var segmentsToMerge = writer.CommittedSegments.ToList();
        var protectedSegments = SnapshotManager.GetSnapshotProtectedSegments(writer);

        var mergeable = segmentsToMerge
            .Where(s => !protectedSegments.Contains(s.SegmentId))
            .ToList();

        // A lone segment is rewritten only when that reclaims deleted documents.
        var merger = CreateForegroundMerger(writer);
        if (mergeable.Count == 0 || (mergeable.Count == 1 && !merger.HasReclaimableDocuments(mergeable[0])))
            return PublishIfChanged(writer, context, 0);

        int mergeableCount = mergeable.Count;

        context.BeginPhase(CommitPhase.Merge);
        int localOrdinal = writer.ReserveSegmentOrdinal();
        var merged = merger.MergeAll(mergeable, ref localOrdinal, writer.CommitGeneration);
        context.EndPhase(CommitPhase.Merge);

        foreach (var seg in mergeable)
            writer.CommittedSegments.Remove(seg);
        // No output means no source document was live or retained, so the sources go without a replacement.
        if (merged is not null)
        {
            writer.CommittedSegments.Add(merged);
            writer.UnpublishedMergeOutputs.Add(merged.SegmentId);
        }
        writer.ContentChangedSinceCommit = true;

        PublishMaintenanceCommit(writer, context, mergeable);
        return mergeableCount;
    }

    /// <summary>
    /// Publishes adopted background merges and flushed segments when a maintenance operation had
    /// nothing of its own to merge, so the work is not discarded when the writer is disposed.
    /// </summary>
    private static int PublishIfChanged(IndexWriter writer, CommitDiagnosticsContext context, int result)
    {
        if (writer.ContentChangedSinceCommit)
            PublishMaintenanceCommit(writer, context, []);
        return result;
    }

    /// <summary>
    /// Publishes the writer's current segment set for Compact and ForceMerge, then retires consumed
    /// segments. Consumed segments join the obsolete set, which is deleted only after publication and
    /// only when no retained commit or held snapshot still references them (ADR036).
    /// </summary>
    private static void PublishMaintenanceCommit(
        IndexWriter writer,
        CommitDiagnosticsContext context,
        IReadOnlyList<SegmentInfo> consumed)
    {
        var dirPath = writer.Directory.DirectoryPath;
        var activeSegments = new HashSet<string>(
            writer.CommittedSegments.Select(static s => s.SegmentId), StringComparer.Ordinal);
        foreach (var seg in consumed)
        {
            if (!activeSegments.Contains(seg.SegmentId))
                writer.ObsoleteMergeSegments.Add(seg.SegmentId);
        }

        writer.ContentToken++;
        writer.CommitGeneration++;
        context.Generation = writer.CommitGeneration;
        context.BeginPhase(CommitPhase.MetadataPreparation);
        WriteCommitStats(writer);
        context.EndPhase(CommitPhase.MetadataPreparation);
        WriteCommitFile(writer);
        writer.ContentChangedSinceCommit = false;

        context.BeginPhase(CommitPhase.Cleanup);
        writer.Config.DeletionPolicy.OnCommit(dirPath, writer.CommitGeneration,
            SnapshotManager.GetSnapshotProtectedSegments(writer));
        CleanupObsoleteMergeSegments(writer);
        PruneDeletionGenerations(writer);
        context.EndPhase(CommitPhase.Cleanup);
    }

    public static int ForceMerge(IndexWriter writer, int maxSegments)
    {
        WaitForBackgroundMerges(writer);
        lock (writer.MergeIoLock)
        lock (writer.WriteLock)
        {
            writer.ThrowIfIndexingFailedWithCause();
            if (writer.PreparedGeneration >= 0)
                throw new InvalidOperationException(
                    "Cannot force-merge while a prepared commit is pending. Call Commit() or Rollback() first.");

            return RunWithDiagnostics(writer, CommitOperation.ForceMerge, (w, context) => ForceMergeCore(w, context, maxSegments));
        }
    }

    private static int ForceMergeCore(IndexWriter writer, CommitDiagnosticsContext context, int maxSegments)
    {
        context.BeginPhase(CommitPhase.Flush);
        DwptManager.FlushDwptPool(writer);
        DwptManager.WaitForPendingFlushes(writer);
        context.EndPhase(CommitPhase.Flush);
        ApplyPendingDeletes(writer, context);

        var protectedSegments = SnapshotManager.GetSnapshotProtectedSegments(writer);
        var allConsumed = new List<SegmentInfo>();
        int totalMerged = writer.CommittedSegments.Exists(segment => protectedSegments.Contains(segment.SegmentId))
            ? ForceMergeAroundProtected(writer, context, maxSegments, protectedSegments, allConsumed)
            : ForceMergeBalanced(writer, context, maxSegments, allConsumed);

        if (totalMerged > 0)
            PublishMaintenanceCommit(writer, context, allConsumed);
        else
            PublishIfChanged(writer, context, 0);

        return totalMerged;
    }

    /// <summary>
    /// Splits the segment list into at most <paramref name="maxSegments"/> contiguous groups with the
    /// smallest possible largest group (by document count), merges the groups concurrently up to
    /// <see cref="IndexWriterConfig.MaxConcurrentMerges"/>, and adopts every output in order.
    /// Contiguity preserves global document order.
    /// </summary>
    private static int ForceMergeBalanced(
        IndexWriter writer, CommitDiagnosticsContext context, int maxSegments, List<SegmentInfo> consumed)
    {
        var segments = writer.CommittedSegments.ToList();
        // One segment is the target of ForceMerge(1), so a lone segment is rewritten when that reclaims
        // deleted documents. A larger limit that is already met leaves every segment as it is.
        bool reclaimLoneSegment = maxSegments == 1 && segments.Count == 1
            && CreateForegroundMerger(writer).HasReclaimableDocuments(segments[0]);
        if (segments.Count <= maxSegments && !reclaimLoneSegment)
            return 0;

        int minimumSources = reclaimLoneSegment ? 1 : 2;
        var groups = PartitionContiguous(segments, maxSegments);
        var jobs = groups.Where(group => group.Count >= minimumSources).ToArray();
        if (jobs.Length == 0)
            return 0;

        var outputs = new SegmentInfo?[jobs.Length];
        var mergers = new SegmentMerger[jobs.Length];
        var ordinals = jobs.Select(group => writer.ReserveSegmentOrdinalRange(Math.Max(8, group.Count))).ToArray();
        int commitGeneration = writer.CommitGeneration;

        void MergeGroup(int i)
        {
            mergers[i] = CreateForegroundMerger(writer);
            int ordinal = ordinals[i];
            outputs[i] = mergers[i].MergeAll(jobs[i], ref ordinal, commitGeneration);
        }

        context.BeginPhase(CommitPhase.Merge);
        try
        {
            if (OperatingSystem.IsBrowser())
            {
                for (int i = 0; i < jobs.Length; i++)
                    MergeGroup(i);
            }
            else
            {
                Parallel.For(0, jobs.Length,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, writer.Config.MaxConcurrentMerges) },
                    MergeGroup);
            }
        }
        catch (Exception error) when (OperatingSystem.IsBrowser() || error is AggregateException)
        {
            // Nothing was adopted: completed outputs are unreferenced and the sources remain live.
            for (int i = 0; i < jobs.Length; i++)
            {
                if (outputs[i] is not { } output)
                    continue;
                try
                {
                    mergers[i].CleanupSegmentFiles(output);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    Diagnostics.LeanCorpusActivitySource.TraceSwallowed(cleanup, "force-merge-output-cleanup");
                }
            }
            if (error is not AggregateException ex)
                throw;
            var primary = ex.InnerExceptions.FirstOrDefault(static inner => inner is OperationCanceledException)
                ?? ex.InnerExceptions[0];
            ExceptionDispatchInfo.Capture(primary).Throw();
            throw;
        }
        finally
        {
            context.EndPhase(CommitPhase.Merge);
        }

        int merged = 0;
        int job = 0;
        var adopted = new List<SegmentInfo>(groups.Count);
        foreach (var group in groups)
        {
            if (group.Count < minimumSources)
            {
                adopted.AddRange(group);
                continue;
            }

            // No output means no document in the group was live or retained, so the group goes without a replacement.
            if (outputs[job++] is { } output)
            {
                adopted.Add(output);
                writer.UnpublishedMergeOutputs.Add(output.SegmentId);
            }
            consumed.AddRange(group);
            merged += group.Count;
        }

        if (merged > 0)
        {
            writer.CommittedSegments.Clear();
            writer.CommittedSegments.AddRange(adopted);
            writer.ContentChangedSinceCommit = true;
        }
        return merged;
    }

    /// <summary>
    /// Contiguous partition of <paramref name="segments"/> into at most <paramref name="maxGroups"/>
    /// groups minimising the largest group's document count. Among partitions with that bound it
    /// leaves as many segments unmerged as the group limit allows.
    /// </summary>
    internal static List<List<SegmentInfo>> PartitionContiguous(IReadOnlyList<SegmentInfo> segments, int maxGroups)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxGroups, 1);
        static long Weight(SegmentInfo segment) => Math.Max(1, segment.DocCount);

        long low = 0, high = 0;
        foreach (var segment in segments)
        {
            low = Math.Max(low, Weight(segment));
            high += Weight(segment);
        }
        while (low < high)
        {
            long bound = low + (high - low) / 2;
            int needed = 1;
            long sum = 0;
            foreach (var segment in segments)
            {
                if (sum + Weight(segment) > bound)
                {
                    needed++;
                    sum = 0;
                }
                sum += Weight(segment);
            }
            if (needed <= maxGroups)
                high = bound;
            else
                low = bound + 1;
        }

        var groups = new List<List<SegmentInfo>>(maxGroups);
        var current = new List<SegmentInfo>();
        long currentSum = 0;
        for (int i = 0; i < segments.Count; i++)
        {
            long weight = Weight(segments[i]);
            int remaining = segments.Count - i;
            int groupsAfterCurrent = maxGroups - groups.Count - 1;
            // Close the group when the bound is reached, or when every remaining segment can stay
            // on its own: merging more than the limit requires only rewrites data.
            if (current.Count > 0 && (currentSum + weight > low || remaining <= groupsAfterCurrent))
            {
                groups.Add(current);
                current = [];
                currentSum = 0;
            }
            current.Add(segments[i]);
            currentSum += weight;
        }
        if (current.Count > 0)
            groups.Add(current);
        return groups;
    }

    private static SegmentMerger CreateForegroundMerger(IndexWriter writer)
        => new(writer.Directory, writer.Config.MergePolicy,
            writer.Config.EffectiveSoftDeleteRetentionSeconds, writer.Config.HnswBuildConfig,
            useCompoundFile: writer.Config.UseCompoundFile,
            destinationVectorQuantisation: writer.Config.VectorQuantisation,
            hnswSeed: writer.Config.HnswSeed)
        {
            FileCatalog = writer.Config.CodecCatalog,
            StoredFieldCompression = writer.Config.CompressionPolicy,
            StoredFieldBlockSize = writer.Config.StoredFieldBlockSize,
            BKDMaxLeafSize = writer.Config.BKDMaxLeafSize,
            BuildVectorGraphs = writer.Config.BuildHnswOnFlush,
            Metrics = writer.Config.Metrics,
            PackStatistics = writer.CompoundPacks,
            Checkpoints = writer.Trace,
            MergeCancellation = writer.MergeCts.Token,
            CheckpointReached = writer.MergeCheckpointObserver
        };

    /// <summary>
    /// The 4.0 smallest-first loop, kept for a segment set that contains snapshot-protected
    /// segments, which cannot be merged.
    /// </summary>
    private static int ForceMergeAroundProtected(
        IndexWriter writer, CommitDiagnosticsContext context, int maxSegments,
        HashSet<string> protectedSegments, List<SegmentInfo> allConsumed)
    {
        int totalMerged = 0;
        while (writer.CommittedSegments.Count > maxSegments)
        {
            var mergeable = writer.CommittedSegments
                .Where(s => !protectedSegments.Contains(s.SegmentId))
                .ToList();

            if (mergeable.Count < 2)
                break;

            mergeable.Sort(static (a, b) => a.DocCount.CompareTo(b.DocCount));
            int count = Math.Min(mergeable.Count, writer.CommittedSegments.Count - maxSegments + 1);
            var toMerge = mergeable.GetRange(0, count);

            context.BeginPhase(CommitPhase.Merge);
            var merger = CreateForegroundMerger(writer);
            int localOrdinal = writer.ReserveSegmentOrdinal();
            var merged = merger.MergeAll(toMerge, ref localOrdinal, writer.CommitGeneration);
            context.EndPhase(CommitPhase.Merge);

            foreach (var seg in toMerge)
                writer.CommittedSegments.Remove(seg);
            // No output means no source document was live or retained.
            if (merged is not null)
            {
                writer.CommittedSegments.Add(merged);
                writer.UnpublishedMergeOutputs.Add(merged.SegmentId);
            }
            writer.ContentChangedSinceCommit = true;

            allConsumed.AddRange(toMerge);
            totalMerged += toMerge.Count;
        }

        return totalMerged;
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

    /// <summary>Waits until no background merge is running. None starts while this waits.</summary>
    private static void WaitForBackgroundMerges(IndexWriter writer)
    {
        lock (writer.MergeLock)
            writer.MergeWaiterCount++;
        try
        {
            while (true)
            {
                Task[] running;
                lock (writer.MergeLock)
                    running = writer.MergeTasks.Where(static task => !task.IsCompleted).ToArray();
                if (running.Length == 0)
                    return;
                Task.WhenAll(running).GetAwaiter().GetResult();
            }
        }
        finally
        {
            lock (writer.MergeLock)
                writer.MergeWaiterCount--;
        }
    }

    /// <summary>Deletes merged segments that nothing refers to.</summary>
    /// <param name="writer">The writer, whose write lock the caller holds.</param>
    /// <param name="duringLoad">
    /// Whether this follows a merge and not a commit or rollback. A caller may then still be opening the segments that
    /// <see cref="IndexWriter.GetNrtSegments"/> returned.
    /// </param>
    internal static void CleanupObsoleteMergeSegments(IndexWriter writer, bool duringLoad = false)
    {
        if (!duringLoad)
            writer.HandedOutSegments.Clear();
        if (writer.ObsoleteMergeSegments.Count == 0)
            return;

        var retainedSegments = IndexRecovery.GetRetainedSegmentIds(writer.Directory.DirectoryPath);
        var protectedSegments = SnapshotManager.GetSnapshotProtectedSegments(writer);
        protectedSegments.UnionWith(writer.HandedOutSegments);
        var stillObsolete = new List<string>();
        foreach (string segmentId in writer.ObsoleteMergeSegments)
        {
            if (retainedSegments.Contains(segmentId) || protectedSegments.Contains(segmentId))
            {
                stillObsolete.Add(segmentId);
                continue;
            }

            DeleteSegmentFiles(segmentId, writer.Directory, writer.Config.CodecCatalog);
        }

        writer.ObsoleteMergeSegments.Clear();
        foreach (string segmentId in stillObsolete)
            writer.ObsoleteMergeSegments.Add(segmentId);
    }
}
