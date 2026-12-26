using System.Diagnostics;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// Applies pending deletions to segment live-docs bitmaps and the writer's in-memory commit state.
/// All methods are static and operate on parameters only, with no coupling back to <see cref="IndexWriter"/>.
/// </summary>
internal static class DeletionApplier
{
    /// <summary>
    /// Applies every queued delete to <paramref name="segments"/>, honouring each segment's
    /// admission filter (ADR061). The queue is not cleared: the caller decides whether this was a
    /// complete application.
    /// </summary>
    public static void ApplyPendingDeletions(
        PendingDeleteQueue deleteQueue,
        IReadOnlyList<SegmentInfo> segments,
        SegmentDeleteFilters filters,
        MMapDirectory directory,
        int commitGeneration,
        Diagnostics.IMetricsCollector metrics,
        CodecCatalog codecCatalog,
        IndexOpenCompatibilityMode compatibilityMode)
    {
        var pendingDeletes = deleteQueue.GetOrderedList();
        var queryDeletes = deleteQueue.GetQueryDeletes();
        if (pendingDeletes.Count == 0 && queryDeletes.Count == 0)
            return;

        var stopwatch = Stopwatch.StartNew();
        int changedSegments = 0;
        using var activity = Diagnostics.LeanCorpusActivitySource.Source
            .StartActivity(Diagnostics.LeanCorpusActivitySource.DeleteApply);

        long softDeleteTimestamp = pendingDeletes.Any(static dt => dt.SoftSequence > 0)
            || queryDeletes.Any(static qd => qd.IsSoftDelete)
            ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            : 0;

        var dirPath = directory.DirectoryPath;

        // Query matches are selected once over the whole index, before anything changes, exactly
        // as one search over the same segments would select them (ADR061).
        var queryMatches = SelectQueryMatches(directory, segments, queryDeletes, codecCatalog, compatibilityMode);

        for (int segmentIndex = 0; segmentIndex < segments.Count; segmentIndex++)
        {
            var seg = segments[segmentIndex];
            var filter = filters.Get(seg.SegmentId) ?? default;
            List<QueryMatch>? segmentMatches = null;
            queryMatches?.TryGetValue(segmentIndex, out segmentMatches);
            if (!AnyAdmitted(filter, pendingDeletes, segmentMatches))
                continue;

            var basePath = Path.Combine(dirPath, seg.SegmentId);
            using var segmentReader = new SegmentReader(directory, seg, codecCatalog);
            bool hasPostings = pendingDeletes.Count > 0
                && segmentReader.FileExists(".dic") && segmentReader.FileExists(".pos");
            if (!hasPostings && segmentMatches is null)
                continue;

            var liveDocs = DeletionStateValidator.RequireValid(basePath, seg)
                ?? new LiveDocs(seg.DocCount);

            int liveBefore = liveDocs.LiveCount;
            var changes = new Changes();
            TermDictionaryReader? dicReader = null;
            IndexInput? posInput = null;
            try
            {
                if (hasPostings)
                {
                    dicReader = TermDictionaryReader.Open(segmentReader.OpenInput(".dic"));
                    posInput = segmentReader.OpenInput(".pos");
                    PostingsEnum.ValidateFileHeader(posInput);
                }

                // Every hard delete, by term or by query, runs before any soft delete, so a
                // document both commands match ends hard deleted whatever order they were issued in.
                foreach (bool soft in (ReadOnlySpan<bool>)[false, true])
                {
                    if (dicReader is not null)
                    {
                        ApplyTermDeletes(dicReader, posInput!, liveDocs, pendingDeletes, filter,
                            soft, softDeleteTimestamp, changes);
                    }

                    if (segmentMatches is not null)
                    {
                        foreach (var match in segmentMatches)
                        {
                            if (match.IsSoftDelete == soft
                                && filter.Admits(match.Sequence)
                                && filter.Applies(match.Sequence, match.DocId))
                            {
                                MarkDeleted(liveDocs, match.DocId, soft, softDeleteTimestamp, changes);
                            }
                        }
                    }
                }
            }
            finally
            {
                posInput?.Dispose();
                dicReader?.Dispose();
            }

            if (changes.Any)
            {
                changedSegments++;
                var statistics = ReadStatistics(dirPath, seg, liveBefore)?.WithoutDocuments(segmentReader, changes.NoLongerLive)
                    ?? SegmentStats.FromSegmentReader(segmentReader, liveDocs.IsLive);
                WriteNextGeneration(basePath, seg, liveDocs, commitGeneration);
                statistics.WriteTo(SegmentStats.GetStatsPath(dirPath, seg.SegmentId, seg.DelGeneration));
            }
        }

        stopwatch.Stop();
        metrics.RecordDeleteApplication(stopwatch.Elapsed, pendingDeletes.Count + queryDeletes.Count, changedSegments);
    }

    /// <summary>
    /// Deletes the documents of a new segment whose analysis failed. <paramref name="inversePerm"/> maps their buffer
    /// document IDs to those of the segment when an index sort moved them.
    /// </summary>
    internal static void DeleteFailedDocuments(
        string basePath, SegmentInfo segment, List<int> failedDocs, int[]? inversePerm, int commitGeneration)
    {
        var liveDocs = new LiveDocs(segment.DocCount);
        foreach (int docId in failedDocs)
            liveDocs.Delete(inversePerm is null ? docId : inversePerm[docId]);
        WriteNextGeneration(basePath, segment, liveDocs, commitGeneration);
    }

    /// <summary>
    /// Carries deletes applied to a merge's sources while it ran into its completed output, through
    /// the merge's document map (ADR036). <paramref name="current"/> holds the writer's state of each
    /// source; a source whose state still matches the one the merge read is skipped.
    /// </summary>
    /// <returns>
    /// <see langword="false"/>, with nothing written, when a source lost a delete the merge acted on, as
    /// a rollback does. The merge may already have dropped that document, so its output must be rejected.
    /// </returns>
    internal static bool CarryDeletions(
        string directoryPath,
        IReadOnlyList<SegmentInfo> sources,
        IReadOnlyDictionary<string, SegmentInfo> current,
        SegmentInfo merged,
        IReadOnlyDictionary<string, int[]>? documentMaps,
        int commitGeneration)
    {
        string mergedBasePath = Path.Combine(directoryPath, merged.SegmentId);
        LiveDocs? mergedLiveDocs = null;
        bool changed = false;
        foreach (var source in sources)
        {
            var latest = current[source.SegmentId];
            if (latest.DelGeneration == source.DelGeneration
                && latest.LiveDocCount == source.LiveDocCount
                && latest.EarliestSoftDeleteTimestamp == source.EarliestSoftDeleteTimestamp)
                continue;

            string sourceBasePath = Path.Combine(directoryPath, source.SegmentId);
            var liveDocs = DeletionStateValidator.RequireValid(sourceBasePath, latest);
            var mergedFrom = DeletionStateValidator.RequireValid(sourceBasePath, source);
            if (!KeepsEveryDelete(mergedFrom, liveDocs))
                return false;
            if (liveDocs is null)
                continue;
            if (documentMaps is null || !documentMaps.TryGetValue(source.SegmentId, out var map))
                throw new InvalidOperationException($"Merge output '{merged.SegmentId}' has no document map for source '{source.SegmentId}'.");

            mergedLiveDocs ??= DeletionStateValidator.RequireValid(mergedBasePath, merged) ?? new LiveDocs(merged.DocCount);
            foreach (int sourceDocId in liveDocs.DeletedBitmap)
            {
                int mergedDocId = map[sourceDocId];
                if (mergedDocId < 0)
                    continue;
                if (liveDocs.SoftDeleteTimestamps is { } timestamps && timestamps.TryGetValue(sourceDocId, out long timestamp))
                    mergedLiveDocs.SoftDelete(mergedDocId, timestamp);
                else
                    mergedLiveDocs.Delete(mergedDocId);
                changed = true;
            }
        }

        // The next commit rebuilds the statistics, because the live count no longer matches them.
        if (changed)
            WriteNextGeneration(mergedBasePath, merged, mergedLiveDocs!, commitGeneration);
        return true;
    }

    /// <summary>Whether every document deleted in <paramref name="earlier"/> is at least as deleted in <paramref name="latest"/>.</summary>
    private static bool KeepsEveryDelete(LiveDocs? earlier, LiveDocs? latest)
    {
        if (earlier is null)
            return true;
        foreach (int docId in earlier.DeletedBitmap)
        {
            if (latest is null || latest.IsLive(docId))
                return false;
            if (latest.IsSoftDeleted(docId) && !earlier.IsSoftDeleted(docId))
                return false;
        }
        return true;
    }

    private static void WriteNextGeneration(string basePath, SegmentInfo segment, LiveDocs liveDocs, int commitGeneration)
    {
        // A reader or merge can still select an earlier uncommitted delete.
        // Never overwrite its generation when another update precedes commit.
        int generation = Math.Max(checked(commitGeneration + 1), checked((segment.DelGeneration ?? -1) + 1));
        string path = basePath + $"_gen_{generation}.del";
        while (FileOpenRetry.FileExists(path))
            path = basePath + $"_gen_{checked(++generation)}.del";
        LiveDocs.Serialise(path, liveDocs, durable: false);
        segment.DelGeneration = generation;
        segment.LiveDocCount = liveDocs.LiveCount;
        segment.EarliestSoftDeleteTimestamp = liveDocs.EarliestSoftDeleteTimestamp;
    }

    private static bool AnyAdmitted(
        SegmentDeleteFilters.Filter filter,
        List<DeleteTerm> pendingDeletes,
        List<QueryMatch>? queryMatches)
    {
        if (filter.ResolvedThrough == 0)
            return pendingDeletes.Count > 0 || queryMatches is not null;
        foreach (var dt in pendingDeletes)
        {
            if (filter.Admits(dt.HardSequence) || filter.Admits(dt.SoftSequence))
                return true;
        }
        if (queryMatches is not null)
        {
            foreach (var match in queryMatches)
            {
                if (filter.Admits(match.Sequence))
                    return true;
            }
        }
        return false;
    }

    private static void ApplyTermDeletes(
        TermDictionaryReader dicReader, IndexInput posInput, LiveDocs liveDocs,
        List<DeleteTerm> deleteTerms, SegmentDeleteFilters.Filter filter,
        bool softDelete, long softDeleteTimestamp, Changes changes)
    {
        foreach (var dt in deleteTerms)
        {
            long sequence = softDelete ? dt.SoftSequence : dt.HardSequence;
            if (sequence == 0 || !filter.Admits(sequence))
                continue;

            var qualifiedBytes = dt.BuildQualifiedTermBytes();
            if (!dicReader.TryGetPostingsOffset(qualifiedBytes, out long offset))
                continue;

            using var pe = PostingsEnum.Create(posInput, offset);
            while (pe.MoveNext())
            {
                int docId = pe.DocId;
                if (filter.Applies(sequence, docId))
                    MarkDeleted(liveDocs, docId, softDelete, softDeleteTimestamp, changes);
            }
        }
    }

    /// <summary>A document a queued query delete matched, by segment document ID.</summary>
    private readonly record struct QueryMatch(int DocId, long Sequence, bool IsSoftDelete);

    /// <summary>
    /// Runs every queued query over one searcher spanning all <paramref name="segments"/> and
    /// groups the matches by segment index. Queries whose matching depends on the whole index,
    /// such as a fuzzy query with bounded expansions, therefore select what search selects.
    /// </summary>
    private static Dictionary<int, List<QueryMatch>>? SelectQueryMatches(
        MMapDirectory directory, IReadOnlyList<SegmentInfo> segments, List<QueryDelete> queryDeletes,
        CodecCatalog codecCatalog, IndexOpenCompatibilityMode compatibilityMode)
    {
        if (queryDeletes.Count == 0 || segments.Count == 0)
            return null;

        Dictionary<int, List<QueryMatch>>? matches = null;
        using var searcher = new IndexSearcher(directory, segments, new IndexSearcherConfig
        {
            CodecCatalog = codecCatalog,
            CompatibilityMode = compatibilityMode,
            // Every query goes through every segment, so a smaller cache would open each of them again for each query.
            MaxCachedSegmentReaders = segments.Count,
        });
        var readers = searcher.GetSegmentReaders();
        foreach (var qd in queryDeletes)
        {
            int segmentIndex = 0;
            foreach (int docId in searcher.SelectDocuments(qd.Query))
            {
                while (segmentIndex + 1 < readers.Count && readers[segmentIndex + 1].DocBase <= docId)
                    segmentIndex++;
                matches ??= [];
                if (!matches.TryGetValue(segmentIndex, out var list))
                    matches[segmentIndex] = list = [];
                list.Add(new QueryMatch(docId - readers[segmentIndex].DocBase, qd.Sequence, qd.IsSoftDelete));
            }
        }
        return matches;
    }

    private static void MarkDeleted(LiveDocs liveDocs, int docId, bool softDelete, long softDeleteTimestamp, Changes changes)
    {
        bool live = liveDocs.IsLive(docId);
        // A hard delete also promotes a soft-deleted document, so retention cannot keep it.
        if (!live && (softDelete || !liveDocs.IsSoftDeleted(docId)))
            return;
        if (softDelete)
            liveDocs.SoftDelete(docId, softDeleteTimestamp);
        else
            liveDocs.Delete(docId);
        changes.Any = true;
        if (live)
            changes.NoLongerLive.Add(docId);
    }

    /// <summary>What applying deletes changed in one segment.</summary>
    private sealed class Changes
    {
        internal bool Any { get; set; }

        /// <summary>Gets the documents that were live before, each once.</summary>
        internal List<int> NoLongerLive { get; } = [];
    }

    /// <summary>Reads a segment's statistics, unless they are missing or describe other deletions.</summary>
    private static SegmentStats? ReadStatistics(string directoryPath, SegmentInfo segment, int liveDocCount)
    {
        var statistics = SegmentStats.TryLoadFrom(
            SegmentStats.GetStatsPathForRead(directoryPath, segment.SegmentId, segment.DelGeneration));
        return statistics?.TotalDocCount == segment.DocCount && statistics.LiveDocCount == liveDocCount ? statistics : null;
    }
}
