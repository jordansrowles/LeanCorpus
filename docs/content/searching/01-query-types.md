# Query types

Every query derives from `Query`. Built-in queries live in `Rowles.LeanCorpus.Search.Queries`.

Choose the narrowest query that expresses the requirement. Exact term and point queries can seek directly to compact index structures. Patterns, broad alternatives, and positional trees do more expansion or verification work.

## Exact terms and sets

| Query | Use it for | Notes |
|---|---|---|
| `TermQuery` | One exact indexed term | Input is not analysed automatically. Best basic primitive for exact or pre-analysed terms. |
| `TermInSetQuery` | Any term from a set | Prefer it to a very large Boolean OR of term queries. |
| `TermsQuery` | Any exact UTF-8 term from a set | Avoids string conversion during term-dictionary lookup. |
| `FieldExistsQuery` | Documents with a value | Uses indexed field data rather than stored-field retrieval. |
| `MatchAllDocsQuery` | Every live document | Often combined with filters, sorting, or aggregations. |
| `MatchNoDocsQuery` | No documents | Useful as an explicit empty rewrite result. |

```csharp
var one = new TermQuery("status", "published");
var any = new TermInSetQuery("category", ["books", "music", "games"]);
```

## Compound and scoring queries

| Query | Use it for | Notes |
|---|---|---|
| `BooleanQuery` | Required, optional, and excluded clauses | Use `Must`, `Should`, and `MustNot`; see [Boolean queries](02-boolean-queries.md). |
| `DisjunctionMaxQuery` | Best matching field or clause | Adds a configurable fraction of scores from other matching clauses. |
| `CombinedFieldsQuery` | One analysed term set across several text fields | Useful when fields represent one logical body with different weights. |
| `ConstantScoreQuery` | Matching without similarity-based score variation | Wraps another query and assigns a fixed score. |
| `FunctionScoreQuery` | Combine a query score with a numeric field | Useful for recency, popularity, or business signals. |
| `FunctionQuery` | Rank every live document from a value source | Uses a `DoubleValuesSource` directly. |
| `RrfQuery` | Fuse independently ranked child queries | Reciprocal rank fusion avoids comparing unlike score scales directly. |

## Phrase, span, and intervals

These queries require indexed positions.

| Query | Use it for | Notes |
|---|---|---|
| `PhraseQuery` | Ordered terms with optional gaps | The simplest phrase form. |
| `MultiPhraseQuery` | Alternatives at one or more phrase positions | Supports explicit positions and slop. |
| `SpanTermQuery` | A term represented as a span | Leaf for other span queries. |
| `SpanNearQuery` | Ordered or unordered span proximity | Composes span leaves or other span queries. |
| `SpanOrQuery` | Alternative spans | All clauses must target the same field. |
| `SpanNotQuery` | Include spans that do not overlap an excluded span | A document matches while any include span survives; an excluded term elsewhere in the document does not remove it. |
| `SpanFirstQuery` | Spans ending before a field position | Wraps any span query. |
| `SpanContainingQuery` | Enclosing spans containing another span | Both clauses target the same field. |
| `SpanWithinQuery` | Inner spans contained by another span | Both clauses target the same field. |
| `FieldMaskingSpanQuery` | Treat one field's positions as another field | Enables cross-field positional composition. |
| `SpanMultiTermQueryWrapper` | Position-aware multi-term expansion | Supports prefix, wildcard, fuzzy, regex, and term ranges. |
| `IntervalsQuery` | Ordered, unordered, alternative, containment, or exclusion trees | Best for a complex positional expression. |

`ComplexPhraseQueryParser` accepts ordinary analysed quoted phrases and flat
parenthesised `OR` alternative slots. Unsupported embedded multi-term and
operator syntax is rejected. Its `InOrder` property applies only to multi-slot
span-based complex phrases; ordinary analysed phrases are unaffected.

See [Phrase and proximity](03-phrase-and-proximity.md) and [Intervals](10-intervals.md).

## Multi-term text queries

| Query | Use it for | Cost controls |
|---|---|---|
| `PrefixQuery` | Terms beginning with a fixed prefix | Longer fixed prefixes reduce dictionary expansion. |
| `WildcardQuery` | `*` and `?` patterns | Avoid leading wildcards on large term dictionaries. |
| `RegexpQuery` | Regular-expression matching of whole terms | Bound user patterns and test worst cases. |
| `FuzzyQuery` | Terms within edit distance 0 to 2 | `MaxExpansions` limits candidate terms, and the closest ones are kept. See [Fuzzy queries](#fuzzy-queries). |
| `TermRangeQuery` | Lexicographic term range | Bounds may be inclusive, exclusive, or `null` for unbounded. |

### Fuzzy queries

An edit adds, removes or changes one letter, or swaps two that are next to each other. A letter is a Unicode character, in
every language, so `cafe` is one edit from `café`, `图书` is one edit from `图书馆`, and `form` is one edit from `from`.

Without a number of edits, the length of the term decides:

| Letters in the term | Edits |
|---|---:|
| 1 or 2 | 0 |
| 3 to 5 | 1 |
| 6 or more | 2 |

In a short word, one other letter usually makes a different word. That is above all so in Chinese, where most words have
two characters. A number that you give is used as it is, for a short term too:

~~~csharp
new FuzzyQuery("title", "libary");              // two edits
new FuzzyQuery("title", "tea", maxEdits: 2);    // two edits, on a short word
FuzzyQuery.DefaultMaxEdits("tea");              // 1
~~~

Two edits cost more than one, and most of all in a field with many different characters, such as Chinese.

### Whole terms in patterns

`WildcardQuery` also matches whole terms. `*` matches any sequence of
characters and `?` matches exactly one Unicode character (a scalar value, so a
character outside the Basic Multilingual Plane counts once). A backslash makes
the next character literal, so `a\*b` matches only the term `a*b`; a trailing
backslash matches a literal backslash. Every execution route, including
expansion limits, uses the same rules.

`RegexpQuery` matches the whole term, like Lucene: `gov.*ment` and
`^gov.*ment$` are the same query and match `government`, while `ment` matches
no part of `government`. Match within a term with explicit wildcards, such as
`.*ment.*`. A document matching several terms is returned once, with the
terms' scores summed.

```csharp
var names = new TermRangeQuery(
    "surname",
    lowerTerm: "m",
    upperTerm: "r",
    includeLower: true,
    includeUpper: false);
```

`TermRangeQuery` compares indexed terms lexicographically. It is not a numeric range query and `"100"` does not sort numerically before `"20"`.

## Numeric and point queries

| Query | Use it for | Notes |
|---|---|---|
| `RangeQuery` | Inclusive `double` range over `NumericField` | BKD-backed. |
| `Int64RangeQuery` | Inclusive 64-bit integer range | Preserves integer precision. |
| `PointInSetQuery` | Any `double` value from a set | Useful for non-contiguous numeric filters. |
| `Int64PointInSetQuery` | Any 64-bit integer from a set | Avoids conversion through `double`. |

```csharp
var price = new RangeQuery("price", min: 10.0, max: 25.0);
var ids = new Int64PointInSetQuery("accountId", [12L, 48L, 91L]);
```

## Specialised queries

| Query | Use it for | Guide |
|---|---|---|
| `VectorQuery` | Exact Float32 or decoded historical Int8 nearest-neighbour search, optionally filtered | [Vector search](../advanced/05-vector-search.md) |
| `BlockJoinQuery` | Parent documents whose child documents match | [Block join](../advanced/06-block-join.md) |
| `MoreLikeThisQuery` | Documents similar to source text or a source document | [More Like This](../advanced/07-more-like-this.md) |
| `GeoBoundingBoxQuery` | Points inside a latitude/longitude rectangle | [Geo search](../advanced/10-geo-search.md) |
| `GeoDistanceQuery` | Points within a radius | [Geo search](../advanced/10-geo-search.md) |

## Run a query

```csharp
var query = new TermQuery("title", "fox");
var hits = searcher.Search(query, topN: 10);
```

`Search` returns `TopDocs`, containing total-hit information and ordered `ScoreDoc` values. Query boosts affect scoring and form part of query-cache identity.

For user query strings, use the [query parser](04-query-parser.md) or analyse input deliberately. Constructors generally expect indexed terms, not raw natural-language text.
