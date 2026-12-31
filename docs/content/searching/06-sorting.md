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

`SortField.Score` puts the best score first. `new SortField(SortFieldType.Score, "")` sorts ascending, like every other field, so it puts the lowest score first.

A field with several values sorts by its lowest value. Pass `SortValueSelector.Max` to use the highest:

```csharp
var byLastTag = new SortField(SortFieldType.String, "tag", descending: true, SortValueSelector.Max);
```

A document without a value sorts as `0` or as empty text. A document without a point is always last when sorting by distance.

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

When a `TermQuery` is sorted the same way as the index (same field, direction and value selector), the searcher reads each segment in document order and stops after `topN` live matches. Documents are already in sort order, so those are the right results. Scores are not calculated, and the results have `IsPartial` set because `TotalHits` counts only the documents that were read.

Segments written before 4.3 use this only when every document in them has one value with DocValues, or when the field's values are known to be in the right order. Merging or reindexing brings it back for the others.

## See also

- <xref:Rowles.LeanCorpus.Search.Scoring.SortField>
- <xref:Rowles.LeanCorpus.Index.Indexer.IndexSort>
