using System.Runtime.ExceptionServices;
using Rowles.LeanCorpus.Diagnostics;

namespace Rowles.LeanCorpus.Index.Indexer;

internal static partial class CommitManager
{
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

        return AdoptBalancedMergeOutputs(writer, groups, minimumSources, outputs, consumed);
    }

    private static int AdoptBalancedMergeOutputs(
        IndexWriter writer, List<List<SegmentInfo>> groups, int minimumSources,
        SegmentInfo?[] outputs, List<SegmentInfo> consumed)
    {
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
        long maxGroupWeight = FindSmallestGroupWeightLimit(segments, maxGroups);

        var groups = new List<List<SegmentInfo>>(maxGroups);
        var current = new List<SegmentInfo>();
        long currentSum = 0;
        for (int i = 0; i < segments.Count; i++)
        {
            long weight = SegmentWeight(segments[i]);
            int remaining = segments.Count - i;
            int groupsAfterCurrent = maxGroups - groups.Count - 1;
            // Close the group when the bound is reached, or when every remaining segment can stay
            // on its own: merging more than the limit requires only rewrites data.
            if (current.Count > 0 && (currentSum + weight > maxGroupWeight || remaining <= groupsAfterCurrent))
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

    private static long FindSmallestGroupWeightLimit(IReadOnlyList<SegmentInfo> segments, int maxGroups)
    {
        long low = 0, high = 0;
        foreach (var segment in segments)
        {
            low = Math.Max(low, SegmentWeight(segment));
            high += SegmentWeight(segment);
        }
        while (low < high)
        {
            long bound = low + (high - low) / 2;
            int needed = 1;
            long sum = 0;
            foreach (var segment in segments)
            {
                if (sum + SegmentWeight(segment) > bound)
                {
                    needed++;
                    sum = 0;
                }
                sum += SegmentWeight(segment);
            }
            if (needed <= maxGroups)
                high = bound;
            else
                low = bound + 1;
        }
        return low;
    }

    private static long SegmentWeight(SegmentInfo segment) => Math.Max(1, segment.DocCount);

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
