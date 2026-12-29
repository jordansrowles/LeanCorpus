# Schema validation

`IndexSchema` declares the expected field set. Attach to the writer and every `AddDocument` is validated.

## Define

```csharp
var schema = new IndexSchema { StrictMode = true }
    .Add(new FieldMapping("id",    FieldType.String) { IsStored = true, IsRequired = true })
    .Add(new FieldMapping("title", FieldType.Text)   { IsRequired = true })
    .Add(new FieldMapping("price", FieldType.Numeric));

var config = new IndexWriterConfig { Schema = schema };
```

## Generated schemas

With the source generator:

```csharp
[LeanDocument]
public partial class Product
{
    [LeanString("id", Required = true)]
    public required string Id { get; init; }
    [LeanText("title", Required = true)]
    public required string Title { get; init; }
    [LeanNumeric("price")]
    public double Price { get; init; }
}

var config = new IndexWriterConfig { Schema = ProductIndex.CreateSchema() };
```

`ProductIndex.CreateSchema()` uses the `[LeanDocument(StrictSchema = ...)]` default. Override with `ProductIndex.CreateSchema(strict: false)`.

## Strict vs lax

- `StrictMode = false` (default): unknown fields accepted silently.
- `StrictMode = true`: unknown fields throw `SchemaValidationException`.

Required fields throw regardless of mode. Type mismatches always throw.

## Per-field analyser

A `FieldMapping` can override the writer's default analyser:

```csharp
new FieldMapping("title", FieldType.Text) { Analyser = new StemmedAnalyser() }
```

An entry for the same field in `IndexWriterConfig.FieldAnalysers` wins over the mapping. The index records the
analyser of each field, so a writer that opens with a different one throws `AnalysisIdentityMismatchException`.

> [!IMPORTANT]
> Before 4.4.0 the analyser of a mapping was ignored, and the field used the writer's default. Such an index
> no longer opens for writing with the same schema. Index its documents again, or remove the analyser from the
> mapping to keep the old behaviour.

`IsStored` and `IsIndexed` describe a field. The field you add to a document decides both.

## See also

- <xref:Rowles.LeanCorpus.Index.Indexer.IndexSchema>
- <xref:Rowles.LeanCorpus.Index.Indexer.FieldMapping>
