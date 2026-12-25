# Field types

Built-in field types implement `IField`.

| Type | Indexed | Stored | Use |
|---|---|---|---|
| `TextField` | yes (analysed) | opt-in | Body text, tokenised and analysed |
| `StringField` | yes (whole value) | opt-in | Identifiers, tags and enums: not analysed |
| `NumericField` | yes (BKD point) | opt-in | Long, double, etc.: range queries |
| `VectorField` | indexed via `.vec` | flat `.vec` file | Dense float vectors for ANN |
| `BinaryField` | doc-values backed | yes | Raw byte arrays |
| `StoredField` | values-only | yes | String, int, long and double: retrieval only |
| `GeoPointField` | yes (Packed BKD and compatibility fields) | yes | Latitude/longitude filters and distance sorts |
| `XYPointField` | yes (Packed BKD) | no | Cartesian point filters and distance sorts; point DocValues are always written |
| `LatLonShapeField` | yes (Packed BKD) | no | Geographic points, lines, rectangles, polygons and collections |
| `XYShapeField` | yes (Packed BKD) | no | Cartesian points, lines, rectangles, polygons and collections |


## Sorting and faceting

`StringField`, `NumericField` and `Int64Field` match and range-query without
any extra declaration. To sort, collapse, facet or aggregate on one, declare its
usage in the writer's schema; the writer then builds the DocValues it needs:

```csharp
var schema = new IndexSchema();
schema.Add(new FieldMapping("tenant", FieldType.String) { Usage = FieldUsage.Facet });
schema.Add(new FieldMapping("price", FieldType.Numeric) { Usage = FieldUsage.Sort });
var config = new IndexWriterConfig { Schema = schema };
```

Undeclared fields write no DocValues, and sorting or faceting on them throws
`FieldUsageException`. See [DocValues](../index-management/07-docvalues.md).
Shape fields write Shape DocValues by default; pass `storeDocValues: false` to
omit them.

## Repeated numeric fields

Add a `NumericField` or `Int64Field` more than once to give a document several values. `JsonDocumentMapper` does this
for a JSON array of numbers. Range and set queries match the document through any of its values and return it once.
Sorting and single-value reads use the last value added; aggregations and facets see every value.

Before 4.3, range and set queries matched only the last value. An index written by an earlier release gains the
other values when its segments are merged, for example by `ForceMerge`, provided the field stored doc values. A field
indexed with `storeDocValues: false` must be indexed again.

## Index a document

```csharp
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;

var doc = new LeanDocument();
doc.Add(new StringField("id", "abc-123"));
doc.Add(new TextField("body", "Full text goes here"));
doc.Add(new NumericField("price", 29.99));
doc.Add(new VectorField("embedding", new float[] { 0.1f, 0.2f, 0.3f }));
doc.Add(new BinaryField("raw", new byte[] { 0x01, 0x02, 0x03 }));
doc.Add(new StoredField("source", "import"));
doc.Add(new GeoPointField("location", 51.5074, -0.1278));
doc.Add(new XYPointField("position", 12.5f, -4f));
doc.Add(new LatLonShapeField("park-boundary", new GeoPolygon(
    [new GeoPoint(51.50, -0.14), new GeoPoint(51.51, -0.14),
     new GeoPoint(51.51, -0.12), new GeoPoint(51.50, -0.12)])));
doc.Add(new XYShapeField("delivery-area", new XYRectangle(0, 0, 100, 75)));
writer.AddDocument(doc);
```

## Indexed vs stored

- **Indexed**: drives query matching and scoring.
- **Stored**: available via `IndexSearcher.GetStoredFields(docId)`.

A field can be both. Vectors and stored-only fields live in `.vec` and `.fdt`, not the inverted index.

## Several values in one field

Add a field more than once to give a document several values. All of them are
stored, and a term query matches a document when any value has the term.

Text values keep their own words together: positions leave a gap of 100 between
two values, so a phrase matches inside one value and not across two. The values
`Duke of York` and `City Road` do not match the phrase `"york city"`. Character
offsets are relative to their own value. Boosts other than 1 must be the same for
all values of a field.

Set `IndexWriterConfig.RepeatedValuePositionGap` to `0` when the values are pieces
of one text and phrases should match across them, or to more than `256`, the
largest phrase slop, so that no phrase query can. Changing it affects only
documents indexed afterwards.

## Geo points

`GeoPointField` keeps the `name_lat` and `name_lon` numeric compatibility
sub-fields and also writes a packed two-dimensional point on new segments.
Use `GeoBoundingBoxQuery`, `GeoDistanceQuery` or `SortField.GeoDistance`.

`XYPointField` writes packed Cartesian points and the point DocValues needed
for exact filters and distance sorting. Add repeated fields with the same name
to index multiple points for one document. Use `XYBoundingBoxQuery`,
`XYDistanceQuery` or `SortField.XYDistance`.

`LatLonShapeField` and `XYShapeField` index built-in points, rectangles, line
strings, polygons and geometry collections in Packed BKD. They are not stored.
They write Shape DocValues (`.dvg`) by default for spatial metadata
aggregations; pass `storeDocValues: false` to omit them. Use `GeoShapeQuery` or `XYShapeQuery` with
`SpatialRelation.Intersects`, `Within`, `Contains` or `Disjoint`. Query circles
are supported, but cannot be indexed. Shape relation rules, polygon holes,
boundary contact and multiple-value semantics are described in the [Geo search
guide](../advanced/10-geo-search.md).

## See also

- <xref:Rowles.LeanCorpus.Document.LeanDocument>
- <xref:Rowles.LeanCorpus.Document.Fields.FieldType>
