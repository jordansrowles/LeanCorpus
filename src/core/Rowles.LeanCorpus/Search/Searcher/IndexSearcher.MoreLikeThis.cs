using System.Collections.Concurrent;
namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    /// <summary>
    /// Convenience API: finds documents similar to the given document.
    /// Extracts significant terms from term vectors and re-queries the index.
    /// </summary>
    public TopDocs MoreLikeThis(int docId, string[] fields, int topN,
        MoreLikeThisParameters? parameters = null)
    {
        return Search(new MoreLikeThisQuery(docId, fields, parameters), topN);
    }

    internal TopDocs ExecuteMoreLikeThis(MoreLikeThisQuery mlt, int topN, ISideCollector? sideCollector = null, SearchStop? stop = null)
    {
        if (_sharedRankings.Value?.Similar.TryGetValue(mlt, out var shared) == true)
            return shared.Terms.Length == 0 ? TopDocs.Empty : SearchSimilar(shared.Terms, shared.Source);

        // The cache holds term extraction only; the query is always built by one routine, so a
        // warm search runs exactly the query a cold search would.
        var cacheKey = CreateMltCacheKey(mlt);
        if (_mltCache is null || !_mltCache.TryGetValue(cacheKey, out var terms))
        {
            terms = ExtractMoreLikeThisTerms(mlt);
            if (terms.Length == 0)
                return TopDocs.Empty;
            StoreMoreLikeThisTerms(cacheKey, terms);
        }

        return SearchSimilar(terms, mlt.DocId);

        TopDocs SearchSimilar((string Field, string Term, float Score)[] similar, int source)
        {
            var query = BuildMoreLikeThisQuery(similar, mlt.Parameters.BoostByScore);
            query.Boost = mlt.Boost;
            return SearchMoreLikeThis(query, source, topN, sideCollector, stop);
        }
    }

    /// <summary>Gets the cached term extraction for <paramref name="mlt"/>, if any. For tests.</summary>
    internal bool TryGetCachedMoreLikeThisTerms(
        MoreLikeThisQuery mlt,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out (string Field, string Term, float Score)[]? terms)
    {
        terms = null;
        return _mltCache is { } cache && cache.TryGetValue(CreateMltCacheKey(mlt), out terms);
    }

    internal int GetMoreLikeThisDocFreq(string qualifiedTerm)
        => qualifiedTerm.Length > MltDocFreqCacheMaximumTermLength
            ? ComputeMoreLikeThisDocFreq(qualifiedTerm)
            : _mltDocFreqCache.GetOrAdd(qualifiedTerm, this, static (term, searcher) =>
                searcher.ComputeMoreLikeThisDocFreq(term));

    private int ComputeMoreLikeThisDocFreq(string qualifiedTerm)
    {
        int total = 0;
        foreach (var reader in _readers)
            total += reader.GetDocFreqByQualified(qualifiedTerm);
        return total;
    }

    private static MltCacheKey CreateMltCacheKey(MoreLikeThisQuery mlt)
    {
        var p = mlt.Parameters;
        // Field names cannot contain NUL (it separates qualified terms), so the join is unambiguous.
        return new MltCacheKey(
            mlt.DocId, string.Join('\0', mlt.Fields), p.MaxQueryTerms, p.MinTermFreq, p.MinDocFreq, p.MaxDocFreq, p.MinWordLength);
    }

    private void StoreMoreLikeThisTerms(MltCacheKey cacheKey, (string Field, string Term, float Score)[] terms)
    {
        _mltCache ??= new ConcurrentDictionary<MltCacheKey, (string, string, float)[]>();
        _mltCache[cacheKey] = terms;
        if (Interlocked.Increment(ref _mltCacheCount) >= MltCacheSoftCap)
        {
            Interlocked.Exchange(ref _mltCache,
                new ConcurrentDictionary<MltCacheKey, (string, string, float)[]>());
            Interlocked.Exchange(ref _mltCacheCount, 0);
        }
    }

    /// <summary>
    /// Builds the MoreLikeThis query from extracted terms in ascending score order: one SHOULD
    /// clause per term, highest score first, boosted relative to the best term when
    /// <paramref name="boostByScore"/> is set.
    /// </summary>
    private static BooleanQuery BuildMoreLikeThisQuery((string Field, string Term, float Score)[] terms, bool boostByScore)
    {
        var builder = new BooleanQuery.Builder();
        float maxScore = terms[^1].Score;
        for (int i = terms.Length - 1; i >= 0; i--)
        {
            var (field, term, score) = terms[i];
            var termQuery = new TermQuery(field, term);
            if (boostByScore && maxScore > 0)
                termQuery.Boost = score / maxScore;
            builder.Add(termQuery, Occur.Should);
        }

        return builder.Build();
    }

    /// <summary>Runs the MoreLikeThis query and removes the source document from the results.</summary>
    private TopDocs SearchMoreLikeThis(BooleanQuery query, int sourceDocId, int topN, ISideCollector? sideCollector, SearchStop? stop)
    {
        // Count the source match independently of the competitive heap. The exhaustive side
        // collector also prevents WAND from skipping matches needed for an exact TotalHits.
        var excluding = new ExcludingSideCollector(sideCollector, sourceDocId);
        int candidates = topN < _totalDocCount ? topN + 1 : topN;
        var results = SearchCore(query, candidates, excluding, stop);

        // Exclude the source document from results.
        var scoreDocs = results.ScoreDocs;
        int sourceIdx = -1;
        for (int i = 0; i < scoreDocs.Length; i++)
        {
            if (scoreDocs[i].DocId == sourceDocId)
            {
                sourceIdx = i;
                break;
            }
        }

        int resultCount = Math.Min(topN, scoreDocs.Length - (sourceIdx >= 0 ? 1 : 0));
        var filtered = new ScoreDoc[resultCount];
        for (int input = 0, output = 0; input < scoreDocs.Length && output < resultCount; input++)
        {
            if (input != sourceIdx)
                filtered[output++] = scoreDocs[input];
        }

        return new TopDocs(results.TotalHits - (excluding.SourceMatched ? 1 : 0), filtered, results.IsPartial);
    }

    /// <summary>Enqueues a candidate into a bounded min-heap, evicting the
    /// lowest-scoring entry when capacity is exceeded.</summary>
    private static void EnqueueCandidate(
        PriorityQueue<(float Score, string Field, string Term), float> heap,
        int capacity, float score, string field, string term)
    {
        if (heap.Count < capacity)
        {
            heap.Enqueue((score, field, term), score);
        }
        else if (score > heap.Peek().Score)
        {
            heap.Dequeue();
            heap.Enqueue((score, field, term), score);
        }
    }
}
