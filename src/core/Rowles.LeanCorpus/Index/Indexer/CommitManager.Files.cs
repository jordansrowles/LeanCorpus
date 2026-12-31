using System.Diagnostics;
using System.Text.Json;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Indexer;

internal static partial class CommitManager
{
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
            FieldAnalysisIdentities = writer.AnalysisIdentities.Snapshot(),
            FieldUsages = writer.FieldUsages.Snapshot()
        };
        var commitJson = JsonSerializer.Serialize(commitData, LeanCorpusJsonContext.Default.CommitData);
        RecordWrittenFiles(writer, segmentIds, RequireCommittedFiles(writer));

        var fileContent = CommitFileFormat.Wrap(commitJson);
        context?.EndPhase(CommitPhase.MetadataPreparation);

        writer.NotifySyncPoint(WriterSyncPoint.CommitBeforePublication, detail: commitFile);

        if (writer.Config.DurableCommits)
        {
            try
            {
                SyncChangedFiles(writer, gen, context);
                context?.BeginPhase(CommitPhase.PrePublicationDirectoryPersistence);
                var directoryResult = DirectoryFsync.Sync(dirPath, strict: true);
                context?.RecordPrePublicationDirectory(directoryResult);
                context?.EndPhase(CommitPhase.PrePublicationDirectoryPersistence);
                IndexAtomicFileWriter.WriteText(commitFile, fileContent, durable: true, syncDirectory: true, context);
            }
            catch (DiskSyncException exception)
            {
                // Trying again could report success for data that never reached the disk, so the writer stops here.
                writer.MarkIndexingFailed(exception);
                throw;
            }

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
            {
                fileNames = [];
                deletionFiles.Add(owner, fileNames);
            }
            fileNames.Add(fileName);
        }

        var candidates = writer.CommittedSegments.Where(segment =>
            deletionFiles.TryGetValue(segment.SegmentId, out var fileNames)
            && fileNames.Exists(fileName => SegmentFileSet.IsUnselectedGenerationFile(segment.SegmentId, fileName, segment.DelGeneration, catalog))).ToList();
        if (candidates.Count == 0)
            return;

        List<CommitData> commits = IndexRecovery.ReadRetainedCommits(directoryPath, includePrepared: true);
        var snapshotsBySegment = CollectSnapshotGenerations(writer.HeldSnapshots);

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

    private static Dictionary<string, HashSet<int?>> CollectSnapshotGenerations(List<IndexSnapshot> snapshots)
    {
        var snapshotsBySegment = new Dictionary<string, HashSet<int?>>(StringComparer.Ordinal);
        foreach (IndexSnapshot snapshot in snapshots)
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
        return snapshotsBySegment;
    }
}
