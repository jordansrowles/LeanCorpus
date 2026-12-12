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

            bool changed = false;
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
                            soft, softDeleteTimestamp, ref changed);
                    }

                    if (segmentMatches is not null)
                    {
                        foreach (var match in segmentMatches)
                        {
                            if (match.IsSoftDelete == soft
                                && filter.Admits(match.Sequence)
                                && filter.Applies(match.Sequence, match.DocId))
                            {
                                MarkDeleted(liveDocs, match.DocId, soft, softDeleteTimestamp, ref changed);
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

            if (changed)
            {
                changedSegments++;
                // A reader or merge can still select an earlier uncommitted delete.
                // Never overwrite its generation when another update precedes commit.
                int pendingGen = Math.Max(checked(commitGeneration + 1), checked((seg.DelGeneration ?? -1) + 1));
                var newDelPath = basePath + $"_gen_{pendingGen}.del";
                while (FileOpenRetry.FileExists(newDelPath))
                    newDelPath = basePath + $"_gen_{checked(++pendingGen)}.del";
                LiveDocs.Serialise(newDelPath, liveDocs, durable: false);
                seg.DelGeneration = pendingGen;
                seg.LiveDocCount = liveDocs.LiveCount;
                seg.EarliestSoftDeleteTimestamp = liveDocs.EarliestSoftDeleteTimestamp;
                UpdateSegmentStatistics(basePath, seg, segmentReader, liveDocs);
            }
        }

        stopwatch.Stop();
        metrics.RecordDeleteApplication(stopwatch.Elapsed, pendingDeletes.Count + queryDeletes.Count, changedSegments);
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
        bool softDelete, long softDeleteTimestamp, ref bool changed)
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
                    MarkDeleted(liveDocs, docId, softDelete, softDeleteTimestamp, ref changed);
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
        });
        var readers = searcher.GetSegmentReaders();
        foreach (var qd in queryDeletes)
        {
            int count = searcher.Count(qd.Query);
            if (count == 0)
                continue;

            foreach (var hit in searcher.Search(qd.Query, count).ScoreDocs)
            {
                int segmentIndex = FindSegment(readers, hit.DocId);
                matches ??= [];
                if (!matches.TryGetValue(segmentIndex, out var list))
                    matches[segmentIndex] = list = [];
                list.Add(new QueryMatch(hit.DocId - readers[segmentIndex].DocBase, qd.Sequence, qd.IsSoftDelete));
            }
        }
        return matches;
    }

    private static int FindSegment(IReadOnlyList<SegmentReader> readers, int globalDocId)
    {
        int low = 0, high = readers.Count - 1;
        while (low < high)
        {
            int mid = (low + high + 1) >>> 1;
            if (readers[mid].DocBase <= globalDocId)
                low = mid;
            else
                high = mid - 1;
        }
        return low;
    }

    private static void MarkDeleted(LiveDocs liveDocs, int docId, bool softDelete, long softDeleteTimestamp, ref bool changed)
    {
        if (softDelete)
        {
            if (!liveDocs.IsLive(docId))
                return;
            liveDocs.SoftDelete(docId, softDeleteTimestamp);
        }
        else
        {
            // A hard delete also promotes a soft-deleted document, so retention cannot keep it.
            if (!liveDocs.IsLive(docId) && !liveDocs.IsSoftDeleted(docId))
                return;
            liveDocs.Delete(docId);
        }
        changed = true;
    }

    private static void UpdateSegmentStatistics(
        string basePath,
        SegmentInfo segment,
        SegmentReader reader,
        LiveDocs liveDocs)
    {
        var statsPath = SegmentStats.GetStatsPath(
            Path.GetDirectoryName(basePath)!, segment.SegmentId, segment.DelGeneration);
        SegmentStats.FromSegmentReader(reader, liveDocs.IsLive).WriteTo(statsPath);
    }
}
