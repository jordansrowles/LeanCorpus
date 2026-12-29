# LINQ queries

`LeanQueryable<T>` runs LINQ queries against an index. A query gives the answer that the same query would give over a list of the stored documents. A query that the index cannot answer throws `NotSupportedException` instead of giving a different answer, and `.AsEnumerable()` runs the rest of it in memory.

## Quick start

With the source generator:

```csharp
using Rowles.LeanCorpus.Linq;

using var searcher = new IndexSearcher(directory);
var results = ProductIndex
    .AsQueryable(searcher)
    .Where(p => p.Status == "active" && p.Price > 20.0)
    .Select(p => p.Title)
    .Take(10)
    .ToList();
```

Without the source generator, construct with a field resolver:

```csharp
var articles = new LeanQueryable<Article>(
    searcher, map,
    propertyName => propertyName switch
    {
        "Title"  => ArticleFields.Title,
        "Year"   => ArticleFields.Year,
        "Status" => ArticleFields.Status,
        _ => null
    });

var recent = articles.Where(a => a.Year > 2023 && a.Status == "active").ToList();
```

## Supported expressions

| C# expression | Query produced |
|---|---|
| `d.Field == "value"` | `TermQuery` |
| `d.Field == 42` | `RangeQuery` or `Int64RangeQuery` from 42 to 42 |
| `d.Field > value`, `>=`, `<`, `<=` | `RangeQuery` or `Int64RangeQuery`, open at the other end |
| `d.Field.Contains("sub")` | `WildcardQuery("*sub*")` |
| `d.Field.StartsWith("pre")` | `PrefixQuery("pre")` |
| `d.Field.EndsWith("suf")` | `WildcardQuery("*suf")` |
| `d.Tags.Contains("value")` | The same query as `==`, on a field with several values |
| `values.Contains(d.Field)` | `TermInSetQuery`, `PointInSetQuery` or `Int64PointInSetQuery` |
| `a && b` | `BooleanQuery` with `Must` clauses |
| `a \|\| b` | `BooleanQuery` with `Should` clauses |
| `!a`, `d.Field != value` | `BooleanQuery` with a `MustNot` clause |

A document without the field matches `d.Field != value`, as `null` does in memory.

### Text

Text is compared ordinally. `StringComparison.Ordinal` is accepted, and any other comparison is refused. `*`, `?` and `\` in the text are searched for as they are.

On an analysed text field the comparison is made against each term, so `d.Title == "red fox"` does not find a title with those two words. Use a [phrase query](03-phrase-and-proximity.md) for that.

### Values

The value must be a constant, a captured variable or a field. A property or a method call is refused, because translating a query must not run other code. Read it into a variable first:

```csharp
var status = order.Status;
var matching = articles.Where(a => a.Status == status);
```

- `null` is refused. Use `FieldExistsQuery` to find documents with or without a field.
- `values` in `values.Contains(d.Field)` must be a collection in memory, such as an array, a `List<T>` or a `HashSet<T>`, of at most 10,000 values. A set with its own comparer is refused.
- A cast that can change the value, such as `(int)d.Price`, is refused.
- An enum can be compared when it is stored as a number.

### Dates and times

`DateOnly` and `TimeOnly` work without further settings. The descriptor of a `DateTimeOffset` property has to say how the value is stored:

```csharp
public static readonly LeanField<Article, DateTimeOffset> Published =
    new("published", FieldType.Numeric, isStored: true, isIndexed: true, isRequired: true)
    {
        NumericEncoding = LeanNumericEncoding.UnixSeconds
    };
```

The comparison is made with the value as it was stored. With `UnixSeconds`, a document from 12:00:05.250 is stored as 12:00:05.

## LINQ operators

| Operator | Behaviour |
|---|---|
| `Where` | Must come before `Skip` and `Take` |
| `OrderBy`, `ThenBy` and their descending forms | Sort by a mapped field that declares `FieldUsage.Sort`, text ordinally and missing values first. Must come before `Skip` and `Take` |
| `Skip`, `Take` | Can be repeated, and apply in the order written |
| `Select` | Runs on each document that is returned |
| `ToList`, `ToArray`, `foreach` | Return every match |
| `First`, `Single`, `Last`, `ElementAt` and their `OrDefault` forms | Read only the documents they need |
| `Count`, `LongCount`, `Any` | Count matches without reading documents |

`First`, `Single`, `Last`, `Count`, `LongCount` and `Any` also take a predicate. `Where` and `OrderBy` can follow a `Select` when they use a mapped field that it passes on, as in `.Select(a => new { a.Title, a.Year }).Where(x => x.Year > 2023)`. They then use the value in the index, so code in the property's own setter or getter has no effect on them.

Any other operator, such as `Distinct`, `GroupBy` or `Sum`, is refused. Call `.AsEnumerable()` before it:

```csharp
var years = articles.Where(a => a.Status == "active").Select(a => a.Year).AsEnumerable().Distinct();
```

Without an order, documents come back by score. `Skip` still has to find the documents that it passes over, so [paging with `SearchAfter`](12-pagination-and-rescoring.md) suits deep pages better.

## Time limits and cancellation

Pass [`SearchOptions`](09-resource-controls.md) to set a time limit or a cancellation token. A list with only some of the matches would look like the whole answer, so a cancelled query throws `OperationCanceledException` and a query that runs out of time throws `TimeoutException`.

## AOT

LINQ queries work with Native AOT. Projections run in the expression interpreter, which needs no generated code.

## See also

- [Query types](01-query-types.md)
- [Source-generated mapping](../getting-started/04-source-generated-mapping.md)
- <xref:Rowles.LeanCorpus.Linq.LeanQueryable`1>
