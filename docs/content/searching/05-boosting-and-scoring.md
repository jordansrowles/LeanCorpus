# Boosting and scoring

LeanCorpus defaults to BM25 (`Bm25Similarity`).

## Available similarities

| Similarity | Model | Notes |
|---|---|---|
| `Bm25Similarity` | BM25 (k1=1.2, b=0.75) | Default |
| `Bm25PlusSimilarity` | BM25+ with lower-bound delta | Avoids over-penalising long docs |
| `Bm25LSimilarity` | BM25L with tf/(1+tf) modulated delta | More nuanced lower-bound than BM25+ |
| `TfIdfSimilarity` | Classic TF-IDF | `sqrt(tf) * idf / sqrt(dl)` |
| `TfIdfAugmentedSimilarity` | Augmented TF-IDF | `0.5 + 0.5 * tf/max_tf` |
| `TfIdfDoubleNormSimilarity` | Double-normalised TF-IDF | Two-stage normalisation |
| `TfIdfPivotedSimilarity` | Pivoted TF-IDF | Pivoted document length normalisation |
| `DirichletSimilarity` | LM with Dirichlet smoothing (μ=2000) | Bayesian smoothing towards collection |
| `LMAbsoluteDiscountingSimilarity` | LM with absolute discounting | Subtracts constant δ from counts |
| `LMJelinekMercerSimilarity` | LM with Jelinek-Mercer (λ=0.7) | Linear interpolation with collection |

All implement `ISimilarity`. The scoring model is used when searching and does not change what is written, so you can change it without reindexing. Set it on the searcher:

```csharp
var searcherConfig = new IndexSearcherConfig { Similarity = new Bm25PlusSimilarity() };
```

An index opened for writing through `LeanCorpusIndexHandle` also uses the model set on `IndexWriterConfig.Similarity`, unless the searcher sets its own. Before 4.3 the writer's setting was ignored. A searcher you create yourself cannot see the writer, so set the model there.

## Per-query boost

Every `Query` has a `Boost` (default `1.0`). Multiplies that query's contribution within a `BooleanQuery`:

```csharp
var q = new BooleanQuery.Builder()
    .Add(new TermQuery("title", "fox") { Boost = 3.0f }, Occur.Should)
    .Add(new TermQuery("body",  "fox") { Boost = 1.0f }, Occur.Should)
    .Build();
```

## Constant scores

`ConstantScoreQuery` assigns a fixed score; skips BM25:

```csharp
var filter = new ConstantScoreQuery(new TermQuery("status", "published"), score: 1.0f);
```

## Function scores

`FunctionScoreQuery` blends BM25 with a numeric field:

| ScoreMode | Effect |
|---|---|
| `Multiply` (default) | `score * fieldValue` |
| `Replace` | `fieldValue` |
| `Sum` | `score + fieldValue` |
| `Max` | `max(score, fieldValue)` |

```csharp
var boosted = new FunctionScoreQuery(
    new TermQuery("body", "phone"), "popularity", ScoreMode.Multiply);
```

For composed numeric fields, constants, and query scores, pass a
`DoubleValuesSource` instead:

```csharp
var source = DoubleValuesSource.FromDoubleField("popularity")
    .Add(DoubleValuesSource.Constant(1));
var boosted = new FunctionScoreQuery(
    new TermQuery("body", "phone"), source, ScoreMode.Multiply);
```

`FunctionQuery` uses a value source as the score for every live document.
Derive from `DoubleValuesSource` for application-specific freshness or
distance calculations.

## Index-time field boosting

Set a boost on each indexed field value. It persists in segment norms and applies to matching queries:

```csharp
var document = new LeanDocument();
document.Add(new TextField(
    "title",
    "A compact corpus",
    stored: true,
    boost: 3.0f));
document.Add(new TextField(
    "body",
    "Searchable article text",
    stored: true,
    boost: 1.0f));
```

A field boost must be finite and greater than zero. Use an unindexed stored field or a separate filter-only field when content must not contribute to ranking.

## Block-Max WAND

Leave this off unless you have measured a gain. Since 4.5 the normal path scores whole blocks at once and is two and a
half to five times as fast on our Wikipedia texts.

Block-Max WAND can skip postings blocks whose score upper bound cannot enter the current top-N:

```csharp
var searcherConfig = new IndexSearcherConfig
{
    EnableBlockMaxWand = true,
};
```

The current optimised path applies to should-only Boolean term queries when every postings stream has block metadata, no field in it has an index-time boost and there are no `MustNot` clauses. Other shapes fall back to exhaustive scoring.

Before 4.3 this setting could miss the best results, because it compared documents with another block's score limit. From 4.3 the results match the disabled path. The limits assume that a scoring model gives shorter documents and higher term frequencies a higher score, as every built-in model does.

`TotalHits` stays exact, so the hits are counted in a second pass that visits every match. That pass needs no scores and is fast.

Use [score explanations](11-score-explanations.md) for individual factors and [search internals](../contributors/search-internals.md) for the skipping model.

## See also

- <xref:Rowles.LeanCorpus.Search.Scoring.Bm25Similarity>
- <xref:Rowles.LeanCorpus.Search.Scoring.ISimilarity>
- <xref:Rowles.LeanCorpus.Search.Queries.ConstantScoreQuery>
- <xref:Rowles.LeanCorpus.Search.Queries.FunctionScoreQuery>
