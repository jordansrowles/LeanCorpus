# Instrument inventory

Every instrument LeanCorpus publishes on the `Rowles.LeanCorpus` meter, with where it is recorded and
what it costs. An architecture test fails if an instrument is added without an entry here, or if an
entry names an instrument that no longer exists.

## Levels

| Level | Meaning |
|---|---|
| Collector | Recorded only when `IndexWriterConfig.Metrics` or `IndexSearcherConfig.Metrics` is a `MeterMetricsCollector`. |
| Always | Recorded by LeanCorpus itself whenever a listener has enabled the instrument. With no listener the recording point is a single enabled check. |
| Detailed | Recorded only inside `FileSystemDiagnostics.BeginDetailedMeasurement()`, because the measurement itself has a cost on a busy path. |
| Gauge | Observable: computed only when a listener collects, so it costs nothing between collections. |

`.active` up-down counters count changes from the moment a listener enables them. A listener that
attaches while inputs or outputs are open starts from zero; use the [Store snapshot](07-store-and-commit-diagnostics.md)
for exact current values.

## Tag vocabulary

Tags take only these values. Paths, file names, segment IDs, generations, exception messages and
machine identity are never tags.

| Tag | Values |
|---|---|
| `phase` | `flush`, `apply_deletes`, `merge`, `metadata_preparation`, `durability_selection`, `data_file_persistence`, `pre_publication_directory_persistence`, `marker_write`, `marker_persistence`, `publication`, `post_publication_directory_persistence`, `cleanup` |
| `operation` (commit) | `commit`, `prepare_commit`, `publish_prepared_commit`, `compact`, `force_merge` |
| `operation` (retry) | `open`, `delete`, `move`, `copy`, `move_directory`, `delete_directory`, `sync` |
| `result` (persistence) | `success`, `failure`, `unsupported`, `skipped_unsupported` |
| `result` (delete) | `deleted`, `missing`, `failure` |
| `result` (commit) | `success`, `failure` |
| `target` | `file`, `directory` |
| `origin` | `flush`, `merge`, `migration` |
| `kind` | `mapped`, `shared_slice` |
| `durable` | `true`, `false` |
| `route`, `reason`, `outcome` | Fixed vector route, graph skip, recovery reason and recovery outcome names; see [OpenTelemetry](04-opentelemetry.md). |
| `operation.succeeded` and the `index.migration.*`, `index.backup.*`, `index.restore.*` flags | `true`, `false` |

## Search and cache

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
<!-- telemetry: Search and cache -->

## Vector search

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
<!-- telemetry: Vector search -->

## Indexing

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
<!-- telemetry: Indexing -->

## Commit

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
<!-- telemetry: Commit -->

## Persistence

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
<!-- telemetry: Persistence -->

## Compound files

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
<!-- telemetry: Compound files -->

## Inputs and mappings

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
<!-- telemetry: Inputs and mappings -->

Bytes read are not counted. Reads are pointer reads from a mapping, and counting them would add work
to every primitive read; `mapped_bytes.active` reports the mapped footprint instead. Detailed
measurement adds `ReadSessionCount` and `LifetimeLeaseAcquisitionCount` to
`FileSystemDiagnostics.GetSnapshot()`, so you can check whether decoders use scoped read sessions.

## Lifetime and deletion

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
<!-- telemetry: Lifetime and deletion -->

## Outputs

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
<!-- telemetry: Outputs -->

Preallocation utilisation is `preallocated_written_bytes / preallocated_bytes`.

## Retries

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
<!-- telemetry: Retries -->

## Recovery and maintenance

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
<!-- telemetry: Recovery and maintenance -->

`leancorpus.index.position_contract.legacy_segments` keeps its count but drops the unbounded metric tag `index.legacy_segment_count` in 5.0. Remove filters on this dimension.

## Community Server

These development instruments use `Rowles.LeanCorpus.Server` and `Rowles.LeanCorpus.Server.Security`.
The private `leancorpus.server.search.duration_by_index` projection stays in bounded session history.

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
<!-- telemetry: Community Server -->

## See also

- [Store and commit diagnostics](07-store-and-commit-diagnostics.md)
- [OpenTelemetry](04-opentelemetry.md)
