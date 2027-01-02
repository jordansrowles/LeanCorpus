# Configuration reference

This page collects the main indexing, searching, refresh, and per-query settings. Defaults shown here are the values used by a newly constructed configuration object.

Start with defaults and change a setting only for a measured workload or an explicit operational requirement.

The tables below describe desktop defaults. Browser WebAssembly selects smaller buffers and caches, volatile commits and serial execution; see the [browser platform contract](browser-wasm.md).

## `IndexWriterConfig`

### Buffering and backpressure

| Setting | Default | Guidance |
|---|---:|---|
| `RamBufferSizeMB` | `512` | Flush target across buffered indexing work. Lower values reduce peak memory and create more segments. |
| `RamPerThreadHardLimitMB` | `256` | Hard limit for one documents-writer-per-thread buffer. `0` or more than `1945` flushes at `1945`, the most a buffer can address. |
| `MaxConcurrentFlushes` | `1` | Concurrent segment flushes. More concurrency increases I/O and temporary memory. |
| `MaxBufferedDocs` | `10,000` | Document-count flush trigger. |
| `MaxQueuedDocs` | `20,000` | Backpressure limit. `0` disables this guard and is not recommended. |
| `MaxQueuedBytes` | `512 MiB` | Byte-oriented queue guard for unusually large documents. |
| `MaxTokensPerDocument` | `0` | Token budget, with `0` meaning unlimited. |
| `TokenBudgetPolicy` | `Truncate` | Truncate or reject a document when its token budget is exceeded. |

The first reached flush trigger wins. Queue limits are backpressure controls, not extra buffers guaranteed to be filled.

Each DWPT owns one pooled `PostingsStore`. Its rented term-state arrays and
32 KiB postings-arena blocks are included in the writer's retained-memory
accounting. A flush transfers that store to an owned snapshot and replaces it
before segment I/O starts. Lowering the RAM or document thresholds therefore
changes segment frequency and arena lifetime, but not the postings file format.

### Analysis and schema

| Setting | Default | Guidance |
|---|---|---|
| `DefaultAnalyser` | `StandardAnalyser` | Used when no field analyser is configured. |
| `FieldAnalysers` | empty | Per-field analyser overrides. |
| `CharFilters` | empty | Character filters applied before tokenisation. |
| `StopWords` | `null` | Optional index-wide stop-word set. |
| `AnalyserInternCacheSize` | `4,096` | Has no effect: the analyser no longer creates strings to cache. Obsolete, removed in 5.0. |
| `RepeatedValuePositionGap` | `100` | Positions between two values of one text field, from `0` to `10,000`. A phrase needs at least this slop to match across values; `0` treats them as one text. Affects documents indexed from then on. |
| `Schema` | `null` | Optional `IndexSchema`; set it when field validation is required. |

Index-time and query-time analysis must agree for exact term matching. A schema catches accidental type or option changes before they become mixed segment behaviour.

### Storage and scoring

| Setting | Default | Guidance |
|---|---:|---|
| `Similarity` | BM25 | Scoring model for searches through the `LeanCorpusIndexHandle` that owns the writer, unless the searcher sets its own. Does not change what is written. |
| `CompressionPolicy` | `Deflate` | Stored-field block compression. |
| `StoredFieldBlockSize` | `16` | Maximum documents per block; a 1 MiB raw-byte target can flush sooner. |
| `PostingsSkipInterval` | `128` | Has no effect: postings use fixed blocks of 128 documents. Obsolete, removed in 5.0. |
| `StorePayloads` | `false` | Persists token payloads where analysis supplies them. |
| `StoreTermVectors` | `false` | Persists per-document term vectors. |
| `NormaliseVectors` | `true` | Normalises vectors at index time for cosine search. |
| `VectorQuantisation` | `None` | New vector indexes use Float32. `Int8` and `BBQ` writer choices are rejected; historical files remain readable. |
| `BuildHnswOnFlush` | `false` | Builds a Float32 vector graph (`.vgr`) for unquantised vector fields at flush and on every merge. |
| `HnswBuildConfig` | library default | Vector graph degree (`M`, `M0`) and construction beam (`EfConstruction`). |
| `HnswSeed` | `null` | Vector graph seed; `null` uses a fixed default so builds stay reproducible. |

Term vectors, payloads, vectors, and DocValues increase index size. Enable them only for features that consume them.

When `IndexSort` is enabled, physical document IDs are remapped during flush.
The captured postings store is not modified; one term at a time is copied into
bounded pooled scratch so positional, payload and term-vector data follow the
same permutation.

### Commits, merging, and compatibility

| Setting | Default | Guidance |
|---|---:|---|
| `DurableCommits` | `true` | Flushes file and directory metadata before commit success is reported. |
| `DeletionPolicy` | `KeepLatestCommitPolicy` | Retains only the latest unpinned commit. |
| `CompatibilityMode` | `Strict` | Refuses incompatible index formats. |
| `MergeThreshold` | `10` | Compatibility shorthand for the default tiered merge policy threshold. |
| `MergePolicy` | `TieredMergePolicy(10)` | Selects merge candidates. An explicitly assigned policy takes precedence over `MergeThreshold`. |
| `MergeThrottleSegments` | `0` | Segment-count write throttle, disabled at `0`. |
| `MaxConcurrentMerges` | `1` | Concurrent merge operations. |
| `MaxPendingMergeBytes` | `4 GiB` | Backpressure bound for scheduled merge work. |
| `BKDMaxLeafSize` | `512` | Maximum numeric points in a BKD leaf. |
| `IndexSort` | `null` | Optional physical segment sort. |
| `TrackSequenceNumbers` | `false` | Deprecated; removed in 5.0. Persists per-segment flush sequence ranges, which do not follow document admission order. |
| `SoftDeletesEnabled` | `false` | Enables soft-deletion metadata. |
| `SoftDeleteRetentionSeconds` | `86,400` | Retains soft-deleted documents for one day before merge reclamation. A writer without soft deletes keeps them. |

Changing an on-disk setting affects newly written segments. Existing segments retain their original format until merged or migrated.

## Process-wide defaults

`LeanCorpusDefaults` publishes optional defaults for configuration objects created
later in the same process. Configure them during application startup, before
creating writers, searchers, managers, or query options:

```csharp
LeanCorpusDefaults.Configure(options =>
{
    options.Codecs.Catalog = myCatalog;
    options.IndexOpen.CompatibilityMode = IndexOpenCompatibilityMode.Strict;

    options.IndexWriter.RamBufferSizeMB = 256;
    options.IndexWriter.MaxQueuedBytes = 1024L * 1024 * 1024;
    options.IndexWriter.DurableCommits = true;
    options.IndexSearcher.ParallelSearch = true;
    options.IndexSearcher.QueryCache.Enabled = true;
    options.SearcherManager.RefreshInterval = TimeSpan.FromSeconds(1);

    options.JsonMapping.MaxDepth = 32;
    options.Search.MaxResultBytes = 32 * 1024 * 1024;
    // Applies to historical BBQ graph search; Float32 and Int8 use exact scans.
    options.Search.Hnsw.Ef = 128;
});

var config = new IndexWriterConfig(); // Uses the published writer defaults
var durable = new IndexWriterConfig { DurableCommits = true }; // explicit value wins
```

The precedence is `built-in -> process-wide default -> local configuration ->
request option`. A local value on `IndexWriterConfig`, `IndexSearcherConfig`,
`SearcherManagerConfig`, or a request options object always wins. Existing
configurations and active components retain the snapshot captured at
construction. `LeanCorpusDefaults.Reset()` restores built-in values for future
objects; it does not rewrite an existing configuration.

The default groups are deliberately scoped:

| Group | Applies to | Examples |
|---|---|---|
| `Codecs` | Writer, searcher, and index-admin configurations | `Catalog` |
| `IndexOpen` | Writer, searcher, manager, and manager-created searchers | `CompatibilityMode` |
| `IndexWriter` | New writer configurations | Buffering, storage, durability, merging, vectors, soft deletes, and analysis factories |
| `IndexSearcher` | New searcher configurations | Parallel search, reader cache, Block-Max WAND, and query-cache settings |
| `SearcherManager` | New manager configurations | `RefreshInterval` |
| `JsonMapping` | New JSON mapping options | Field-name separator and mapping limits |
| `Scoring` | New writer and searcher configurations | Default and per-field similarity factories |
| `Diagnostics` | New writer and searcher configurations | Metrics, slow-query log, and analytics factories |
| `Search` | New query options | Result-byte budget, timeout, and the HNSW `ef` default for vector graphs and historical BBQ search; exact Float32 and Int8 scans ignore it |

`Schema`, `IndexSort`, deletion or migration choices, destructive maintenance
flags, `CancellationToken`, `TopK`, allow-lists, post-filters, and streamed
result selection remain local to the operation that needs them. Process-wide
writer defaults can change how newly written segments are represented, but they
do not change the codec or metadata required to read existing segments.

Factories create fresh analysis, policy, scoring, or diagnostic instances for
each receiving configuration. Stop-word lists and factory mappings are copied
when the snapshot is published. A `SearcherManager` keeps its factory-created
diagnostic instances across searcher refreshes and disposes factory-created
slow-query logging when the manager is disposed. Components supplied directly
by the caller retain caller ownership.

### Diagnostics

| Setting | Default | Guidance |
|---|---|---|
| `Metrics` | null collector | Receives indexing, flush, merge, and commit measurements. |

## `IndexSearcherConfig`

| Setting | Default | Guidance |
|---|---:|---|
| `Similarity` | BM25 | Search-time scoring model. If not set, a `LeanCorpusIndexHandle` uses the one set on its writer. |
| `CompatibilityMode` | `Strict` | Applies index-open format guardrails. |
| `ParallelSearch` | `false` | Searches segments in parallel. Useful for expensive multi-segment workloads, but adds scheduling overhead. |
| `MaxConcurrency` | `-1` | Automatic concurrency when parallel search is enabled. |
| `EnableQueryCache` | `false` | Caches complete `TopDocs` results by query fingerprint and result count. |
| `QueryCacheMaxEntries` | `1,024` | Soft entry cap. The current cache generation is replaced when the cap is exceeded. |
| `MaxCachedSegmentReaders` | `256` | Bound for lazily opened segment readers. |
| `MaxCachedSegmentReaderBytes` | `268435456` (256 MiB) | Estimated budget for what heavy segment-reader states hold in memory. Memory-mapped files are not counted. Active operations and cursors may temporarily exceed it until their leases end. |
| `MaxExactFacetBuckets` | `100,000` | Largest number of distinct values an exact facet request may count. |
| `EnableBlockMaxWand` | `false` | Enables score-bound skipping for supported top-N queries. |
| `FileCheckMode` | `Background` (`OnOpen` in a browser) | When file contents are checked against their checksums: in the background after opening, all when opening, or `Off`. See [Checking file contents](../index-management/03-validation-recovery.md#checking-file-contents). |
| `FileCheckMegabytesPerSecond` | `100` | Speed limit of the background check. `0` means no limit. |
| `DamagedFilePolicy` | `Report` | `FailSearches` makes searches fail once a file they need is found to be damaged. |
| `FileDamaged` | `null` | Called once for each damaged file, on the checking thread. |
| `Metrics` | null collector | Search metrics destination. |
| `SlowQueryLog` | `null` | Optional structured slow-query logger. Records the query text only with `IncludeQueryText`. |
| `SearchAnalytics` | `null` | Optional query analytics collector. Records the query text only with `IncludeQueryText`. |

The query cache is not an LRU and does not store per-segment filter bitsets. See [Query cache](../tips/02-query-cache.md).

## `SearcherManagerConfig`

| Setting | Default | Guidance |
|---|---:|---|
| `RefreshInterval` | `1 second` | Poll interval for newly committed generations. |
| `SearcherConfig` | new defaults | Applied to every replacement searcher. |
| `CompatibilityMode` | `Strict` | Checked before refresh opens commit metadata. |

Shorter refresh intervals improve visibility latency but increase metadata polling and searcher turnover. Use explicit leases around every acquired searcher.

## `SearchOptions`

| Setting | Default | Guidance |
|---|---:|---|
| `MaxResultBytes` | `long.MaxValue` | Approximate bound for retained result candidates. |
| `StreamResults` | `false` | Requests segment-order streaming rather than a fully collected global top-N. |
| `Timeout` | `null` | Optional wall-clock limit. Checked at documented safe points. |
| `CancellationToken` | `None` | Cooperative cancellation token. |

Convenience factories cover the common cases:

```csharp
var budgeted = SearchOptions.WithBudget(32 * 1024 * 1024);
var timed = SearchOptions.WithTimeout(TimeSpan.FromMilliseconds(250));
var bounded = SearchOptions.WithBudgetAndTimeout(
    32 * 1024 * 1024,
    TimeSpan.FromMilliseconds(250));

var cancellable = new SearchOptions
{
    MaxResultBytes = 32 * 1024 * 1024,
    Timeout = TimeSpan.FromMilliseconds(250),
    CancellationToken = cancellationToken,
};
```

Early termination sets `TopDocs.IsPartial`. Treat partial results as a deliberate API state, not a successful complete search.

## Related material

- [Writer configuration](03-configuration.md)
- [Resource controls](../searching/09-resource-controls.md)
- [Production deployment](../tips/04-production-deployment.md)
- [Validation and compatibility](../index-management/03-validation-recovery.md)
