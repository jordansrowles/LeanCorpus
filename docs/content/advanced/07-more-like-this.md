# More like this

`MoreLikeThisQuery` finds documents similar to a source document by extracting representative terms from its term vectors and turning them into a weighted boolean query.

```csharp
var mlt = new MoreLikeThisQuery(
    docId: 42,
    fields: new[] { "title", "body" },
    parameters: new MoreLikeThisParameters
    {
        MinTermFreq    = 2,
        MinDocFreq     = 5,
        MaxQueryTerms  = 25,
        MinWordLength  = 3,
        BoostByScore   = true
    });

var hits = searcher.Search(mlt, topN: 10);
```

`MoreLikeThisQuery` extracts terms across the whole index, so it must be the
root of a search, or a direct child of a root `RrfQuery`. Using it as a Boolean
clause, filter or block-join child throws `NotSupportedException`.

## Parameters

| Parameter | Default | Effect |
|---|---|---|
| `MinTermFreq` | `1` | Minimum occurrences in the source doc |
| `MinDocFreq` | `1` | Minimum docs containing the term |
| `MaxDocFreq` | `int.MaxValue` | Cap on doc frequency for common terms |
| `MaxQueryTerms` | `25` | Maximum terms in the generated query |
| `MinWordLength` | `3` | Minimum term length |
| `BoostByScore` | `true` | Weight terms by their TF-IDF score |

Raise `MinDocFreq` to filter rare terms that dominate similarity. Lower `MaxDocFreq` to filter ultra-common terms.

Term selection uses exact document frequencies across the searcher's complete
segment snapshot. Both frequency limits apply on cold and cached searches,
and `BoostByScore` weights the generated Boolean term clauses. Results and
scores may change in 4.0 without reindexing.

The source document is excluded from both the returned hits and `TotalHits`,
even when it ranks below the requested page. The page still fills up to
`topN` when enough other documents match. Aggregations exclude the source too.
MLT counts matches exhaustively to preserve these totals, including when
Block-Max WAND is enabled for ordinary Boolean searches.

In a `MultiReader`, the terms and their document frequencies come from all of
its indexes, and only the source document itself is left out.

## See also

- <xref:Rowles.LeanCorpus.Search.Queries.MoreLikeThisQuery>
- <xref:Rowles.LeanCorpus.Search.Queries.MoreLikeThisParameters>
