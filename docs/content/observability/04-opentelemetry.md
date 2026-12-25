# OpenTelemetry

LeanCorpus exposes activities and metrics through the standard BCL APIs. Export to any OpenTelemetry backend.

## Source names

| Kind | Name |
|---|---|
| `ActivitySource` | `Rowles.LeanCorpus` |
| `ActivitySource` (investigation only) | `Rowles.LeanCorpus.FileSystem` |
| `Meter` | `Rowles.LeanCorpus` |

Subscribe to `Rowles.LeanCorpus` for normal tracing. `Rowles.LeanCorpus.FileSystem` records one span
per physical file operation and is meant for bounded investigations; the
[activity inventory](09-activity-inventory.md) lists every span on both sources, the naming
conventions and how sampling applies.

## Activities

| Activity | Tags |
|---|---|
| `leancorpus.search` | `search.query_type`, `search.total_hits`, `search.cache_hit` |
| `leancorpus.index.commit` | `index.commit_generation`, `index.segment_count`, `index.commit.durable`, `index.commit.compound`, `store.kind`, `index.commit.succeeded`, `index.commit.failed_phase` |
| `leancorpus.index.flush` | `index.segment_id`, `index.doc_count` |
| `leancorpus.index.merge` | `index.segment_id`, `index.segments_merged`, `index.doc_count`, `index.merge.succeeded` |
| `leancorpus.index.recovery` | `index.recovery.outcome`, `index.recovery.cleanup_orphans`, `index.recovery.commit_count`, `index.recovery.rejected_commits`, `index.recovery.fallback`, `index.commit_generation` |
| `leancorpus.index.file_check` | none |

A file check adds an `index.file_damaged` event for each damaged file, with `index.segment_id`, `index.file_name` and `exception.message`.

Recovery adds an `index.recovery.commit_rejected` event for each commit it does not select, with `index.commit_generation`, `index.recovery.reason`, `index.file_name`, `exception.type` and `exception.message`. The outcome is `selected`, `empty`, `corrupt`, `mapping_failed`, `access_denied` or `io_error`.

Activities are only allocated when a listener samples them. The table lists the main spans; the
activity inventory lists all of them.

## Metrics

`leancorpus.search.duration`, `leancorpus.search.count`, `leancorpus.cache.hits`, `leancorpus.cache.misses`, `leancorpus.index.flush.duration`, `leancorpus.index.merge.duration`, `leancorpus.index.merge.segments`, `leancorpus.index.commit.duration`, `leancorpus.store.sync.duration`, `leancorpus.store.sync.bytes`, `leancorpus.store.sync.files`, `leancorpus.vector.search.exact_scans`, `leancorpus.vector.search.exact_scanned_vectors`, `leancorpus.vector.search.retired_hnsw_exact_scans`, `leancorpus.vector.search.routes`, `leancorpus.vector.graph.wasted_evaluations`, `leancorpus.vector.graph.wasted_duration`, `leancorpus.vector.graph.builds_skipped`, `leancorpus.hnsw.search.duration`, `leancorpus.hnsw.search.nodes_visited`, `leancorpus.hnsw.search.scanned_vectors`, `leancorpus.hnsw.search.exhaustive_fallbacks`, `leancorpus.hnsw.search.selective_filter_scans`, `leancorpus.hnsw.search.selective_filter_vectors_scanned`, `leancorpus.hnsw.build.duration`, `leancorpus.hnsw.build.nodes`, `leancorpus.index.recovery.commit_rejections`, `leancorpus.index.recovery.fallbacks`, `leancorpus.index.recovery.refusals`, `leancorpus.index.file_check.files`, and the Store and commit instruments listed in [Store and commit diagnostics](07-store-and-commit-diagnostics.md#metrics).

The `index.recovery` counters report commits that recovery rejected (tag
`reason`: `missing_file`, `invalid_data`, `mapping_failed`, `access_denied` or
`io_error`), recoveries that selected an older commit, and recoveries that
refused to open the index (tag `outcome`: `corrupt`, `mapping_failed`,
`access_denied` or `io_error`).

`leancorpus.index.file_check.files` counts files the background check examined
(tag `outcome`: `valid`, `damaged` or `unreadable`).
Paths, file names and messages appear only on the trace events.

The `store.sync` instruments time and count the data files each durable commit
synchronises. The commit phase, durability fan-out, persistence and compound
packing instruments are described in
[Store and commit diagnostics](07-store-and-commit-diagnostics.md). The
vector counters report intentional exact scans. The retired-HNSW counter
identifies exact scans where a historical `.hnsw` graph was present and ignored.
`leancorpus.vector.search.routes` counts Float32 vector query segments by the
`route` tag; every route except `Graph` is an exact scan. The
`vector.graph` instruments report traversals discarded for an exact fallback
and flushes or merges that wrote a field without its requested graph (tag
`reason`). The `hnsw` instruments record traversals and builds of the opt-in
Float32 vector graph (`.vgr`, ADR052) as well as historical BBQ query
execution.

## Wire it up

```csharp
using Rowles.LeanCorpus.Diagnostics;

var collector = new MeterMetricsCollector();
var writerConfig   = new IndexWriterConfig   { Metrics = collector };
var searcherConfig = new IndexSearcherConfig { Metrics = collector };
```

In hosted apps, pass the DI-managed `IMeterFactory` into `MeterMetricsCollector`.

## OTLP export

```csharp
builder.Services
    .AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("MySearchApp"))
    .WithTracing(t => t
        .AddSource(Rowles.LeanCorpus.Diagnostics.LeanCorpusTelemetry.ActivitySourceName)
        .AddOtlpExporter())
    .WithMetrics(m => m
        .AddMeter(Rowles.LeanCorpus.Diagnostics.LeanCorpusTelemetry.MeterName)
        .AddOtlpExporter());
```

```powershell
$env:OTEL_EXPORTER_OTLP_ENDPOINT = "http://localhost:4317"
$env:OTEL_EXPORTER_OTLP_PROTOCOL = "grpc"
```

## Structured logs

LeanCorpus doesn't log directly. Export your app logs alongside:

```csharp
builder.Logging.AddOpenTelemetry(logging =>
{
    logging.IncludeFormattedMessage = true;
    logging.AddOtlpExporter();
});
```

Use message templates for structured attributes:

```csharp
logger.LogInformation("Search {QueryType} returned {HitCount} hits", queryType, hits);
```

## Aspire

Aspire Runner defaults to HTTPS for OTLP. If your app uses `http://localhost:4317`, start the dashboard with `aspire-dashboard -s false`.

Use the snippets above in the application that owns your index and searcher.
The OpenTelemetry tests exercise the library activity and meter names without a
separate demonstration application.

## See also

- [Aspire dashboard](05-aspire-dashboard.md)
- <xref:Rowles.LeanCorpus.Diagnostics.MeterMetricsCollector>
