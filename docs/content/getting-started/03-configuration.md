# Writer configuration

`IndexWriterConfig` controls buffering, merging, compression, and analysis.

## Common setup

```csharp
var config = new IndexWriterConfig
{
    DefaultAnalyser = new StandardAnalyser(),
    RamBufferSizeMB = 512.0,
    MaxBufferedDocs = 10_000,
    MaxQueuedDocs   = 20_000,
    MergeThreshold  = 10,
    DurableCommits  = true,
    CompressionPolicy = FieldCompressionPolicy.Deflate,
    StoredFieldBlockSize = 16,
};
```

## Defaults

| Setting | Default | What it does |
|---|---|---|
| `RamBufferSizeMB` | `512.0` | Memory buffer before flush |
| `MaxBufferedDocs` | `10_000` | Doc count before flush |
| `MaxQueuedDocs` | `20_000` | Caps documents admitted into DWPT buffers; producers trigger a flush snapshot and wait when full |
| `DefaultAnalyser` | `StandardAnalyser` | Analyser for fields without a mapping |
| `Similarity` | `Bm25Similarity.Instance` | Scoring model for searches through the `LeanCorpusIndexHandle` that owns the writer |
| `DeletionPolicy` | `KeepLatestCommitPolicy` | Which old commits survive |
| `DurableCommits` | `true` | `fsync` before declaring commit successful |
| `CompressionPolicy` | `Deflate` | Stored field compression |
| `StoredFieldBlockSize` | `16` | Maximum docs per block; a 1 MiB raw-byte target can flush sooner |
| `PostingsSkipInterval` | `128` | Has no effect. Obsolete, removed in 5.0 |
| `MergeThreshold` | `10` | Segments of a similar size that trigger a merge |
| `BKDMaxLeafSize` | `512` | BKD tree leaf capacity |
| `MaxTokensPerDocument` | `0` (unlimited) | Token cap per document |
| `TokenBudgetPolicy` | `Truncate` | What happens when the cap is hit |
| `RepeatedValuePositionGap` | `100` | Positions between two values of one text field |
| `StoreTermVectors` | `false` | Whether to persist term vectors |
| `Metrics` | `NullMetricsCollector.Instance` | Metrics backend |

## Compression codec catalogue

Stored-field compression implementations are captured by the immutable
`CodecCatalog` used by the writer and searcher. Optional compression packages
register during startup; custom implementations can be added to a catalogue
before it is built:

```csharp
var compressionCodec = new MyCompressionCodec();
var codecCatalog = new CodecCatalogBuilder()
    .AddBuiltIns()
    .AddCompressionCodec(compressionCodec)
    .Build();

var config = new IndexWriterConfig
{
    CodecCatalog = codecCatalog,
    CompressionPolicy = (FieldCompressionPolicy)compressionCodec.PolicyByte,
};
```

`AddCompressionCodec` rejects a policy byte that is already present. To
intentionally change a built-in or registered implementation for this
catalogue, use `ReplaceCompressionCodec` before `Build()`. Existing catalogues
and open readers keep their captured implementation.

## Process-wide defaults

Configure process-wide defaults once during application startup, before creating
writers, searchers, managers, or query options:

```csharp
LeanCorpusDefaults.Configure(options =>
{
    options.Codecs.Catalog = myCatalog;

    options.IndexWriter.RamBufferSizeMB = 256;
    options.IndexWriter.MaxBufferedDocs = 5_000;
    options.IndexWriter.UseCompoundFile = true;

    options.IndexSearcher.ParallelSearch = true;
    options.IndexSearcher.QueryCache.Enabled = true;

    options.SearcherManager.RefreshInterval =
        TimeSpan.FromMilliseconds(500);
});
```

These are defaults for future configuration objects. The precedence is:

```text
built-in -> process-wide default -> local configuration -> request option
```

An explicit value on `IndexWriterConfig`, `IndexSearcherConfig`,
`SearcherManagerConfig`, or a request options object wins. Existing
configurations and active components keep the values captured when they were
created. `LeanCorpusDefaults.Reset()` restores the built-in values for future
objects.

Writer defaults such as `CompressionPolicy`, `StoredFieldBlockSize`,
`VectorQuantisation`, HNSW build parameters,
`TrackSequenceNumbers` (deprecated, removed in 5.0), and `SoftDeletesEnabled` affect newly written segment
representation or persisted metadata. New vectors use Float32, while new Int8,
BBQ and `.hnsw` graph writes are retired; selecting Int8 or BBQ is rejected.
`BuildHnswOnFlush` builds an opt-in Float32 vector graph (`.vgr`) with the HNSW
build parameters; see [Vector search](../advanced/05-vector-search.md#optional-vector-graph).
These settings do not replace the codec and segment metadata used to read an
existing index.

Factories create fresh analysis, policy, scoring, or diagnostic instances for
each receiving configuration. Stop-word lists and factory mappings are copied
when the defaults are published. A `SearcherManager` keeps its
factory-created slow-query log and analytics objects across searcher refreshes
and disposes a factory-created slow-query log when the manager is disposed.

Keep `Schema`, `IndexSort`, migration choices, destructive maintenance flags,
`CancellationToken`, `TopK`, and request filters local to the operation that
needs them.

## Backpressure and merge throttling

`MaxQueuedDocs` (default 20,000) caps documents admitted into DWPT buffers.
When the limit is full, one producer detaches the largest buffered DWPT as a flush
snapshot and the others wait for an admission slot to be released. Slots are released when snapshots detach,
before physical flush completion. Async writes also use a command channel sized
by this value when it is positive; when the document limit is disabled, the
channel uses its default capacity of 4,096. The separate `RamBufferSizeMB` and `MaxQueuedBytes`
settings constrain retained memory.

`MergeThrottleSegments` (default 0, disabled) blocks writes when the segment count reaches the threshold, for as long as the running merge takes. Writes go on without waiting when the merge policy finds nothing to merge. Set it to force merges to catch up before more documents are accepted, keeping the segment count bounded when indexing faster than merges can consolidate:

```csharp
var config = new IndexWriterConfig
{
    MergeThrottleSegments = 100,
};
```

## Field boosts and index sort

```csharp
var document = new LeanDocument();
document.Add(new TextField(
    "title",
    "A compact corpus",
    stored: true,
    boost: 3.0f));

var config = new IndexWriterConfig
{
    IndexSort = new IndexSort(
        SortField.Int64(
            "publishedAt",
            descending: true)),
};
```

Field boosts belong to field values and are persisted in segment norms. `IndexSort` controls physical document order for newly written and merged segments.

## Schema validation

```csharp
var schema = new IndexSchema { StrictMode = true }
    .Add(new FieldMapping("id",    FieldType.String) { IsRequired = true })
    .Add(new FieldMapping("title", FieldType.Text)   { IsRequired = true })
    .Add(new FieldMapping("price", FieldType.Numeric));

var config = new IndexWriterConfig { Schema = schema };
```

## See also

- <xref:Rowles.LeanCorpus.Index.Indexer.IndexWriterConfig>
- <xref:Rowles.LeanCorpus.Codecs.StoredFields.FieldCompressionPolicy>
