using Rowles.LeanCorpus.Analysis.Analysers;
using System.Runtime.CompilerServices;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Ranking;
namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    /// <summary>
    /// Executes a query and returns the top-<paramref name="topN"/> scoring documents.
    /// Checks the query cache first, then falls back to the full search pipeline.
    /// </summary>
    /// <param name="query">The query to execute.</param>
    /// <param name="topN">The maximum number of results to return.</param>
    /// <returns>A <see cref="TopDocs"/> containing the top-scoring documents and total hit count.</returns>
    public TopDocs Search(Query query, int topN)
    {
        ArgumentNullException.ThrowIfNull(query);
        query = RewriteQuery(query);
        ValidateQueryComposition(query);
        int requestedTopN = topN;
        int effectiveTopN = NormaliseTopN(topN);
        if (effectiveTopN < 0 || _readers.Count == 0)
            return TopDocs.Empty;

        using var activity = Diagnostics.LeanCorpusActivitySource.Source
            .StartActivity(Diagnostics.LeanCorpusActivitySource.Search);
        activity?.SetTag("search.query_type", query.GetType().Name);

        // Check query cache
        if (_queryCache is not null)
        {
            var cached = _queryCache.TryGet(query, requestedTopN, string.Empty, stages: null, _queryCacheId);
            if (cached is not null)
            {
                _config.Metrics.RecordCacheHit();
                activity?.SetTag("search.cache_hit", true);
                activity?.SetTag("search.total_hits", cached.TotalHits);
                return cached;
            }
            _config.Metrics.RecordCacheMiss();
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = SearchCore(query, effectiveTopN);
        sw.Stop();
        _config.Metrics.RecordSearchLatency(sw.Elapsed);

        activity?.SetTag("search.cache_hit", false);
        activity?.SetTag("search.total_hits", result.TotalHits);

        LogSlowQuery(query, sw.Elapsed, result);
        _config.SearchAnalytics?.Record(query, sw.Elapsed, result.TotalHits, cacheHit: false);

        CacheResult(query, requestedTopN, result);
        return result;
    }

    /// <summary>Keeps a complete result. One that ended early would be returned again to a search that has the time to finish.</summary>
    private void CacheResult(Query query, int topN, TopDocs result, string resultIdentity = "", RankingStageComparison? stages = null)
    {
        if (!result.IsPartial)
            _queryCache?.Put(query, topN, result, resultIdentity, stages, _queryCacheId);
    }

    /// <summary>Caps a request at the number of documents, so that a caller can ask for everything with <see cref="int.MaxValue"/>.</summary>
    private int NormaliseTopN(int topN)
        => Math.Min(topN, Math.Max(_totalDocCount, 1));

    private TopDocs SearchCore(Query query, int topN, ISideCollector? sideCollector = null, SearchStop? stop = null)
    {
        query = RewriteQuery(query);
        // Public entry points validate composition once (ADR049); SearchCore is also reached for
        // whole-index children such as RRF branches, which the root validation already covered.
        if (query is FuzzyQuery fuzzyQuery && HasCachedFuzzyNoMatches(fuzzyQuery))
            return TopDocs.Empty;

        using var fuzzyExecutionScope = PushFuzzyQueryExecutionContext();

        if (query.CreateWeight(this) is { } weight)
            return ExecuteWeight(query, weight, topN, sideCollector, stop);

        // MoreLikeThis is a cross-segment query: extract terms, build BooleanQuery, delegate
        if (query is MoreLikeThisQuery mlt)
            return ExecuteMoreLikeThis(mlt, topN, sideCollector, stop);

        // RRF: execute each child query independently, then fuse by rank
        if (query is RrfQuery rrf)
            return ExecuteRrfQuery(rrf, topN, sideCollector, stop);

        // Block join: execute child query, map results to parent docs
        if (query is BlockJoinQuery bjq)
            return ExecuteBlockJoinQuery(bjq, topN, sideCollector, stop);

        // Fast path for the most common query type — avoids
        // PrecomputeGlobalDocFreqs allocation and does only 1 dictionary
        // lookup per segment instead of 2.
        if (query is TermQuery tq)
            return SearchTermQuery(tq, topN, sideCollector, stop);

        // Fast path for FunctionScoreQuery wrapping a TermQuery: inline scoring,
        // reuse ThreadStatic postings buffer, skip PrecomputeGlobalDocFreqs.
        if (query is FunctionScoreQuery { IsSimpleNumericField: true } fsq
            && fsq.Inner is TermQuery fsqTq)
            return SearchFunctionScoreTermQuery(fsqTq, fsq, topN, sideCollector, stop);

        // Fast path for BooleanQuery with all-TermQuery clauses — compute
        // global DFs inline without the generic PrecomputeGlobalDocFreqs tree walk
        if (query is BooleanQuery bq && IsAllTermQueryBoolean(bq))
            return SearchBooleanTermQueryFast(bq, topN, sideCollector, stop);

        // Pattern-based queries (Prefix, Wildcard, Fuzzy) don't have static terms,
        // so PrecomputeGlobalDocFreqs produces an empty dictionary. Skip the tree walk.
        var globalDFs = PrecomputeGlobalDocFreqsForSearch(query);
        // Only the side collector that remembers matches may be called from several segments at once.
        bool isParallel = sideCollector is null or MatchedDocuments && CanSearchSegmentsInParallel();
        var collector = new TopNCollector(topN, isParallel ? null : sideCollector);

        if (!isParallel)
        {
            foreach (var reader in _readers)
            {
                if (stop?.Check() == true)
                    break;
                ExecuteQuery(query, reader, globalDFs, ref collector);
            }
        }
        else
        {
            int maxDop = ResolvedSearchConcurrency;
            var lockObj = new Lock();
            Parallel.ForEach(_readers, ParallelSegments(maxDop, stop), reader =>
            {
                if (stop?.Check() == true)
                    return;
                var localCollector = new TopNCollector(topN, sideCollector);
                ExecuteQuery(query, reader, globalDFs, ref localCollector);
                var localDocs = localCollector.ToTopDocs();
                lock (lockObj)
                {
                    collector.MergeTopDocs(localDocs);
                }
            });
        }

        var results = collector.ToTopDocs();
        return stop is null ? results : stop.Mark(results);
    }

    private static ParallelOptions ParallelSegments(int maximum, SearchStop? stop)
        => new() { MaxDegreeOfParallelism = maximum, CancellationToken = stop?.Cancellation ?? CancellationToken.None };

    private bool HasCachedFuzzyNoMatches(FuzzyQuery query)
    {
        if (!_config.UseFuzzyExpansionCache)
            return false;

        string fieldPrefix = string.Concat(query.Field, "\0");
        foreach (var reader in _readers)
        {
            if (!reader.TryGetCachedFuzzyMatches(
                    fieldPrefix,
                    query.Term,
                    query.MaxEdits,
                    query.MaxExpansions,
                    out var matches)
                || matches.Count != 0)
            {
                return false;
            }
        }

        return _readers.Count != 0;
    }

    internal TopDocs SearchWithCollectorStrategy(Query query, ITopNCollectorStrategy strategy)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(strategy);

        query = RewriteQuery(query);
        ValidateQueryComposition(query);
        using var fuzzyExecutionScope = PushFuzzyQueryExecutionContext();
        var collector = new TopNCollector(strategy);
        if (_readers.Count == 0)
            return collector.ToTopDocs();

        // These query families coordinate results across segments themselves.
        // Keep their existing execution and feed only their final candidates to
        // the bounded strategy.
        if (query is MoreLikeThisQuery or RrfQuery or BlockJoinQuery)
        {
            var results = SearchCore(query, _totalDocCount);
            foreach (var scoreDoc in results.ScoreDocs)
                collector.Collect(scoreDoc.DocId, scoreDoc.Score);
            return collector.ToTopDocs();
        }

        var globalDFs = PrecomputeGlobalDocFreqsForSearch(query);
        if (CanSearchSegmentsInParallel()
            && strategy is IParallelTopNCollectorStrategy parallelStrategy)
        {
            int maxDop = ResolvedSearchConcurrency;
            var mergeLock = new Lock();
            Parallel.ForEach(_readers, new ParallelOptions { MaxDegreeOfParallelism = maxDop }, reader =>
            {
                var workerStrategy = parallelStrategy.CreateWorker();
                var workerCollector = new TopNCollector(workerStrategy);
                ExecuteQuery(query, reader, globalDFs, ref workerCollector);
                lock (mergeLock)
                    parallelStrategy.MergeWorker(workerStrategy);
            });
        }
        else
        {
            foreach (var reader in _readers)
                ExecuteQuery(query, reader, globalDFs, ref collector);
        }
        return collector.ToTopDocs();
    }

    /// <summary>
    /// Executes a query and collects results through the provided <see cref="ICollector"/>.
    /// When <paramref name="collector"/> is a <see cref="CountCollector"/>, this uses a
    /// zero-allocation count-only path that avoids materialising a scored heap.
    /// </summary>
    /// <param name="query">The query to execute.</param>
    /// <param name="collector">The collector that receives matching document IDs and scores.</param>
    public void Search(Query query, ICollector collector)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(collector);
        ValidateQueryComposition(query);

        if (_readers.Count == 0) return;

        // CountCollector: use the zero-allocation count-only path.
        // CountCollector is a struct; when passed as ICollector it gets boxed.
        // Unsafe.Unbox gives us a ref to the struct inside the box so we can
        // update TotalHits without allocating.
        if (collector is CountCollector)
        {
            ref var unboxed = ref Unsafe.Unbox<CountCollector>(collector);
            unboxed.TotalHits = Count(query);
            return;
        }

        // Bridge through the scored path for custom collectors that need actual results.
        var result = Search(query, _totalDocCount);
        if (collector is not ILeafCollector leafCollector)
        {
            foreach (var sd in result.ScoreDocs)
                collector.Collect(sd.DocId, sd.Score);
            return;
        }

        var scorer = new CollectorScorer();
        for (int ordinal = 0; ordinal < _readers.Count; ordinal++)
        {
            int docBase = _docBases[ordinal];
            int maxDoc = _readers[ordinal].MaxDoc;
            int endDoc = docBase + maxDoc;
            leafCollector.SetSegment(ordinal, docBase, maxDoc);
            leafCollector.SetScorer(scorer);

            // Search results are score ordered, so scan them once per segment.
            // Segment-aware collectors are intended for aggregation rather than top-N ranking.
            foreach (var sd in result.ScoreDocs)
            {
                if (sd.DocId < docBase || sd.DocId >= endDoc)
                    continue;
                scorer.SetCurrent(sd.DocId, sd.Score);
                leafCollector.Collect(sd.DocId, sd.Score);
            }
        }
    }

    private sealed class CollectorScorer : Scorer
    {
        private int _docId = -1;
        private float _score;

        public override int DocId => _docId;

        public override float Score() => _score;

        public override float Score(int docId, float approximationScore) => approximationScore;

        internal void SetCurrent(int docId, float score)
        {
            _docId = docId;
            _score = score;
        }
    }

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

    /// <summary>
    /// Parses a query string, applies analysis, and searches.
    /// </summary>
    /// <remarks>
    /// A parser is created for each call. If the supplied analyser is reused by overlapping
    /// calls, it must support concurrent use; otherwise pass a separate analyser to each call.
    /// </remarks>
    public TopDocs Search(string queryString, string defaultField, int topN, IAnalyser? analyser = null)
    {
        analyser ??= new StandardAnalyser();
        var parser = new QueryParser(defaultField, analyser);
        var query = parser.Parse(queryString);
        return Search(query, topN);
    }

    /// <summary>
    /// Searches with cancellation support. Checks the token between segments and between
    /// inner sub-clauses, allowing long-running queries to be interrupted.
    /// </summary>
    public TopDocs Search(Query query, int topN, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        query = RewriteQuery(query);
        ValidateQueryComposition(query);
        int requestedTopN = topN;
        int effectiveTopN = NormaliseTopN(topN);
        if (effectiveTopN < 0 || _readers.Count == 0)
            return TopDocs.Empty;

        cancellationToken.ThrowIfCancellationRequested();

        using var activity = Diagnostics.LeanCorpusActivitySource.Source
            .StartActivity(Diagnostics.LeanCorpusActivitySource.Search);
        activity?.SetTag("search.query_type", query.GetType().Name);

        if (_queryCache is not null)
        {
            var cached = _queryCache.TryGet(query, requestedTopN, string.Empty, stages: null, _queryCacheId);
            if (cached is not null)
            {
                _config.Metrics.RecordCacheHit();
                activity?.SetTag("search.cache_hit", true);
                activity?.SetTag("search.total_hits", cached.TotalHits);
                return cached;
            }
            _config.Metrics.RecordCacheMiss();
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = SearchCancellableCore(query, effectiveTopN, cancellationToken);
        sw.Stop();
        _config.Metrics.RecordSearchLatency(sw.Elapsed);

        activity?.SetTag("search.cache_hit", false);
        activity?.SetTag("search.total_hits", result.TotalHits);

        LogSlowQuery(query, sw.Elapsed, result);
        _config.SearchAnalytics?.Record(query, sw.Elapsed, result.TotalHits, cacheHit: false);

        CacheResult(query, requestedTopN, result);
        return result;
    }

    private TopDocs SearchCancellableCore(Query query, int topN, CancellationToken cancellationToken)
    {
        using var fuzzyExecutionScope = PushFuzzyQueryExecutionContext();
        SearchStop? stop = cancellationToken.CanBeCanceled ? new SearchStop(cancellationToken) : null;

        // Cross-segment / composite queries: dispatch before the generic ExecuteQuery path
        if (query is MoreLikeThisQuery mlt)
            return ExecuteMoreLikeThis(mlt, topN, stop: stop);
        if (query is RrfQuery rrf)
            return ExecuteRrfQuery(rrf, topN, stop: stop);
        if (query is BlockJoinQuery bjq)
            return ExecuteBlockJoinQuery(bjq, topN, stop: stop);
        if (query is TermQuery tq)
            return SearchTermQuery(tq, topN, stop: stop);
        if (query is FunctionScoreQuery { IsSimpleNumericField: true } fsqCt
            && fsqCt.Inner is TermQuery fsqCtTq)
            return SearchFunctionScoreTermQuery(fsqCtTq, fsqCt, topN, stop: stop);
        // Fast path for BooleanQuery with all-TermQuery clauses
        if (query is BooleanQuery bq && IsAllTermQueryBoolean(bq))
            return SearchBooleanTermQueryFast(bq, topN, stop: stop);

        var globalDFs = PrecomputeGlobalDocFreqsForSearch(query, cancellationToken.ThrowIfCancellationRequested);
        var collector = new TopNCollector(topN);

        foreach (var reader in _readers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ExecuteQuery(query, reader, globalDFs, ref collector);
        }

        return collector.ToTopDocs();
    }

    /// <summary>
    /// Parses a query string and searches with cancellation support.
    /// </summary>
    /// <remarks>
    /// A parser is created for each call. If the supplied analyser is reused by overlapping
    /// calls, it must support concurrent use; otherwise pass a separate analyser to each call.
    /// </remarks>
    public TopDocs Search(string queryString, string defaultField, int topN,
        IAnalyser? analyser, CancellationToken cancellationToken)
    {
        analyser ??= new StandardAnalyser();
        var parser = new QueryParser(defaultField, analyser);
        var query = parser.Parse(queryString);
        return Search(query, topN, cancellationToken);
    }

    /// <summary>
    /// Executes a query under the supplied <see cref="SearchOptions"/>.
    /// The top-N heap must fit within the configured result-byte budget.
    /// The deadline and cancellation token are checked at segment boundaries; on
    /// early termination the returned <see cref="TopDocs"/> has <see cref="TopDocs.IsPartial"/> set to true.
    /// </summary>
    /// <param name="query">The query to execute.</param>
    /// <param name="topN">The maximum number of results to return.</param>
    /// <param name="options">Per-query resource controls.</param>
    public TopDocs Search(Query query, int topN, SearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(options);
        query = RewriteQuery(query);
        ValidateQueryComposition(query);
        if (topN < 0 || _readers.Count == 0)
            return TopDocs.Empty;

        long topNBytes = checked((long)topN * Scoring.ScoreDoc.EstimatedBytes);
        if (topNBytes > options.MaxResultBytes)
            throw new ArgumentException(
                $"MaxResultBytes ({options.MaxResultBytes}) is smaller than the requested top-N heap ({topNBytes} bytes).",
                nameof(options));
        topN = NormaliseTopN(topN);

        using var activity = Diagnostics.LeanCorpusActivitySource.Source
            .StartActivity(Diagnostics.LeanCorpusActivitySource.Search);
        activity?.SetTag("search.query_type", query.GetType().Name);
        if (options.Timeout.HasValue)
            activity?.SetTag("search.timeout_ms", (long)options.Timeout.Value.TotalMilliseconds);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        long? deadlineTicks = options.Timeout.HasValue
            ? sw.ElapsedTicks + (long)(options.Timeout.Value.TotalSeconds * System.Diagnostics.Stopwatch.Frequency)
            : null;

        var result = SearchCoreBudgeted(query, topN, options, deadlineTicks, sw);

        LogSlowQuery(query, sw.Elapsed, result);
        _config.SearchAnalytics?.Record(query, sw.Elapsed, result.TotalHits, cacheHit: false);

        return result;
    }

    private TopDocs SearchCoreBudgeted(Query query, int topN, SearchOptions options,
        long? deadlineTicks, System.Diagnostics.Stopwatch sw)
    {
        using var fuzzyExecutionScope = PushFuzzyQueryExecutionContext();

        // Cross-segment / composite queries: dispatch before the generic ExecuteQuery path
        var stop = new SearchStop(options, sw, deadlineTicks);
        if (query is MoreLikeThisQuery mlt)
            return ExecuteMoreLikeThis(mlt, topN, stop: stop);
        if (query is RrfQuery or BlockJoinQuery)
        {
            // Coordinators run whole child searches, so admit every bounded expansion first.
            if (!TryValidateExpansionLimitsWithResourceChecks(query, options, sw, deadlineTicks))
                return TopDocs.Empty.AsPartial();
            return query is RrfQuery budgetedRrf
                ? ExecuteRrfQuery(budgetedRrf, topN, stop: stop, expansionLimitsValidated: true)
                : ExecuteBlockJoinQuery((BlockJoinQuery)query, topN, stop: stop, expansionLimitsValidated: true);
        }

        var globalDFs = PrecomputeWithResourceChecks(query, options, sw, deadlineTicks);
        if (globalDFs is null) return TopDocs.Empty.AsPartial();
        var collector = new TopNCollector(topN);
        foreach (var reader in _readers)
        {
            if (stop.Check())
                break;
            ExecuteQuery(query, reader, globalDFs, ref collector);
        }

        var docs = collector.ToTopDocs();
        if (stop.IsStopped)
            return docs.AsPartial();
        // Block-max scoring skips documents that cannot reach the first results, so it cannot count them.
        return query is BooleanQuery boolean && IsAllTermQueryBoolean(boolean) && UsesBlockMaxWand(boolean)
            ? new TopDocs(CountCore(boolean), docs.ScoreDocs)
            : docs;
    }

    /// <summary>
    /// Executes a query and yields matches in segment order, segment by segment.
    /// Honours <see cref="SearchOptions.Timeout"/>, <see cref="SearchOptions.MaxResultBytes"/>,
    /// and <see cref="SearchOptions.CancellationToken"/> between segments. Results are
    /// not globally sorted by score: the caller receives each segment's local top-N,
    /// in segment order, with global doc IDs.
    /// </summary>
    /// <remarks>
    /// Use this when the caller wants to process results as they arrive, or when the
    /// total candidate count is too large to retain a global heap. The per-segment
    /// top-N matches the supplied <paramref name="perSegmentTopN"/>; pass
    /// <see cref="int.MaxValue"/> to retain every match per segment.
    /// </remarks>
    public IEnumerable<ScoreDoc> SearchStreaming(Query query, int perSegmentTopN = 1024,
        SearchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        ValidateQueryComposition(query);
        if (perSegmentTopN <= 0 || _readers.Count == 0)
            yield break;

        using var fuzzyExecutionScope = PushFuzzyQueryExecutionContext();

        options ??= SearchOptions.Default;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long? deadlineTicks = options.Timeout.HasValue
            ? (long)(options.Timeout.Value.TotalSeconds * System.Diagnostics.Stopwatch.Frequency)
            : null;

        var globalDFs = PrecomputeWithResourceChecks(query, options, sw, deadlineTicks);
        if (globalDFs is null) yield break;
        long emittedBytes = 0;

        foreach (var reader in _readers)
        {
            if (options.CancellationToken.IsCancellationRequested) yield break;
            if (deadlineTicks.HasValue && sw.ElapsedTicks > deadlineTicks.Value) yield break;
            int segmentTopN = Math.Min(perSegmentTopN, reader.MaxDoc);
            if (emittedBytes + ((long)segmentTopN * Scoring.ScoreDoc.EstimatedBytes) > options.MaxResultBytes) yield break;

            var segmentCollector = new TopNCollector(segmentTopN);
            ExecuteQuery(query, reader, globalDFs, ref segmentCollector);
            var segmentDocs = segmentCollector.ToTopDocs();
            emittedBytes += (long)segmentDocs.ScoreDocs.Length * Scoring.ScoreDoc.EstimatedBytes;
            foreach (var sd in segmentDocs.ScoreDocs)
                yield return sd;
        }
    }

    /// <summary>
    /// Executes a query and returns results as an <see cref="IEnumerable{ScoreDoc}"/>.
    /// When <see cref="SearchOptions.StreamResults"/> is true, results are yielded
    /// per-segment without building a global top-N heap. When false, results are
    /// materialised from a global top-N search and then yielded.
    /// </summary>
    /// <param name="query">The query to execute.</param>
    /// <param name="options">Per-query resource controls. <see cref="SearchOptions.StreamResults"/>
    /// determines whether results are streamed or materialised.</param>
    public IEnumerable<ScoreDoc> Search(Query query, SearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(options);
        query = RewriteQuery(query);
        ValidateQueryComposition(query);

        if (_readers.Count == 0)
            yield break;

        using var fuzzyExecutionScope = PushFuzzyQueryExecutionContext();

        if (options.StreamResults)
        {
            int perSegment = DerivePerSegmentTopN(options);
            foreach (var sd in SearchStreaming(query, perSegment, options))
                yield return sd;
            yield break;
        }

        // Non-streaming: materialise a global top-N then yield results.
        int topN = DerivePerSegmentTopN(options);
        var result = Search(query, topN, options);
        foreach (var sd in result.ScoreDocs)
            yield return sd;
    }

    /// <summary>
    /// Executes a query asynchronously and yields matches in segment order.
    /// Honours <see cref="SearchOptions.Timeout"/>, <see cref="SearchOptions.MaxResultBytes"/>,
    /// and both <paramref name="cancellationToken"/> and <see cref="SearchOptions.CancellationToken"/>.
    /// Results are not globally sorted by score.
    /// </summary>
    /// <param name="query">The query to execute.</param>
    /// <param name="options">Per-query resource controls.</param>
    /// <param name="cancellationToken">A cancellation token combined with
    /// <see cref="SearchOptions.CancellationToken"/>.</param>
    public async IAsyncEnumerable<ScoreDoc> SearchAsync(
        Query query,
        SearchOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(options);
        ValidateQueryComposition(query);

        if (_readers.Count == 0)
            yield break;

        // One context for the whole operation, entered only around synchronous work between yields.
        var executionContext = CreateFuzzyQueryExecutionContext();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            options.CancellationToken, cancellationToken);
        var ct = linkedCts.Token;

        int perSegment = DerivePerSegmentTopN(options);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long? deadlineTicks = options.Timeout.HasValue
            ? (long)(options.Timeout.Value.TotalSeconds * System.Diagnostics.Stopwatch.Frequency)
            : null;

        Dictionary<(string Field, string Term), int>? globalDFs;
        using (EnterFuzzyQueryExecutionContext(executionContext))
            globalDFs = PrecomputeWithResourceChecks(query, options, sw, deadlineTicks, ct);
        if (globalDFs is null) yield break;
        long emittedBytes = 0;

        foreach (var reader in _readers)
        {
            ct.ThrowIfCancellationRequested();
            if (deadlineTicks.HasValue && sw.ElapsedTicks > deadlineTicks.Value)
                yield break;
            int segmentTopN = Math.Min(perSegment, reader.MaxDoc);
            if (emittedBytes + ((long)segmentTopN * Scoring.ScoreDoc.EstimatedBytes) > options.MaxResultBytes)
                yield break;

            TopDocs segmentDocs;
            using (EnterFuzzyQueryExecutionContext(executionContext))
            {
                var segmentCollector = new TopNCollector(segmentTopN);
                ExecuteQuery(query, reader, globalDFs, ref segmentCollector);
                segmentDocs = segmentCollector.ToTopDocs();
            }
            emittedBytes += (long)segmentDocs.ScoreDocs.Length * Scoring.ScoreDoc.EstimatedBytes;

            foreach (var sd in segmentDocs.ScoreDocs)
                yield return sd;

            // Yield control back to the caller between segments.
            await Task.Yield();
        }
    }

    private static int DerivePerSegmentTopN(SearchOptions options)
    {
        if (options.MaxResultBytes == long.MaxValue)
            return 256;
        return Math.Max(1, (int)Math.Min(256, options.MaxResultBytes / Scoring.ScoreDoc.EstimatedBytes));
    }

    private TopDocs ExecuteWeight(Query owner, Weight weight, int topN, ISideCollector? sideCollector = null, SearchStop? stop = null)
    {
        if (ReferenceEquals(weight.Approximation, owner))
            throw new InvalidOperationException(
                "A custom query weight cannot use its owning query as its approximation.");
        var scorer = weight.CreateScorer(this)
            ?? throw new InvalidOperationException("Weight.CreateScorer() returned null.");

        // Stream approximation matches directly through a zero-capacity side
        // collector. This avoids materialising one ScoreDoc for every candidate
        // when a custom weight is used with exact facets or aggregations.
        var collector = new WeightedCandidateCollector(scorer, topN, sideCollector);
        SearchCore(weight.Approximation, 0, collector, stop);
        var results = collector.ToTopDocs();
        return stop is null ? results : stop.Mark(results);
    }

    /// <summary>Scores approximation matches while preserving exhaustive side collection.</summary>
    private sealed class WeightedCandidateCollector : ISideCollector
    {
        private readonly Scorer _scorer;
        private readonly ISideCollector? _sideCollector;
        private TopNCollector _collector;

        public WeightedCandidateCollector(Scorer scorer, int topN, ISideCollector? sideCollector)
        {
            _scorer = scorer;
            _sideCollector = sideCollector;
            _collector = new TopNCollector(topN);
        }

        public void Collect(int globalDocId, float score, SegmentReader reader, int localDocId)
        {
            float weightedScore = ScoreWithOwnScratch(_scorer, globalDocId, score);
            _sideCollector?.Collect(globalDocId, weightedScore, reader, localDocId);
            _collector.Collect(globalDocId, weightedScore);
        }

        public TopDocs ToTopDocs() => _collector.ToTopDocs();
    }

    private TopDocs SearchTermQuery(TermQuery query, int topN, ISideCollector? sideCollector = null, SearchStop? stop = null)
    {
        var qt = query.CachedQualifiedTerm ??= string.Concat(query.Field, "\x00", query.Term);
        int readerCount = _readers.Count;

        // One set of postings per segment, disposed below whichever step fails.
        var postingsArr = EnsureScratch(ref Scratch.Postings, readerCount);
        try
        {
            int globalDF = 0;
            for (int i = 0; i < readerCount; i++)
            {
                if (stop?.Check() == true)
                    return TopDocs.Empty.AsPartial();
                postingsArr[i] = _readers[i].GetPostingsEnum(qt);
                globalDF += postingsArr[i].DocFreq;
            }
            long globalCollectionFreq = RequiresCollectionStatistics(query.Field)
                ? GetGlobalCollectionFreq(qt)
                : 0;

            if (globalDF == 0)
                return TopDocs.Empty;

            // Phase 2: score using already-decoded postings
            float avgDocLength = Stats.GetAvgFieldLength(query.Field);
            var (f1, f2, f3) = ComputeTermFactors(globalDF, avgDocLength, globalCollectionFreq, query.Field);
            float boost = query.Boost;

            // Reuse the backing ScoreDoc[] across queries to avoid per-query allocation
            var collector = new TopNCollector(EnsureScratch(ref Scratch.CollectorHeap, topN), topN);

            for (int i = 0; i < readerCount; i++)
            {
                if (stop?.Check() == true)
                    break;
                ref var postings = ref postingsArr[i];
                if (postings.IsExhausted) continue;

                var reader = _readers[i];
                using var queryLease = reader.AcquireQueryLease();
                int docBase = reader.DocBase;
                bool hasDeletions = reader.HasDeletions;
                var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
                reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);

                while (postings.MoveNextUnchecked(out int docId, out int tf))
                {
                    if (hasDeletions && !reader.IsLive(docId)) continue;

                    int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                        ? fieldLengths.Value.Span[docId] : 1;
                    float score = ScoreTerm(f1, f2, f3, tf, docLength, query.Field);
                    if (boost != 1.0f) score *= boost;
                    score = ApplyFieldBoost(fieldBoosts, docId, score);
                    collector.Collect(docBase + docId, score);
                    sideCollector?.Collect(docBase + docId, score, reader, docId);
                }
            }

            var results = collector.ToTopDocs();
            return stop is null ? results : stop.Mark(results);
        }
        finally
        {
            for (int i = 0; i < readerCount; i++)
                postingsArr[i].Dispose();
            // A finished cursor would keep its index files reachable until the next search on this thread.
            Array.Clear(postingsArr, 0, readerCount);
        }
    }

    /// <summary>Fast path for FunctionScoreQuery wrapping a TermQuery.
    /// Same per-segment postings scan and BM25 scoring as SearchTermQuery,
    /// but combines the numeric field value inline after field boost and
    /// before the top-N collector. Skipping the generic SearchCore dispatch
    /// avoids PrecomputeGlobalDocFreqs, per-segment ExecuteQuery, and
    /// Parallel.ForEach delegate allocations.</summary>
    private TopDocs SearchFunctionScoreTermQuery(TermQuery tq, FunctionScoreQuery fsq, int topN, ISideCollector? sideCollector = null,
        SearchStop? stop = null)
    {
        var qt = tq.CachedQualifiedTerm ??= string.Concat(tq.Field, "\x00", tq.Term);
        int readerCount = _readers.Count;

        // One set of postings per segment, disposed below whichever step fails.
        var postingsArr = EnsureScratch(ref Scratch.Postings, readerCount);
        try
        {
            int globalDF = 0;
            for (int i = 0; i < readerCount; i++)
            {
                if (stop?.Check() == true)
                    return TopDocs.Empty.AsPartial();
                postingsArr[i] = _readers[i].GetPostingsEnum(qt);
                globalDF += postingsArr[i].DocFreq;
            }
            long globalCollectionFreq = RequiresCollectionStatistics(tq.Field)
                ? GetGlobalCollectionFreq(qt)
                : 0;

            if (globalDF == 0)
                return TopDocs.Empty;

            // Compute BM25 factors once from the global doc frequency.
            float avgDocLength = Stats.GetAvgFieldLength(tq.Field);
            var (f1, f2, f3) = ComputeTermFactors(globalDF, avgDocLength, globalCollectionFreq, tq.Field);
            float boost = tq.Boost;

            // Reuse the ThreadStatic collector heap.
            var collector = new TopNCollector(EnsureScratch(ref Scratch.CollectorHeap, topN), topN, sideCollector);

            for (int i = 0; i < readerCount; i++)
            {
                if (stop?.Check() == true)
                    break;
                ref var postings = ref postingsArr[i];
                if (postings.IsExhausted) continue;

                var reader = _readers[i];
                using var queryLease = reader.AcquireQueryLease();
                collector.SetSideCollectorContext(reader);
                int docBase = reader.DocBase;
                bool hasDeletions = reader.HasDeletions;
                var fieldLengths = reader.GetFieldLengthsForQuery(tq.Field);
                reader.TryGetFieldBoosts(tq.Field, out var fieldBoosts);
                bool hasNumericDocValues = reader.TryGetNumericDocValues(
                    fsq.NumericField, out var numericValues);

                // Single pass: BM25, field boost, function score, then top-N collect.
                while (postings.MoveNextUnchecked(out int docId, out int tf))
                {
                    if (hasDeletions && !reader.IsLive(docId)) continue;

                    int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                        ? fieldLengths.Value.Span[docId] : 1;
                    float score = ScoreTerm(f1, f2, f3, tf, docLength, tq.Field);
                    if (boost != 1.0f) score *= boost;
                    score = ApplyFieldBoost(fieldBoosts, docId, score);

                    // Modify the field-boosted BM25 score with the numeric doc value.
                    // Read the packed column once per segment instead of probing the
                    // sparse numeric map for every matching document.
                    if (hasNumericDocValues)
                    {
                        if (numericValues!.TryGetValue(docId, out double numericValue))
                            score = FunctionScoreQuery.Combine(score, numericValue, fsq.Mode);
                    }
                    else if (reader.TryGetNumericValue(fsq.NumericField, docId, out double fieldValue))
                    {
                        score = FunctionScoreQuery.Combine(score, fieldValue, fsq.Mode);
                    }

                    collector.Collect(docBase + docId, score * fsq.Boost);
                }
            }

            var results = collector.ToTopDocs();
            return stop is null ? results : stop.Mark(results);
        }
        finally
        {
            for (int i = 0; i < readerCount; i++)
                postingsArr[i].Dispose();
            // A finished cursor would keep its index files reachable until the next search on this thread.
            Array.Clear(postingsArr, 0, readerCount);
        }
    }
}
