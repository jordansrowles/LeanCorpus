# Query cache

The query cache stores complete `TopDocs` results for a query fingerprint and requested `topN`. A hit skips query execution and top-N collection.

It does not cache per-segment bitsets and it is not an LRU.

## Enable

```csharp
var config = new IndexSearcherConfig
{
    EnableQueryCache = true,
    QueryCacheMaxEntries = 1_024,
};

using var searcher = new IndexSearcher(directory, config);
```

The cache is off by default.

## Lookup flow

```mermaid
flowchart TD
    Q[Query and requested topN] --> F[Create structural fingerprint]
    F --> L{Entry from this searcher?}
    L -->|Yes| H[Return a copy of the cached TopDocs]
    L -->|No| E[Execute query and collect top-N]
    E --> P[Store a copy, if the result is complete]
    P --> C{Soft entry cap exceeded?}
    C -->|No| R[Return result]
    C -->|Yes| S[Swap in an empty cache map]
    S --> R
```

## Cache identity

The fingerprint includes the query type, boost, and query-specific values. Examples include:

- field, term, range, slop, and Boolean occurrence;
- disjunction tie breaker and function-score mode;
- vector contents, `topK`, `efSearch`, oversampling, and filter;
- child-query trees;
- requested `topN`.

Two semantically identical query objects produce the same entry when their fingerprinted values match. A different `topN` is a different cache entry.

A ranked search also includes its profile, its pipeline stages and its rules, with the documents that they pin or boost. A custom `DoubleValuesSource` or `QueryRescorer` only reuses an entry when it is the same object or overrides `Equals`.

Results are copied when stored and when returned, so changing the array in a returned `TopDocs` is safe. A result that ended early, such as a ranked search with a stage that ran out of time, is not stored.

## Eviction

`QueryCacheMaxEntries` is a soft cap. When insertion takes the current map over the cap, one thread swaps the whole map for an empty concurrent dictionary. There is no least-recently-used ordering and no per-entry size accounting.

This design keeps reads lock-free and bounds what is retained simply, but a cap crossing can turn the next group of requests cold at once.

Size the cache from query repetition and result size. Each entry retains its `TopDocs`, including the score-document array, plus fingerprint and dictionary overhead. A larger `topN` costs more than a small one.

## Refresh lifetime

A directly constructed `IndexSearcher` owns its cache for that searcher lifetime.

`SearcherManager` creates one shared cache and passes it to replacement searchers. Each searcher only reuses results that it stored itself, so a search that is still running on the old searcher cannot answer for the new one. A refresh with new content also releases the old results. Hit and miss counters continue across refreshes.

Managers and searchers that are given the same `IndexSearcherConfig` object do not share a cache.

## When it helps

- dashboards repeat exactly the same query and result count;
- a small set of popular searches receives many requests;
- expensive vector or compound queries repeat between commits;
- the index refreshes less often than those queries repeat.

## When it hurts

- most query strings, vectors, filters, or `topN` values are unique;
- refreshes are so frequent that entries rarely receive a second lookup;
- result sets are large relative to the memory budget;
- latency depends on a stable warm set larger than the generation-swap cap.

The cache does not independently memoise a filter for reuse inside different Boolean or vector queries. A repeated filter only hits when the complete outer query fingerprint also matches.

## Observe

Cache hits and misses are recorded through the metrics collector. Monitor hit rate alongside retained memory and refresh rate. A high hit count does not prove the cache is beneficial if misses or generation swaps create unacceptable tail latency.

For a benchmark, include disabled, cold, warm, and post-refresh cases.
