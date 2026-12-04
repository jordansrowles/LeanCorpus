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
| `leancorpus.search` | `search.query_type`, `search.total_hits`, `search.cache_hit`, `search.timeout_ms` | Each search |
| `leancorpus.search.packed_bkd.best_first` | `packed_bkd.field_present`, `packed_bkd.cells_visited`, `packed_bkd.cells_pruned`, `packed_bkd.leaves_visited`, `packed_bkd.leaves_semantically_validated`, `packed_bkd.packed_values_decoded`, `packed_bkd.documents_visited`, `packed_bkd.peak_leaf_scratch`, `packed_bkd.frontier_peak`, `packed_bkd.exact_distance_calculations`, `packed_bkd.filter_candidates_rejected`, `packed_bkd.candidate_heap_updates`, `packed_bkd.candidate_peak` | Each nearest-point traversal of a packed BKD tree |
| `leancorpus.index.flush` | `index.segment_id`, `index.doc_count` | Each segment flush |
| `leancorpus.index.merge` | `index.segment_id`, `index.segments_merged`, `index.doc_count`, `index.merge.succeeded` | Each segment merge, including `AddIndexes` |
| `leancorpus.index.commit` | `index.commit_generation`, `index.segment_count`, `index.commit.durable`, `index.commit.compound`, `store.kind`, `index.commit.succeeded`, `index.commit.failed_phase` | Each commit |
| `leancorpus.index.delete_queue` | | Each queued delete |
| `leancorpus.index.delete_apply` | | Each application of queued deletes |
| `leancorpus.index.recovery` | `index.recovery.outcome`, `index.recovery.cleanup_orphans`, `index.recovery.commit_count`, `index.recovery.rejected_commits`, `index.recovery.fallback`, `index.commit_generation` | Each commit selection when an index opens |
| `leancorpus.index.runtime.close` | `index.runtime.id`, `index.runtime.close_duration_ms` | Each close of a shared physical index runtime |
| `leancorpus.index.format.inspect` | `operation.succeeded`, `index.commit_generation`, `index.segment_count`, `index.orphan_file_count`, `index.issue_count`, `index.legacy_segment_count`, `index.has_unsupported_future_format` | Each format inspection |
| `leancorpus.index.codec_migration.plan` | `operation.succeeded`, `index.segment_count`, `index.migration.action_count`, `index.migration.can_execute`, `index.issue_count` | Each migration plan |
| `leancorpus.index.codec_migration.migrate` | `operation.succeeded`, `index.migration.dry_run`, `index.migration.action_count`, `index.migration.executed_action_count`, `index.migration.succeeded`, `index.migration.uses_staging`, `index.issue_count` | Each migration |
| `leancorpus.index.backup.manifest` | `operation.succeeded`, `index.backup.include_commit_stats`, `index.commit_generation`, `index.backup.file_count`, `index.backup.byte_count` | Each backup manifest |
| `leancorpus.index.backup.copy` | `operation.succeeded`, `index.backup.overwrite`, `index.commit_generation`, `index.backup.file_count`, `index.backup.byte_count` | Each backup copy |
| `leancorpus.index.backup.validate` | `operation.succeeded`, `index.commit_generation`, `index.backup.file_count`, `index.backup.byte_count` | Each backup validation |
| `leancorpus.index.backup.restore` | `operation.succeeded`, `index.restore.file_count`, `index.restore.chain_depth`, `index.restore.validate_after_restore`, `index.restore.restore_commit_stats`, `index.restore.overwrite`, `index.commit_generation`, `index.backup.file_count`, `index.backup.byte_count` | Each restore |
| `leancorpus.index.packed_bkd.build` | `packed_bkd.fields`, `packed_bkd.points`, `packed_bkd.memory_budget_bytes`, `packed_bkd.force_spill`, `packed_bkd.leaves`, `packed_bkd.build_path`, `packed_bkd.build_peak_bytes`, `packed_bkd.output_bytes`, `packed_bkd.outcome` | Each packed BKD build |
| `leancorpus.index.packed_bkd.bounds_scan` | `packed_bkd.build_path`, `packed_bkd.point_count`, `packed_bkd.points_scanned` | Each bounds scan while building a packed BKD tree |
| `leancorpus.index.packed_bkd.intersect` | `packed_bkd.field_present`, `packed_bkd.cells_visited`, `packed_bkd.cells_pruned`, `packed_bkd.leaves_visited`, `packed_bkd.leaves_semantically_validated`, `packed_bkd.packed_values_decoded`, `packed_bkd.documents_visited`, `packed_bkd.peak_leaf_scratch` | Each range intersection of a packed BKD tree |

## Investigation spans

Spans marked *instant* have no meaningful duration: they mark that something happened and carry
`store.bytes`, which is zero except on `leancorpus.store.file.written`. Retries carry
`store.retry_delay_ms`.

| Span | Tags | Recorded at |
|---|---|---|
| `leancorpus.store.file.read_open` | | Each file opened for reading through the retry layer |
| `leancorpus.store.file.flush` | | Each stream flush to disk |
| `leancorpus.store.file.sync` | | Each file synchronisation |
| `leancorpus.store.file.delete` | | Each file delete |
| `leancorpus.store.file.move` | | Each file move |
| `leancorpus.store.file.copy` | | Each file copy |
| `leancorpus.store.file.atomic_write` | `store.durable` | Each atomic file write |
| `leancorpus.store.file.written` | `store.bytes` | Instant: bytes written by a tracked output |
| `leancorpus.store.file.created` | `store.bytes` | Instant: each tracked file creation |
| `leancorpus.store.directory.sync` | `store.result` (`success`, `failure`, `unsupported`, `skipped_unsupported`) | Each directory synchronisation |
| `leancorpus.store.directory.move` | | Each directory move |
| `leancorpus.store.directory.delete` | | Each directory delete |
| `leancorpus.store.retry` | `store.retry_delay_ms` | Each retry after a transient failure |
| `leancorpus.store.backup.file_copy` | `store.bytes` | Each file copied by a backup or restore |
| `leancorpus.store.delete.deferred` | `store.bytes` | Instant: each delete deferred while a file is in use |
| `leancorpus.store.delete.finaliser` | | Each deferred delete completed after a finaliser released the file, in its original trace |
| `leancorpus.store.input.open` | `store.bytes` | Instant: each index input opened |
| `leancorpus.store.input.drain` | | Each wait for in-flight reads before an input closes |
| `leancorpus.store.input.finaliser_release` | | Each input released by its finaliser, in its original trace |
| `leancorpus.store.mmap.open` | | Each physical mapping opened |
| `leancorpus.store.mmap.close` | | Each physical mapping closed |
| `leancorpus.store.mmap.finaliser_close` | | Each physical mapping closed by a finaliser, in its original trace |
| `leancorpus.store.mmap.file` | `store.bytes` | Instant: each memory-mapped file created |
| `leancorpus.store.mmap.view` | `store.bytes` | Instant: each memory-mapped view created |

## Events

| Event | Source | Tags |
|---|---|---|
| `index.recovery.commit_rejected` | `leancorpus.index.recovery` | `index.commit_generation`, `index.recovery.reason`, `index.file_name`, `exception.type`, `exception.message` |
| `filesystem.operation.failed` | The current span | `filesystem.operation`, `filesystem.path`, `filesystem.destination_path`, `exception.type`, `exception.hresult`, `filesystem.retry_count`, `filesystem.elapsed_ms` |
| `exception.swallowed` | The current span | `exception.type`, `exception.message`, `operation.context` |
