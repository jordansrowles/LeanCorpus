using System.Numerics;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>
/// What a <see cref="MultiReader"/> worked out over all of its components for the queries that rank or select over a
/// whole index, in the document IDs of one component. The queries are compared by value, as vector selections are.
/// </summary>
internal sealed class SharedRankings
{
    /// <summary>The extracted terms, and the source document or -1 when another component has it.</summary>
    internal Dictionary<MoreLikeThisQuery, ((string Field, string Term, float Score)[] Terms, int Source)> Similar { get; } = [];

    /// <summary>The documents of this component that have a score, best first.</summary>
    internal Dictionary<RrfQuery, ScoreDoc[]> Fused { get; } = [];
}

/// <summary>Remembers which documents matched. Segments may be collected at the same time.</summary>
internal sealed class MatchedDocuments(int documentCount) : ISideCollector
{
    private readonly long[] _words = new long[(documentCount + 63) / 64];

    public void Collect(int globalDocId, float score, SegmentReader reader, int localDocId)
        => Interlocked.Or(ref _words[globalDocId >> 6], 1L << (globalDocId & 63));

    internal bool Contains(int globalDocId) => (_words[globalDocId >> 6] & (1L << (globalDocId & 63))) != 0;

    internal int Count
    {
        get
        {
            int count = 0;
            foreach (long word in _words)
                count += BitOperations.PopCount((ulong)word);
            return count;
        }
    }

    /// <summary>Gets the matched documents in ascending order.</summary>
    internal IEnumerable<int> Documents
    {
        get
        {
            for (int i = 0; i < _words.Length; i++)
            {
                for (ulong word = (ulong)_words[i]; word != 0; word &= word - 1)
                    yield return (i << 6) + BitOperations.TrailingZeroCount(word);
            }
        }
    }
}

public sealed partial class IndexSearcher
{
    private readonly AsyncLocal<SharedRankings?> _sharedRankings = new();

    /// <summary>Makes later searches in the current asynchronous flow use the supplied rankings, until disposal.</summary>
    internal IDisposable UseSharedRankings(SharedRankings rankings)
    {
        var previous = _sharedRankings.Value;
        _sharedRankings.Value = rankings;
        return new SharedRankingScope(this, previous);
    }

    private sealed class SharedRankingScope(IndexSearcher searcher, SharedRankings? previous) : IDisposable
    {
        public void Dispose() => searcher._sharedRankings.Value = previous;
    }

    /// <summary>Gets this index's best documents for one part of a combined ranking.</summary>
    internal TopDocs SearchFusionPart(Query part, int windowSize)
        => _readers.Count == 0 ? TopDocs.Empty : SearchCore(part, NormaliseTopN(windowSize));

    /// <summary>Gets every document that a search for the query would find, in ascending order, by running it once.</summary>
    internal IEnumerable<int> SelectDocuments(Query query)
    {
        var matched = new MatchedDocuments(_totalDocCount);
        CollectMatches(query, matched);
        return matched.Documents;
    }

    /// <summary>Gives every matching document with its score to a collector, in one pass.</summary>
    internal void CollectMatches(Query query, ISideCollector collector)
    {
        ValidateQueryComposition(RewriteQuery(query));
        if (_readers.Count > 0)
            SearchCore(query, 1, collector);
    }

    /// <summary>
    /// Ranks every document that a part of the query matches. The rank in a part counts when it is within the window,
    /// so the ranking does not depend on how much of it is asked for. Documents outside every window come last, with no score.
    /// </summary>
    private TopDocs ExecuteRrfQuery(RrfQuery rrf, int topN, ISideCollector? sideCollector = null,
        SearchStop? stop = null, bool expansionLimitsValidated = false)
    {
        if (rrf.Queries.Count == 0) return TopDocs.Empty;

        // Reject an over-limit expansion in any child before the first child search runs.
        if (!expansionLimitsValidated)
            ValidateExpansionLimits(rrf, stop is null ? null : stop.Cancellation.ThrowIfCancellationRequested);

        ScoreDoc[]? ranked = null;
        bool isShared = _sharedRankings.Value?.Fused.TryGetValue(rrf, out ranked) == true;
        var matched = new MatchedDocuments(_totalDocCount);
        var parts = new TopDocs[rrf.Queries.Count];
        bool isPartial = false;
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = stop?.Check() == true
                ? TopDocs.Empty.AsPartial()
                : SearchCore(rrf.Queries[i], isShared ? 1 : NormaliseTopN(rrf.WindowSize), matched, stop);
            isPartial |= parts[i].IsPartial;
        }

        ranked ??= rrf.Fuse(parts);
        int total = matched.Count;
        var page = new ScoreDoc[Math.Min(topN, total)];
        int next = 0;
        while (next < page.Length && next < ranked.Length && ranked[next].Score > 0)
        {
            page[next] = ranked[next];
            next++;
        }

        int filled = next;
        if (filled < page.Length || sideCollector is not null)
        {
            var scores = new Dictionary<int, float>(ranked.Length);
            foreach (var hit in ranked)
                scores.Add(hit.DocId, hit.Score);
            foreach (int docId in matched.Documents)
            {
                bool hasScore = scores.TryGetValue(docId, out float score);
                if (!hasScore && filled < page.Length)
                {
                    // A boost of zero gives ranked documents the same score, so document order decides between them.
                    while (filled < page.Length && next < ranked.Length && ranked[next].Score >= 0 && ranked[next].DocId < docId)
                        page[filled++] = ranked[next++];
                    if (filled < page.Length)
                        page[filled++] = new ScoreDoc(docId, 0);
                }

                if (sideCollector is null)
                    continue;
                int readerIndex = ResolveReaderIndex(docId);
                sideCollector.Collect(docId, score, _readers[readerIndex], docId - _docBases[readerIndex]);
            }

            // A negative boost puts them behind the documents without a score.
            while (filled < page.Length)
                page[filled++] = ranked[next++];
        }

        return new TopDocs(total, page, isPartial);
    }
}
