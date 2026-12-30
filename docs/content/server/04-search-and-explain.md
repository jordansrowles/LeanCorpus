# Search and explain

Search requests use an explicit query discriminator in `query.kind`. The Community translator validates the discriminator, required fields, schema field types, nesting, clause count, wildcard and regular-expression complexity, and vector dimensions before the engine runs anything.

The supported query kinds are:

~~~text
queryString, term, terms, boolean, phrase, prefix, wildcard, regexp,
spanNear, intervals, match, multiMatch, matchAll, matchNone, range,
exists, fuzzy, disMax, constantScore, functionScore, moreLikeThis,
vector, hybrid, geoDistance, geoBoundingBox, geoShape
~~~

Each kind has a budget in `ServerCoreOptions`, for example `MaximumTermsQueryValues`, `MaximumMultiMatchFields`, `MaximumFuzzyExpansions`, `MaximumMoreLikeThisTerms` and `MaximumHybridQueries`, as well as the shared clause and depth limits. A query that exceeds one returns `query_too_complex`. `GET /v1/capabilities` lists the query kinds, field types, analysis components and limits the server accepts.

A `fuzzy` query without `maxEdits` takes the number of edits from the length of the term, up to `MaximumFuzzyEdits`: see [Fuzzy queries](../searching/01-query-types.md#fuzzy-queries).

For example:

~~~json
{
  "query": {
    "kind": "boolean",
    "must": [
      { "kind": "match", "field": "title", "text": "streaming search" }
    ],
    "mustNot": [
      { "kind": "term", "field": "isbn", "value": "978-1" }
    ]
  },
  "size": 10,
  "includeDocuments": true,
  "consistency": "Local"
}
~~~

Search returns hits, total-hit metadata, measured `timing.tookMilliseconds` and, optionally, stored documents. `POST /v1/indices/{name}/count` counts matches without returning hits, and `POST /v1/indices/{name}/query:validate` translates a query against the schema and limits without running it.

Hybrid and more-like-this queries return a ranked list; they cannot be sorted, paged with search-after, faceted, aggregated or collapsed.

## Facets, aggregations and highlights

Facets count matches per bucket: `kind` 0 is Terms, 1 is Range (with `ranges`) and 2 is DateHistogram (with `interval`). Aggregations compute values over every match: `kind` 0 is statistics, 1 histogram (with `interval`), 2 cardinality, 3 percentiles (with `percentiles`), 4 geo bounds and 5 geo centroid. Facets and aggregations cover every match, whatever page or collapse the hits use. One search may request at most `MaximumAggregations` of them together, each with at most `MaximumAggregationBuckets` buckets.

`highlight` returns fragments for stored, indexed text fields, with configurable tags, fragment length and fragment count, up to `MaximumHighlightFields` fields.

## Collapse, rescore and sessions

`collapse` returns the best hit for each value of a single-valued keyword field with doc values. It cannot be combined with sort or search-after.

`rescore` re-ranks the top `windowSize` hits with a second query. Each hit's final score is `queryWeight` times its first score plus `rescoreQueryWeight` times its second score, which is zero when the rescore query does not match:

~~~json
{
  "query": { "kind": "match", "field": "title", "text": "trail shoes" },
  "size": 10,
  "rescore": {
    "query": { "kind": "phrase", "field": "title", "terms": ["trail", "shoes"] },
    "windowSize": 100,
    "rescoreQueryWeight": 2
  }
}
~~~

The window must be at least the result size and at most `MaximumRescoreWindow`. A rescored page has no search-after cursor, and rescoring cannot be combined with sort, search-after, collapse, hybrid or more-like-this queries.

A search session holds one snapshot so that several searches see the same data. `POST /v1/indices/{name}/sessions` opens one with an optional `keepAlive`, and searches and counts pass its `sessionId`. Each use extends the session up to its keep-alive; `DELETE /v1/indices/{name}/sessions/{sessionId}` closes it. At most `MaximumSearchSessions` are open at once, and a session cannot wait for a write with `ReadYourWrites`.

## Sort and search-after

Sort definitions are applied in order and `_id` is always appended as the deterministic final tie-break. With no explicit sort, results use score followed by `_id`. Supported field sorts are Keyword, Boolean, Int64, Double and DateTime. The JSON SortDirection enum is 0 for ascending and 1 for descending.

~~~json
{
  "query": { "kind": "queryString", "text": "practical" },
  "size": 2,
  "sort": [
    { "field": "rank", "direction": 0 }
  ],
  "searchAfter": null
}
~~~

The response's `nextSearchAfter` is an opaque, versioned array. Copy it unchanged into the next request with the same query and sort definition:

~~~json
{
  "searchAfter": [1, "<sort identity from the response>", 10, "doc-001"]
}
~~~

The first value is the cursor version, the second binds the cursor to the exact sort shape, and the remaining values are the actual sort values in order, including `_id`. Cursor length, value types and sort identity are checked. A cursor from another sort or incompatible value is rejected instead of being guessed.

## Suggestions

`POST /v1/indices/{name}/suggest` suggests terms from an indexed text or keyword field. The input is analysed with the field's analyser.

- `mode` `Term` (the default) suggests spelling corrections for each analysed token, from indexed terms within `maxEdits` (1 or 2) edits, ranked by document frequency over edit distance. Candidates must share a character trigram with the token.
- `mode` `Completion` completes the last analysed token from indexed terms with that prefix, ranked by document frequency.

~~~json
{ "text": "runnign shoos", "field": "title", "mode": "Term", "size": 3 }
~~~

At most `MaximumSuggestions` options are returned per token. Spelling corrections use a trigram index built from the field's terms on first use after each refresh.

## Rank evaluation

`POST /v1/indices/{name}/rank-eval` runs rated queries and scores the ranking. Each query carries graded ratings for the documents it should find; unrated documents count as not relevant.

~~~json
{
  "metric": "NormalisedDiscountedCumulativeGain",
  "k": 10,
  "requests": [
    {
      "id": "trail-shoes",
      "query": { "kind": "match", "field": "title", "text": "trail shoes" },
      "ratings": [ { "documentId": "b", "rating": 3 }, { "documentId": "c", "rating": 1 } ]
    }
  ]
}
~~~

The metrics are `PrecisionAtK`, `RecallAtK`, `MeanReciprocalRank` and `NormalisedDiscountedCumulativeGain`. The binary metrics count a rating of at least `relevantRatingThreshold` (1 by default) as relevant. The response holds the mean over the queries that ran and, for each query, its score and the top hits that had no rating, which may hide relevant results. A query that fails reports its failure and is left out of the mean. One request may run at most `MaximumRankEvaluationQueries` queries.

## Explain

Explain uses the same query translator as Search and returns the engine explanation tree with match, score, description and child details. A query kind the engine cannot explain returns the typed `explain_not_supported` failure. A missing document returns a non-match response. Explain timings are separate from Search timings.
