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

        return SearchSegments(query, topN, sideCollector, stop);
    }

    private TopDocs SearchSegments(Query query, int topN, ISideCollector? sideCollector, SearchStop? stop)
    {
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

        var globalDFs = PrecomputeWithResourceChecks(query, options, sw, deadlineTicks); // NOSONAR: S8949, the checks before each step read the token in the options.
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
        return perSegmentTopN <= 0 || _readers.Count == 0
            ? []
            : StreamSegments(query, perSegmentTopN, options ?? SearchOptions.Default);
    }

    private IEnumerable<ScoreDoc> StreamSegments(Query query, int perSegmentTopN, SearchOptions options)
    {
        // One context for the whole search, entered only around work between results. The caller may read
        // each result from another asynchronous step, or read two streams in turns.
        var executionContext = CreateFuzzyQueryExecutionContext();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long? deadlineTicks = options.Timeout.HasValue
            ? (long)(options.Timeout.Value.TotalSeconds * System.Diagnostics.Stopwatch.Frequency)
            : null;

        Dictionary<(string Field, string Term), int>? globalDFs;
        using (EnterFuzzyQueryExecutionContext(executionContext))
            globalDFs = PrecomputeWithResourceChecks(query, options, sw, deadlineTicks); // NOSONAR: S8949, the checks before each step read the token in the options.
        if (globalDFs is null) yield break;
        long emittedBytes = 0;

        foreach (var reader in _readers)
        {
            if (options.CancellationToken.IsCancellationRequested) yield break;
            if (deadlineTicks.HasValue && sw.ElapsedTicks > deadlineTicks.Value) yield break;
            int segmentTopN = Math.Min(perSegmentTopN, reader.MaxDoc);
            if (emittedBytes + ((long)segmentTopN * Scoring.ScoreDoc.EstimatedBytes) > options.MaxResultBytes) yield break;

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
            return [];

        int topN = DerivePerSegmentTopN(options);
        return options.StreamResults
            ? SearchStreaming(query, topN, options)
            : SearchWhenRead(query, topN, options);
    }

    /// <summary>Finds the global top results when the first one is read, not before.</summary>
    private IEnumerable<ScoreDoc> SearchWhenRead(Query query, int topN, SearchOptions options)
    {
        foreach (var sd in Search(query, topN, options).ScoreDocs)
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
    public IAsyncEnumerable<ScoreDoc> SearchAsync(
        Query query,
        SearchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(options);
        ValidateQueryComposition(query);
        return StreamSegmentsAsync(query, options, cancellationToken);
    }

    private async IAsyncEnumerable<ScoreDoc> StreamSegmentsAsync(
        Query query,
        SearchOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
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
}
