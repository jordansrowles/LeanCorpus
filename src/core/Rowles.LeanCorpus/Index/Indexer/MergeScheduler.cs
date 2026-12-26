using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>Schedules bounded background merges without publishing user commits.</summary>
internal static class MergeScheduler
{
    public static void ScheduleBackgroundMerge(IndexWriter writer)
    {
        // Lock order is WriteLock, then MergeLock. Commit calls this while holding WriteLock, and a
        // cascade calls it from a merge continuation, so taking MergeLock first would deadlock them.
        lock (writer.WriteLock)
        lock (writer.MergeLock)
        {
            writer.MergeTasks.RemoveAll(static task => task.IsCompleted);

            // Disposal cancels before it waits for MergeTasks under this lock, so a merge scheduled
            // after cancellation is never added, and one added before is always waited for.
            if (writer.MergeCts.IsCancellationRequested)
                return;

            // Whoever waits for the merges to end would never get there if a load kept starting new ones.
            if (writer.MergeWaiterCount > 0)
                return;

            // RunningMergeCount, not MergeTasks.Count, bounds concurrency: a finishing merge's task is
            // still incomplete while its continuation schedules the cascade.
            while (Volatile.Read(ref writer.RunningMergeCount) < writer.Config.MaxConcurrentMerges)
            {
                SegmentInfo[] sources;
                FileSnapshotLease sourceFiles;
                int outputOrdinal;
                int commitGeneration;
                {
                    if (writer.PreparedGeneration >= 0)
                        break;

                    var protectedSegments = SnapshotManager.GetSnapshotProtectedSegments(writer);
                    foreach (string reserved in writer.ReservedMergeSegments)
                        protectedSegments.Add(reserved);

                    var selected = MergePolicySelection.Find(
                        writer.Config.MergePolicy, writer.CommittedSegments, protectedSegments, writer.Config.EffectiveSoftDeleteRetentionSeconds);
                    if (selected.Count < 2)
                        break;

                    var selectedIds = new HashSet<string>(
                        selected.Select(static segment => segment.SegmentId),
                        StringComparer.Ordinal);
                    var selectedSegments = writer.CommittedSegments
                        .Where(segment => selectedIds.Contains(segment.SegmentId))
                        .ToList();
                    sources = selectedSegments
                        .Select(static segment => segment.DeepCopy())
                        .ToArray();
                    outputOrdinal = writer.ReserveSegmentOrdinalRange(Math.Max(8, sources.Length));
                    commitGeneration = writer.CommitGeneration;
                    // A searcher that closes may delete the deletion and statistics files that it was the last to
                    // use, at any moment. The merge does not read them, so it must not count on them.
                    var generations = sources.ToDictionary(
                        static source => source.SegmentId, static source => source.DelGeneration, StringComparer.Ordinal);
                    sourceFiles = writer.Directory.AcquireSnapshot(
                        name => SegmentFileSet.IsSnapshotFile(name, generations, writer.Config.CodecCatalog), out _);
                    foreach (var source in sources)
                        writer.ReservedMergeSegments.Add(source.SegmentId);
                    Interlocked.Add(ref writer.ReservedMergeBytes, SumBytes(sources));
                }

                Interlocked.Increment(ref writer.RunningMergeCount);
                try
                {
                    long pendingBytes = sources.Sum(static segment => segment.TotalBytes);
                    writer.Config.Metrics.RecordMergeBacklog(pendingBytes, TimeSpan.Zero);
                    // RunMerge must release the snapshot even when cancellation precedes execution.
                    if (!OperatingSystem.IsBrowser())
                    {
                        // A merge runs for seconds to minutes, so it gets its own thread (bounded by
                        // MaxConcurrentMerges) rather than waiting for a thread-pool thread behind the
                        // application's work; the cascade continuation runs on the same thread.
                        var task = Task.Factory.StartNew(
                                () => RunMerge(writer, sources, sourceFiles, outputOrdinal, commitGeneration),
                                CancellationToken.None,
                                TaskCreationOptions.LongRunning,
                                TaskScheduler.Default)
                            .ContinueWith(
                                static (merge, state) => CascadeAfterAdoption((IndexWriter)state!, merge),
                                writer,
                                CancellationToken.None,
                                TaskContinuationOptions.ExecuteSynchronously,
                                TaskScheduler.Default);
                        writer.MergeTasks.Add(task);
                        continue;
                    }
                }
                catch
                {
                    Interlocked.Decrement(ref writer.RunningMergeCount);
                    sourceFiles.Dispose();
                    foreach (var source in sources)
                        writer.ReservedMergeSegments.Remove(source.SegmentId);
                    Interlocked.Add(ref writer.ReservedMergeBytes, -SumBytes(sources));
                    throw;
                }

                // RunMerge owns reservation cleanup once execution starts. Only an
                // adopted output can make progress towards the next inline merge.
                if (!RunMerge(writer, sources, sourceFiles, outputOrdinal, commitGeneration))
                    break;
            }

            writer.MergeTask = writer.MergeTasks.Count == 0
                ? null
                : Task.WhenAll(writer.MergeTasks.ToArray());
        }
    }

    /// <summary>
    /// Adopting a merge changes the segment set, so the policy may select another merge (for example
    /// of merged outputs) without waiting for the next commit.
    /// </summary>
    private static void CascadeAfterAdoption(IndexWriter writer, Task<bool> merge)
    {
        if (merge.Status != TaskStatus.RanToCompletion || !merge.Result || writer.MergeCts.IsCancellationRequested)
            return;

        try
        {
            lock (writer.WriteLock)
            {
                // Flushes that finished while this merge had the lock.
                if (!writer.HasIndexingFailed)
                    writer.FlushCoordinator.PublishSuccessfulPrefix();
                ScheduleBackgroundMerge(writer);
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            // The writer closed between adoption and scheduling.
        }
        catch (Exception ex)
        {
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "background-merge-cascade");
        }
    }

    /// <summary>Runs one background merge; returns <see langword="true"/> when its output was adopted.</summary>
    private static bool RunMerge(
        IndexWriter writer,
        SegmentInfo[] sources,
        FileSnapshotLease sourceFiles,
        int outputOrdinal,
        int commitGeneration)
    {
        SegmentMerger? merger = null;
        SegmentInfo? merged = null;
        bool adopted = false;
        try
        {
            if (writer.MergeCts.IsCancellationRequested)
                return false;

            writer.NotifySyncPoint(WriterSyncPoint.MergeStarting);
            int nextOrdinal = outputOrdinal;
            merger = new SegmentMerger(writer.Directory, writer.Config.MergePolicy,
                writer.Config.EffectiveSoftDeleteRetentionSeconds,
                writer.Config.HnswBuildConfig, useCompoundFile: writer.Config.UseCompoundFile,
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
            merged = merger.MergeAll(sources.ToList(), ref nextOrdinal, commitGeneration);
            adopted = TryAdopt(writer, sources, merged, merger.LastDocumentMaps);
            return adopted;
        }
        catch (OperationCanceledException) when (writer.MergeCts.IsCancellationRequested)
        {
            // Disposal stopped the merge at a checkpoint; the merger has already deleted its partial output.
            return false;
        }
        catch (Exception ex) when (CouldNotWriteOutput(ex))
        {
            // A merge only reads committed segments and writes new files, so this costs the merge and
            // nothing else. The sources stay in place and the next commit schedules a merge again.
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "background-merge-retryable");
            return false;
        }
        catch (Exception ex)
        {
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "background-merge");
            writer.MarkIndexingFailed(ex);
            return false;
        }
        finally
        {
            if (!adopted && merged is not null)
                DiscardRejectedOutput(merger!, merged);
            sourceFiles.Dispose();
            lock (writer.MergeLock)
            {
                foreach (var source in sources)
                    writer.ReservedMergeSegments.Remove(source.SegmentId);
                Interlocked.Add(ref writer.ReservedMergeBytes, -SumBytes(sources));
                Interlocked.Decrement(ref writer.RunningMergeCount);
            }

            if (adopted)
                ReclaimSources(writer);
        }
    }

    /// <summary>
    /// Deletes merged segments that no commit on disk and no held snapshot uses. Without this, a load without commits keeps
    /// every segment that it wrote. What a commit still uses, or <see cref="IndexWriter.GetNrtSegments"/> returned, goes after
    /// the next one.
    /// </summary>
    private static void ReclaimSources(IndexWriter writer)
    {
        try
        {
            lock (writer.WriteLock)
            {
                if (writer.PreparedGeneration < 0)
                    CommitManager.CleanupObsoleteMergeSegments(writer, duringLoad: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The merge itself is done. The next commit removes what is left.
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(exception, "background-merge-source-cleanup");
        }
    }

    /// <summary>
    /// Whether a merge failed on ordinary file access, such as a full disk or a denied write. A missing
    /// source file or damaged contents have their own exception types: they mean the index itself is
    /// damaged, so they still stop the writer.
    /// </summary>
    internal static bool CouldNotWriteOutput(Exception exception)
        => exception is UnauthorizedAccessException || exception.GetType() == typeof(IOException);

    private static long SumBytes(SegmentInfo[] segments)
    {
        long bytes = 0;
        foreach (var segment in segments)
            bytes += segment.TotalBytes;
        return bytes;
    }

    /// <summary>
    /// Publishes completed output into the writer's segment set unless it must be rejected. A merge has no
    /// output when no source document was live or retained; the sources are then removed without a replacement.
    /// </summary>
    private static bool TryAdopt(
        IndexWriter writer, SegmentInfo[] sources, SegmentInfo? merged, IReadOnlyDictionary<string, int[]>? documentMaps)
    {
        lock (writer.WriteLock)
        {
            if (writer.MergeCts.IsCancellationRequested)
                return false;

            // A merge can start between a preparing commit's wait for merges and its locks. A rollback restores the
            // published segments and keeps the ones added since, so it would keep both this output and its sources.
            if (writer.PreparedGeneration >= 0)
                return false;

            var currentSegments = writer.CommittedSegments.ToDictionary(
                static segment => segment.SegmentId, StringComparer.Ordinal);

            foreach (var source in sources)
            {
                if (!currentSegments.ContainsKey(source.SegmentId))
                    return false;
            }

            if (merged is null && !sources.All(source => HasNothingToKeep(source, currentSegments[source.SegmentId])))
                return false;

            // Deletes may have been applied to the sources while this merge was reading them. Without
            // them the output would bring deleted documents back. This can fail, so it comes before
            // any change to the writer's segment set.
            if (merged is not null && !DeletionApplier.CarryDeletions(
                    writer.Directory.DirectoryPath, sources, currentSegments, merged, documentMaps, writer.CommitGeneration))
                return false;

            var sourceIds = new HashSet<string>(
                sources.Select(static source => source.SegmentId), StringComparer.Ordinal);
            writer.CommittedSegments.RemoveAll(segment => sourceIds.Contains(segment.SegmentId));
            if (merged is not null)
                writer.CommittedSegments.Add(merged);
            // Queued deletes have not been applied to the sources, so the output keeps each
            // document's admission number and the next full application filters by it (ADR061).
            writer.CarryAdmissionSequences(sources, merged, documentMaps);
            if (merged is not null)
                writer.UnpublishedMergeOutputs.Add(merged.SegmentId);
            foreach (string sourceId in sourceIds)
                writer.ObsoleteMergeSegments.Add(sourceId);
            writer.ContentChangedSinceCommit = true;
            return true;
        }
    }

    // The merge found nothing to keep in the captured state. That still holds if the state is unchanged, or
    // if every document is hard-deleted now.
    private static bool HasNothingToKeep(SegmentInfo captured, SegmentInfo current)
        => (current.DelGeneration == captured.DelGeneration
                && current.LiveDocCount == captured.LiveDocCount
                && current.EarliestSoftDeleteTimestamp == captured.EarliestSoftDeleteTimestamp)
            || current.HasNothingToKeep;

    /// <summary>
    /// Deletes a completed destination that was never adopted. No commit or reader references it, so
    /// waiting for writer reopen recovery would only retain the files for the writer's lifetime. Cleanup
    /// is best effort: a failure leaves an orphan that recovery inventories, not a corrupt index.
    /// </summary>
    private static void DiscardRejectedOutput(SegmentMerger merger, SegmentInfo merged)
    {
        try
        {
            merger.CleanupSegmentFiles(merged);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "background-merge-rejected-output-cleanup");
        }
    }
}
