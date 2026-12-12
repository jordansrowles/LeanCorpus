# Sorting

By default, results are ordered by relevance score.

## Sort by field

```csharp
using Rowles.LeanCorpus.Search.Scoring;

var sort = new[]
{
    SortField.Numeric("price"),
    SortField.String("id"),
};

var hits = searcher.Search(new TermQuery("category", "books"), 10, sort);
```

Field sorts read DocValues that the writer builds only for fields declared with `FieldUsage.Sort`.
Declare them in `IndexWriterConfig.Schema`; sorting on a field written without that usage throws
`FieldUsageException`:

```csharp
var schema = new IndexSchema();
schema.Add(new FieldMapping("price", FieldType.Numeric) { Usage = FieldUsage.Sort });
schema.Add(new FieldMapping("id", FieldType.String) { Usage = FieldUsage.Sort });
var config = new IndexWriterConfig { Schema = schema };
```

`TextField` cannot be sorted; index a separate `StringField` copy and declare it. Index sort fields
are sortable without a declaration. See
[declaring field usage](../index-management/07-docvalues.md#declaring-field-usage) and, for fields that
already hold documents, [reindexing](../reference/upgrades.md#declaring-sort-and-facet-fields).

Sort field types (`SortFieldType`): `Score`, `DocId`, `Numeric`, `Int64`, `String`, `GeoDistance` and `XYDistance`. Use the `SortField.Numeric`, `Int64`, `String`, `SortedNumeric`, `SortedInt64`, `GeoDistance` and `XYDistance` factories; the distance sorts take an origin.

## Index-time sort

`IndexSort` physically reorders documents within each segment at flush time:

```csharp
var config = new IndexWriterConfig
{
    IndexSort = new IndexSort(
        SortField.Int64("publishedAt", descending: true))
};
```

`SortFieldType.Score` is not allowed for `IndexSort`.

## Early termination

When the search sort matches the index sort (same field, same direction), the searcher walks postings in document-ID order without scoring. Document IDs are already in sort-key order, so the first topN live documents are the correct topN results. No score computation, no key extraction, no heap selection.

## See also

- <xref:Rowles.LeanCorpus.Search.Scoring.SortField>
- <xref:Rowles.LeanCorpus.Index.Indexer.IndexSort>
