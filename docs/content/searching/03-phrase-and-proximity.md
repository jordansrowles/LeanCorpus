# Phrase and proximity

Phrase, multi-phrase, span, and interval queries use indexed positions. Configure the field with positional index options before relying on these queries.

## `PhraseQuery`

`PhraseQuery` matches terms that stand next to each other, in order:

```csharp
var exact = new PhraseQuery("title", "quick", "brown", "fox");
```

Slop is how far the words may stand from their places in the phrase, counted once for the whole phrase:

```csharp
var loose = new PhraseQuery(
    "title",
    slop: 2,
    "quick",
    "fox");
```

| Slop | Text that `"quick fox"` also matches |
| --- | --- |
| `0` | Only `quick fox` |
| `1` | `quick brown fox` |
| `2` | `quick little brown fox`, and `fox quick`, the two words swapped |

A slop of `2` or more can therefore match words in another order. When the order matters, use `SpanNearQuery` with `inOrder: true` or `IntervalsOrderedSource`. When it does not matter at all, use `SpanNearQuery` with `inOrder: false` or `IntervalsUnorderedSource`.

`PhraseQuery` copies term and position arrays passed to its constructors. Its
`Terms` and `Positions` properties expose read-only views, so later changes to
the caller's arrays cannot change the query.

The scorer first intersects documents containing every term, choosing a rare term as the lead, then verifies positions. A phrase scores by how often it occurs. With a slop, an occurrence counts for less the further its words are from their places: an exact one counts as `1`, one that needs a slop of `1` as `1/2`, one that needs `2` as `1/3`.

## `MultiPhraseQuery`

Use `MultiPhraseQuery` when one phrase position accepts alternatives:

```csharp
var query = new MultiPhraseQuery(
    field: "body",
    termGroups:
    [
        ["quick", "fast"],
        ["brown"],
        ["fox", "vixen"],
    ],
    slop: 1);
```

Explicit positions represent gaps or analysis graphs:

```csharp
var query = new MultiPhraseQuery(
    "body",
    termGroups:
    [
        ["new"],
        ["york", "nyc"],
        ["office"],
    ],
    positions: [0, 1, 3],
    slop: 0);
```

A slop on a `MultiPhraseQuery` never changes the order of the words. It allows only for the distance between them.

Every group must contain at least one term. Terms within a group are de-duplicated. All groups target the query field.

Multi-phrase scoring currently uses the query boost as its base score, with field boosts applied where present. Do not assume it has the same BM25 score distribution as `PhraseQuery`.

## Span leaves and alternatives

`SpanTermQuery` is the leaf:

```csharp
var machine = new SpanTermQuery("body", "machine");
var learning = new SpanTermQuery("body", "learning");
```

Combine alternatives with `SpanOrQuery`:

```csharp
var technique = new SpanOrQuery(
    new SpanTermQuery("body", "learning"),
    new SpanTermQuery("body", "training"));
```

Each of these words that a document has adds to its score, so their order does not matter.

## `SpanNearQuery`

Compose nested spans with an explicit order rule:

```csharp
var near = new SpanNearQuery(
    clauses:
    [
        machine,
        technique,
    ],
    slop: 3,
    inOrder: true);
```

Slop is the number of positions in the whole match that no clause fills. "machine a b learning" has two, so it needs a slop of at least 2. With three or more clauses the gaps are added together.

Set `inOrder: false` when any order is acceptable. The spans can then also overlap, so two terms at the same position are a match.

`ComplexPhraseQueryParser.InOrder` has a narrower scope: it controls ordering
only for multi-slot flat-alternative complex phrases. It defaults to `true`;
ordinary analysed phrases remain graph-aware and ordered. A single alternative
slot is returned as `SpanOrQuery` and has no ordering relationship.

## `SpanNotQuery`

Return the included spans that don't overlap an excluded span:

```csharp
var included = new SpanNearQuery(
    [
        new SpanTermQuery("body", "search"),
        new SpanTermQuery("body", "engine"),
    ],
    slop: 4);

var excluded = new SpanTermQuery("body", "deprecated");
var query = new SpanNotQuery(included, excluded);
```

An excluded term elsewhere in the document doesn't stop it from matching.

## Span boundaries and containment

`SpanFirstQuery` limits matches to the start of a field. Use
`SpanContainingQuery` to return enclosing spans and `SpanWithinQuery` to return
their contained spans.

`FieldMaskingSpanQuery` reports positions from one field under another field
name, while `SpanMultiTermQueryWrapper` expands prefix, wildcard, fuzzy, regex,
or term-range matches into position-aware spans.

## Performance

Positional queries read more postings data than term conjunctions. Cost grows with common terms, repeated positions, alternatives, and slop. Prefer selective terms, keep user-generated alternatives bounded, and use the simplest query that captures the requirement.

For another containment surface and deeper positional trees, see
[Intervals](10-intervals.md).
