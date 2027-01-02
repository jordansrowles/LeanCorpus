namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    /// <summary>
    /// Returns the total number of documents matching the query without materialising
    /// a scored heap. Uses a zero-allocation count-only collector.
    /// </summary>
    /// <param name="query">The query to count matches for.</param>
    /// <returns>The total number of matching documents.</returns>
    public int Count(Query query)
    {
        ArgumentNullException.ThrowIfNull(query);
        query = RewriteQuery(query);
        ValidateQueryComposition(query);

        if (query.CreateWeight(this) is { } weight)
        {
            if (ReferenceEquals(weight.Approximation, query))
                throw new InvalidOperationException(
                    "A custom query weight cannot use its owning query as its approximation.");
            return Count(weight.Approximation);
        }

        if (query is MatchAllDocsQuery)
            return Stats.LiveDocCount;

        if (_readers.Count == 0)
            return 0;

        // MoreLikeThis is cross-segment — delegate to SearchCore.
        if (query is MoreLikeThisQuery mlt)
            return SearchCore(mlt, 1).TotalHits;

        if (query is RrfQuery rrf)
            return SearchCore(rrf, 1).TotalHits;

        // Block join: delegate to SearchCore.
        if (query is BlockJoinQuery bjq)
            return SearchCore(bjq, 1).TotalHits;

        return CountCore(query);
    }

    /// <summary>
    /// Zero-allocation count path. Uses <see cref="TopNCollector"/> with maxSize=0
    /// so that Collect only increments a counter without heap maintenance.
    /// </summary>
    private int CountCore(Query query)
    {
        using var fuzzyExecutionScope = PushFuzzyQueryExecutionContext();

        // Fast path: TermQuery — count from postings directly when possible.
        if (query is TermQuery tq)
        {
            int total = 0;
            foreach (var reader in _readers)
            {
                var qt = tq.CachedQualifiedTerm ??= string.Concat(tq.Field, "\x00", tq.Term);
                using var postings = reader.GetPostingsEnum(qt);
                if (postings.IsExhausted) continue;
                if (reader.HasDeletions)
                {
                    while (postings.MoveNext())
                        if (reader.IsLive(postings.DocId))
                            total++;
                }
                else
                {
                    total += postings.DocFreq;
                }
            }
            return total;
        }

        return CountWithCollector(query);
    }

    private int CountWithCollector(Query query)
    {
        // General path: count-only collector (zero allocation).
        var globalDFs = PrecomputeGlobalDocFreqsForSearch(query);
        var collector = new TopNCollector(maxSize: 0);

        if (!CanSearchSegmentsInParallel())
        {
            foreach (var reader in _readers)
                ExecuteQuery(query, reader, globalDFs, ref collector);
        }
        else
        {
            int maxDop = ResolvedSearchConcurrency;
            int total = 0;
            var lockObj = new object();
            Parallel.ForEach(_readers, new ParallelOptions { MaxDegreeOfParallelism = maxDop }, reader =>
            {
                var localCollector = new TopNCollector(maxSize: 0);
                ExecuteQuery(query, reader, globalDFs, ref localCollector);
                lock (lockObj) { total += localCollector.TotalHits; }
            });
            return total;
        }

        return collector.TotalHits;
    }
}
