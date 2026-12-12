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

        foreach (var seg in segments)
        {
            var filter = filters.Get(seg.SegmentId) ?? default;
            if (!AnyAdmitted(filter, pendingDeletes, queryDeletes))
                continue;

            var basePath = Path.Combine(dirPath, seg.SegmentId);
            using var segmentReader = new SegmentReader(directory, seg, codecCatalog);
            bool hasPostings = segmentReader.FileExists(".dic") && segmentReader.FileExists(".pos");
            if (!hasPostings && queryDeletes.Count == 0)
                continue;

            var liveDocs = DeletionStateValidator.RequireValid(basePath, seg)
                ?? new LiveDocs(seg.DocCount);

            bool changed = false;
            if (hasPostings && pendingDeletes.Count > 0)
            {
                using var dicReader = TermDictionaryReader.Open(segmentReader.OpenInput(".dic"));
                using var posInput = segmentReader.OpenInput(".pos");
                PostingsEnum.ValidateFileHeader(posInput);

                // Hard deletes first: a document that is hard deleted is never soft deleted.
                ApplyTermDeletes(dicReader, posInput, liveDocs, pendingDeletes, filter,
                    softDelete: false, 0, ref changed);
                ApplyTermDeletes(dicReader, posInput, liveDocs, pendingDeletes, filter,
                    softDelete: true, softDeleteTimestamp, ref changed);
            }

            if (queryDeletes.Count > 0)
            {
                ApplyQueryDeletes(directory, seg, liveDocs, queryDeletes, filter,
                    softDeleteTimestamp, codecCatalog, compatibilityMode, ref changed);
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
        List<QueryDelete> queryDeletes)
    {
        if (filter.ResolvedThrough == 0)
            return true;
        foreach (var dt in pendingDeletes)
        {
            if (filter.Admits(dt.HardSequence) || filter.Admits(dt.SoftSequence))
                return true;
        }
        foreach (var qd in queryDeletes)
        {
            if (filter.Admits(qd.Sequence))
                return true;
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

    private static void ApplyQueryDeletes(
        MMapDirectory directory, SegmentInfo segment, LiveDocs liveDocs,
        List<QueryDelete> queryDeletes, SegmentDeleteFilters.Filter filter,
        long softDeleteTimestamp, CodecCatalog codecCatalog,
        IndexOpenCompatibilityMode compatibilityMode, ref bool changed)
    {
        if (segment.LiveDocCount == 0)
            return;

        IndexSearcher? searcher = null;
        try
        {
            // Hard deletes first, then soft, matching term delete precedence.
            foreach (bool soft in (ReadOnlySpan<bool>)[false, true])
            {
                foreach (var qd in queryDeletes)
                {
                    if (qd.IsSoftDelete != soft || !filter.Admits(qd.Sequence))
                        continue;

                    // One searcher over this segment alone makes its document IDs segment-local.
                    searcher ??= new IndexSearcher(directory, [segment], new IndexSearcherConfig
                    {
                        CodecCatalog = codecCatalog,
                        CompatibilityMode = compatibilityMode,
                    });
                    int matches = searcher.Count(qd.Query);
                    if (matches == 0)
                        continue;

                    foreach (var hit in searcher.Search(qd.Query, matches).ScoreDocs)
                    {
                        if (filter.Applies(qd.Sequence, hit.DocId))
                            MarkDeleted(liveDocs, hit.DocId, soft, softDeleteTimestamp, ref changed);
                    }
                }
            }
        }
        finally
        {
            searcher?.Dispose();
        }
    }

    private static void MarkDeleted(LiveDocs liveDocs, int docId, bool softDelete, long softDeleteTimestamp, ref bool changed)
    {
        if (!liveDocs.IsLive(docId))
            return;
        if (softDelete)
            liveDocs.SoftDelete(docId, softDeleteTimestamp);
        else
            liveDocs.Delete(docId);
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
