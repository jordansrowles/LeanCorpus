# Activity inventory

Every span LeanCorpus starts, which source it belongs to and the tags it carries. An architecture test
fails if a span is added without an entry here, if an entry names a span that no longer exists, or if
a span name, tag key or event name breaks the conventions below. Instruments are listed separately in
the [instrument inventory](08-instrument-inventory.md).

## Sources

| Source | Level | Use it for |
|---|---|---|
| `Rowles.LeanCorpus` | Operational | Normal OpenTelemetry tracing. One span per search, flush, merge, commit, recovery or maintenance operation; never one per file, read or document. |
| `Rowles.LeanCorpus.FileSystem` | Investigation | Explaining Store behaviour during a bounded investigation. One span per physical file or directory operation, mapping and retry, so a busy index produces a large volume. Do not subscribe to it in production. |

The `Rowles.LeanCorpus` meter is operational: every instrument on it is safe to export. Detailed
measurement (`FileSystemDiagnostics.BeginDetailedMeasurement()`), the `Checkpoints` and `Verbose`
[Store trace](07-store-and-commit-diagnostics.md#store-trace) levels, Store snapshots and benchmark
Store evidence are investigation tools, read by code rather than exported.

## Conventions

- **Span names** are `leancorpus.<area>.<operation>`: lower case, dot separated, with `search`, `index`
  or `store` as the area. The search span itself is `leancorpus.search`. Every span on the investigation source starts with `leancorpus.store.`.
- **Tag keys** are lower case and dot separated, and start with a namespace: `search`, `index`,
  `store`, `packed_bkd`, `filesystem` or `operation`, or the OpenTelemetry `exception` namespace.
  `operation.succeeded` is the shared outcome tag for maintenance operations, on both their spans and
  their instruments.
- **Event names** follow the same namespaces: `index.recovery.commit_rejected`,
  `filesystem.operation.failed` and `exception.swallowed`.
- **Span tags may identify things.** Segment IDs, generations, file names and paths appear on spans
  and events, because a trace is a record of one operation. They never appear as metric tags; see the
  instrument inventory's tag vocabulary.
- **Outcomes** are recorded on the span that owns them: `index.commit.succeeded` and
  `index.commit.failed_phase` for commits, `index.merge.succeeded` for merges, `index.recovery.outcome`
  for recovery and `operation.succeeded` for maintenance operations.

## Sampling

LeanCorpus never samples by itself. Every span is started through `ActivitySource.StartActivity`, so
the listener's sampler decides: with no listener, or a sampler that declines, nothing is allocated, and
child spans follow their parent's decision. Head-based sampling configured in the application's tracer
provider therefore applies to LeanCorpus unchanged.

Metrics are never sampled. Each instrument records every event while a listener enables it, and its
cost is governed by its [level](08-instrument-inventory.md#levels). The Store trace and Store snapshots
are bounded rather than sampled: the trace is a fixed-size ring that counts what it drops.

For the investigation source, restrict sampling to the trace under investigation, as the backup and
restore measurement harness does, rather than sampling a percentage of all traffic.

## Operational spans

| Span | Tags | Recorded at |
|---|---|---|
<!-- telemetry: Operational spans -->

## Investigation spans

Spans marked *instant* have no meaningful duration: they mark that something happened and carry
`store.bytes`, which is zero except on `leancorpus.store.file.written`. Retries carry
`store.retry_delay_ms`.

| Span | Tags | Recorded at |
|---|---|---|
<!-- telemetry: Investigation spans -->

## Events

| Event | Source | Tags |
|---|---|---|
| `index.recovery.commit_rejected` | `leancorpus.index.recovery` | `index.commit_generation`, `index.recovery.reason`, `index.file_name`, `exception.type`, `exception.message` |
| `index.file_damaged` | `leancorpus.index.file_check` | `index.segment_id`, `index.file_name`, `exception.message` |
| `filesystem.operation.failed` | The current span | `filesystem.operation`, `filesystem.path`, `filesystem.destination_path`, `exception.type`, `exception.hresult`, `filesystem.retry_count`, `filesystem.elapsed_ms` |
| `exception.swallowed` | The current span | `exception.type`, `exception.message`, `operation.context` |

## Community Server and Orchard

Subscribe to `Rowles.LeanCorpus.Server` for request spans named `leancorpus.server.request.<operation>`.
Probe and telemetry reads remain excluded. For Orchard ownership and shared close spans, add
`Rowles.LeanCorpus.OrchardCore.Search` to the host's activity sources. These spans moved off the engine source.
