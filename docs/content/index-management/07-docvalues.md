# DocValues

DocValues are per-document column stores that enable sorting, faceting, aggregations, and field collapsing without reading the inverted index. They live in separate sidecar files (`*.dvn`, `*.dvs`, etc.) and are populated at index time alongside postings.

## Declaring field usage

Keyword and numeric fields write DocValues only when the schema declares what they are for. Set
`FieldMapping.Usage` in `IndexWriterConfig.Schema`, or `IndexSchema.DefaultUsage` for every field
the schema does not map:

```csharp
var schema = new IndexSchema();
schema.Add(new FieldMapping("category", FieldType.String) { Usage = FieldUsage.Facet });
schema.Add(new FieldMapping("title-key", FieldType.String) { Usage = FieldUsage.Sort });
schema.Add(new FieldMapping("price", FieldType.Numeric) { Usage = FieldUsage.Sort | FieldUsage.Facet });

using var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = schema });
```

| Field type | `FieldUsage.Sort` | `FieldUsage.Facet` |
|---|---|---|
| `StringField` | `SortedDocValues` | `SortedSetDocValues` |
| `NumericField`, `Int64Field` | `NumericDocValues`, `SortedNumericDocValues` | the same |

Other field types keep their own structures whatever the usage:

| Field type | DocValues populated |
|---|---|
| `BinaryField` | `BinaryDocValues` |
| `GeoPointField` | `NumericDocValues` (encoded lat/lon) |
| Shape fields | Shape DocValues, unless `storeDocValues: false` |
| `TextField`, `StoredField` | None |
| `VectorField` | None (vectors use `.vec` and `.hnsw`) |

The index records the usage every segment wrote each field with, and the commit records the
declarations, so a writer reopened without a schema keeps them. `AddIndexes` also adopts the usages
the imported index declares, so documents added afterwards build the same structures; a field the
writer's own schema maps keeps its configured usage. The index sort fields are sortable without a
declaration. Stored values are retrieved from stored fields; they are not copied into
DocValues.

## Types

| Type | File | Use |
|---|---|---|
| `NumericDocValues` | `.dvn` | Single-valued `long` per document. Backs numeric sort fields and aggregations. |
| `SortedDocValues` | `.dvs` | Single-valued string ordinal per document. Backs string sort fields, faceting, and field collapsing. |
| `SortedSetDocValues` | `.dss` | Multi-valued string ordinals. Populated for `StringField` when a document has multiple values for the same field. |
| `SortedNumericDocValues` | `.dsn` | Multi-valued numeric values. Populated for `NumericField` and `Int64Field`. |
| `BinaryDocValues` | `.dvb` | Multi-valued byte arrays. Populated for `BinaryField`. |

Fields without a usage write no DocValues, which cuts indexing buffers, flush I/O and index size.
The inverted index still serves every query type for them.

To sort or facet on text, index a separate `StringField` with the value and declare its usage.

`BinaryField` and `GeoPointField` always write their DocValues.

For hierarchical facets, use `FacetPathIndexer.AddToDocument`. It writes each
path prefix as a queryable `StringField` with sorted-set DocValues, so
`HierarchicalFacetRequest` can count immediate children and `DrillDownQuery`
can select an exact path. The path encoder is length-prefixed and does not use
component delimiters as identity.

## Where DocValues are used

| Operation | DocValues type needed |
|---|---|
| Numeric sort | `NumericDocValues` |
| String sort | `SortedDocValues` |
| Faceting | `SortedDocValues` or `SortedSetDocValues` |
| Field collapsing | `SortedDocValues` |
| Numeric aggregations | `NumericDocValues` or `SortedNumericDocValues` |

Sorting and collapsing need `FieldUsage.Sort`; value facets need `FieldUsage.Facet`; range facets,
date facets and numeric aggregations accept either. When a segment holds the field but wrote it
without the usage, the search throws `FieldUsageException`, naming the field and the usage to
declare. A field that no segment holds is not an error. There is no fallback to the inverted index
for sorting, faceting, or aggregations.

Declaring a usage applies to documents written afterwards. Reindex the documents written before the
declaration before sorting or faceting on the field.

## Reading DocValues

DocValues readers are opened lazily per segment. They expose typed accessors keyed by field name:

```csharp
var reader = searcher.GetSegmentReader(0);
var numericValues = reader.GetNumericDocValues("price");
long value = numericValues.Get(docId);

var sortedValues = reader.GetSortedDocValues("category");
int ordinal = sortedValues.GetOrdinal(docId);
string category = sortedValues.LookupOrdinal(ordinal);
```

Most applications don't read DocValues directly; they go through `IndexSearcher` methods that use DocValues internally (sorting, faceting, aggregations).

## See also

- [Field types](../getting-started/02-fields.md)
- [Aggregations](../advanced/01-aggregations.md)
- [Field collapsing](../advanced/09-field-collapsing.md)
- [Sorting](../searching/06-sorting.md)
