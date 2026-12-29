# Reciprocal rank fusion

`RrfQuery` merges result lists by rank, not score. Children don't need score normalisation.

## Formula

```text
score(d) = Σ 1 / (k + rank_i(d))
```

`rank_i(d)` is the 1-based position of document `d` in child query `i`'s results. `k` defaults to `60`.

## Combining text and vector results

```csharp
var rrf = new RrfQuery(k: 60)
    .Add(new TermQuery("body", "machine"))
    .Add(new VectorQuery("embedding", queryVector, topK: 50));

var hits = searcher.Search(rrf, topN: 10);
```

`RrfQuery` runs each child as an independent top-level search, so it must be the
root of a search. Using it as a Boolean clause, filter or block-join child
throws `NotSupportedException`.

## Which documents count

A document's rank in a child query counts when it is within `WindowSize`, which
is 1,000 unless you set it:

```csharp
var rrf = new RrfQuery(k: 60, windowSize: 200);
```

The order is the same for every page size, and `TotalHits` counts every document
that any child query matches. Documents outside every window come last, with a
score of zero. A larger window takes more time and memory for each child query.

A `MultiReader` ranks each child query over all of its indexes before it fuses
them, so the result is the same as for one index with the same scores.

## Tuning k

Higher `k` flattens the contribution from top-ranked documents. Default `60` is from the original RRF paper.

## Combining pre-computed TopDocs

```csharp
var fused = RrfQuery.Combine(new[] { topDocsA, topDocsB }, topN: 10, k: 60);
```

Every document in the lists counts, and `k` must be greater than zero. The
result is partial when one of the lists is.

## See also

- <xref:Rowles.LeanCorpus.Search.Queries.RrfQuery>
