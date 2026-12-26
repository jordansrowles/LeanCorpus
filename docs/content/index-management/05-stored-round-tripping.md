# Stored round-tripping

Generated maps materialise models from stored fields via `FromStoredDocument`. No separate data store lookup needed.

## Create a snapshot

```csharp
using Rowles.LeanCorpus.Mapping;

var snapshot = StoredDocument.Create(
    fields: new Dictionary<string, IReadOnlyList<string>>
    {
        ["id"] = ["p-1"],
        ["title"] = ["Stored fields"],
        ["price"] = ["19.99"]
    },
    binaryFields: null);
```

Search APIs expose stored fields as dictionaries. Pass those into `StoredDocument.Create`, then use the generated materialiser:

```csharp
var product = ProductIndex.FromStoredDocument(snapshot);
```

## Required fields

Required mapped members must be present in stored fields. Missing required values throw `InvalidOperationException`.

An empty collection leaves nothing in the index, and a `null` item is left out:

```csharp
[LeanText("tag")]
public IReadOnlyList<string>? Tags { get; init; }
```

If `tag` is absent, a nullable `Tags` is `null`, also when the original was empty. A property that is not nullable gets an empty collection. Values keep their order. With `Required = true` on the attribute, a document needs at least one value.

## Numeric encodings

| CLR type | Encoding |
|---|---|
| `DateTimeOffset` | `UnixMilliseconds`, `UnixSeconds`, or `UtcTicks`, which is stored to within 6.4 microseconds |
| `DateOnly` | `DateOnlyDayNumber` |
| `TimeOnly` | `TimeOnlyTicks` |
| `decimal` | `DecimalAsString` |

Stored values are parsed with `CultureInfo.InvariantCulture`. Malformed payloads raise the underlying parse exception.

Whole numbers are stored as `long`. A `ulong` above `long.MaxValue` throws `OverflowException` when the document is mapped.

## Limitations

`FromStoredDocument` is generated only when every mapped member can be materialised from stored fields. Vector fields live in the vector store, so any mapped vector member causes the generated materialiser to throw `NotSupportedException` (emits LCGEN004 at build time).

Geo points round-trip from the stored `latitude,longitude` payload exposed by `GeoPointField`. A point named `place` is indexed as the numbers `place_lat` and `place_lon`, so no other number can use those names (LCGEN002).

## See also

- [Source-generated mapping](../getting-started/04-source-generated-mapping.md)
- <xref:Rowles.LeanCorpus.Mapping.StoredDocument>
