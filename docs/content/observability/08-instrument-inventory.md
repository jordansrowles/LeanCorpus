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
| `leancorpus.search.duration` | Histogram | ms | | Collector | Each search | One record per query |
| `leancorpus.search.count` | Counter | `{query}` | | Collector | Each search | One add per query |
| `leancorpus.cache.hits` | Counter | `{hit}` | | Collector | Query cache hit | One add per lookup |
| `leancorpus.cache.misses` | Counter | `{miss}` | | Collector | Query cache miss | One add per lookup |

## Vector search

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
| `leancorpus.hnsw.search.duration` | Histogram | ms | | Collector | Each graph traversal | Per traversal |
| `leancorpus.hnsw.search.nodes_visited` | Histogram | `{node}` | | Collector | Each graph traversal | Per traversal |
| `leancorpus.hnsw.search.scanned_vectors` | Histogram | `{vector}` | | Collector | Underfill exhaustive scan | Per scan |
| `leancorpus.hnsw.search.exhaustive_fallbacks` | Counter | `{query}` | | Collector | Underfill exhaustive scan | Per scan |
| `leancorpus.hnsw.search.selective_filter_scans` | Counter | `{query}` | | Collector | Selective filter exact scan | Per scan |
| `leancorpus.hnsw.search.selective_filter_vectors_scanned` | Histogram | `{vector}` | | Collector | Selective filter exact scan | Per scan |
| `leancorpus.vector.search.exact_scans` | Counter | `{query}` | | Collector | Intentional exact scan | Per scan |
| `leancorpus.vector.search.exact_scanned_vectors` | Histogram | `{vector}` | | Collector | Intentional exact scan | Per scan |
| `leancorpus.vector.search.retired_hnsw_exact_scans` | Counter | `{query}` | | Collector | Exact scan ignoring a retired graph | Per scan |
| `leancorpus.vector.search.routes` | Counter | `{segment}` | `route` | Collector | Each segment of a vector query | Per segment |
| `leancorpus.vector.graph.wasted_evaluations` | Counter | `{evaluation}` | | Collector | Traversal discarded for exact fallback | Per discarded traversal |
| `leancorpus.vector.graph.wasted_duration` | Histogram | ms | | Collector | Traversal discarded for exact fallback | Per discarded traversal |
| `leancorpus.vector.graph.builds_skipped` | Counter | `{field}` | `reason` | Collector | Flush or merge without the requested graph | Per field |
| `leancorpus.hnsw.build.duration` | Histogram | ms | | Collector | Each graph build | Per build |
| `leancorpus.hnsw.build.nodes` | Histogram | `{node}` | | Collector | Each graph build | Per build |

## Indexing

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
| `leancorpus.index.flush.duration` | Histogram | ms | | Collector | Each segment flush | Per flush |
| `leancorpus.index.merge.duration` | Histogram | ms | | Collector | Each merge | Per merge |
| `leancorpus.index.merge.segments` | Counter | `{segment}` | | Collector | Each merge | Per merge |
| `leancorpus.index.commit.duration` | Histogram | ms | | Collector | Each `Commit` | Per commit |
| `leancorpus.store.sync.duration` | Histogram | ms | | Collector | Each durable commit's data-file synchronisation | Per commit |
| `leancorpus.store.sync.bytes` | Counter | By | | Collector | Each durable commit's data-file synchronisation | Per commit |
| `leancorpus.store.sync.files` | Counter | `{file}` | | Collector | Each durable commit's data-file synchronisation | Per commit |

## Commit

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
| `leancorpus.index.commit.phase.duration` | Histogram | ms | `phase`, `durable` | Always | End of each commit-publishing operation, once per phase that ran | Up to 12 records per commit |
| `leancorpus.index.commit.operations` | Counter | `{operation}` | `operation`, `result` | Always | End of each commit-publishing operation | Per commit |
| `leancorpus.store.durability.candidate_files` | Counter | `{file}` | | Always | Durable commit selection | Per commit |
| `leancorpus.store.durability.candidate_bytes` | Counter | By | | Always | Durable commit selection | Per commit |
| `leancorpus.store.durability.baselines` | Counter | `{baseline}` | | Always | Opening a commit this process has not made durable | Per writer open |
| `leancorpus.store.durability.baseline_files` | Counter | `{file}` | | Always | Opening a commit this process has not made durable | Per writer open |

## Persistence

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
| `leancorpus.store.persistence.requests` | Counter | `{request}` | `target`, `result` | Always | Each physical file or directory flush, for commits, markers and backups | Per flush |
| `leancorpus.store.persistence.duration` | Histogram | ms | `target`, `result` | Always | Each physical file or directory flush | Per flush |

## Compound files

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
| `leancorpus.store.compound.packs` | Counter | `{pack}` | `origin` | Always | Each completed pack | Per pack |
| `leancorpus.store.compound.members` | Counter | `{file}` | `origin` | Always | Each completed pack | Per pack |
| `leancorpus.store.compound.input_bytes` | Counter | By | `origin` | Always | Each completed pack | Per pack |
| `leancorpus.store.compound.output_bytes` | Counter | By | `origin` | Always | Each completed pack | Per pack |
| `leancorpus.store.compound.pack.duration` | Histogram | ms | `origin` | Always | Each completed pack | Per pack |

## Inputs and mappings

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
| `leancorpus.store.inputs.opened` | Counter | `{input}` | `kind` | Always | Each `IndexInput` and shared slice created | Per input, never per read |
| `leancorpus.store.inputs.active` | UpDownCounter | `{input}` | `kind` | Always | Input created and released | Per input |
| `leancorpus.store.mappings.created` | Counter | `{mapping}` | | Always | Each physical mapping and its single view | Per mapping |
| `leancorpus.store.mappings.active` | UpDownCounter | `{mapping}` | | Always | Mapping created and view released | Per mapping |
| `leancorpus.store.mapped_bytes.active` | UpDownCounter | By | | Always | Mapping created and view released | Per mapping |
| `leancorpus.store.mapping.duration` | Histogram | ms | | Always | Each physical mapping | Per mapping |
| `leancorpus.store.drain.waits` | Counter | `{wait}` | | Always | A disposal that waited for active operations | Only when a wait happened |
| `leancorpus.store.drain.wait.duration` | Histogram | ms | | Always | A disposal that waited for active operations | Only when a wait happened |

Bytes read are not counted. Reads are pointer reads from a mapping, and counting them would add work
to every primitive read; `mapped_bytes.active` reports the mapped footprint instead. Detailed
measurement adds `ReadSessionCount` and `LifetimeLeaseAcquisitionCount` to
`FileSystemDiagnostics.GetSnapshot()`, so you can check whether decoders use scoped read sessions.

## Lifetime and deletion

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
| `leancorpus.store.file_leases.acquired` | Counter | `{lease}` | | Always | Each file lease, by inputs and searcher snapshots | Per lease |
| `leancorpus.store.file_leases.active` | ObservableGauge | `{lease}` | | Gauge | On collection, across registered directories | Per collection |
| `leancorpus.store.deletes.pending` | ObservableGauge | `{file}` | | Gauge | On collection | Per collection |
| `leancorpus.store.lifetime_registry.files` | ObservableGauge | `{file}` | | Gauge | On collection | Per collection |
| `leancorpus.store.lifetime_registry.directories` | ObservableGauge | `{directory}` | | Gauge | On collection | Per collection |
| `leancorpus.store.lifetime_registry.lock.contentions` | Counter | `{acquisition}` | | Always | A registry lock acquisition that had to wait | Only when contended |
| `leancorpus.store.lifetime_registry.lock.wait.duration` | Histogram | ms | | Always | A registry lock acquisition that had to wait | Only when contended |
| `leancorpus.store.lifetime_registry.lock.hold.duration` | Histogram | ms | | Detailed | Each registry lock release | Two timestamps per acquisition |
| `leancorpus.store.deletes` | Counter | `{file}` | `result` | Always | Each physical file delete | Per delete |
| `leancorpus.store.delete.duration` | Histogram | ms | `result` | Always | Each physical file delete, including retries | Per delete |
| `leancorpus.store.deletes.deferred` | Counter | `{file}` | | Always | A delete deferred until the last lease is released | Per deferral |

## Outputs

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
| `leancorpus.store.outputs.opened` | Counter | `{output}` | | Always | Each `IndexOutput` created | Per output |
| `leancorpus.store.outputs.active` | UpDownCounter | `{output}` | | Always | Output created and closed | Per output |
| `leancorpus.store.output.bytes` | Counter | By | | Always | Output close | One length query per close, only with a listener |
| `leancorpus.store.output.buffer_flushes` | Counter | `{flush}` | | Always | Output close, totalled per output | Two timestamps per 64 KiB buffer |
| `leancorpus.store.output.buffer_flush.duration` | Histogram | ms | | Always | Output close, totalled per output | Per output |
| `leancorpus.store.output.preallocated_bytes` | Counter | By | | Always | Close of an output that requested preallocation | Per output |
| `leancorpus.store.output.preallocated_written_bytes` | Counter | By | | Always | Close of an output that requested preallocation | Per output |

Preallocation utilisation is `preallocated_written_bytes / preallocated_bytes`.

## Retries

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
| `leancorpus.store.retries` | Counter | `{retry}` | `operation` | Always | Each retry after a classified transient failure | Only when a retry happens |
| `leancorpus.store.retry.delay` | Counter | ms | `operation` | Always | Each retry | Only when a retry happens |

## Recovery and maintenance

| Instrument | Kind | Unit | Tags | Level | Recorded at | Cost |
|---|---|---|---|---|---|---|
| `leancorpus.index.recovery.commit_rejections` | Counter | `{commit}` | `reason` | Always | Each commit recovery rejects | Per rejection |
| `leancorpus.index.recovery.fallbacks` | Counter | `{operation}` | | Always | Recovery selecting an older commit | Per recovery |
| `leancorpus.index.recovery.refusals` | Counter | `{operation}` | `outcome` | Always | Recovery refusing to open | Per recovery |
| `leancorpus.index.position_contract.legacy_segments` | Counter | `{segment}` | `index.legacy_segment_count` | Always | Format inspection finding legacy segments | Per inspection |
| `leancorpus.index.format.inspect.count` | Counter | `{operation}` | `operation.succeeded` | Always | Each format inspection | Per operation |
| `leancorpus.index.format.inspect.duration` | Histogram | ms | `operation.succeeded` | Always | Each format inspection | Per operation |
| `leancorpus.index.codec_migration.plan.count` | Counter | `{operation}` | `operation.succeeded` | Always | Each migration plan | Per operation |
| `leancorpus.index.codec_migration.plan.duration` | Histogram | ms | `operation.succeeded` | Always | Each migration plan | Per operation |
| `leancorpus.index.codec_migration.migrate.count` | Counter | `{operation}` | `operation.succeeded`, `index.migration.dry_run`, `index.migration.uses_staging` | Always | Each migration | Per operation |
| `leancorpus.index.codec_migration.migrate.duration` | Histogram | ms | as above | Always | Each migration | Per operation |
| `leancorpus.index.backup.manifest.count` | Counter | `{operation}` | `operation.succeeded`, `index.backup.include_commit_stats` | Always | Each backup manifest | Per operation |
| `leancorpus.index.backup.manifest.duration` | Histogram | ms | as above | Always | Each backup manifest | Per operation |
| `leancorpus.index.backup.copy.count` | Counter | `{operation}` | `operation.succeeded`, `index.backup.overwrite` | Always | Each backup copy | Per operation |
| `leancorpus.index.backup.copy.duration` | Histogram | ms | as above | Always | Each backup copy | Per operation |
| `leancorpus.index.backup.validate.count` | Counter | `{operation}` | `operation.succeeded` | Always | Each backup validation | Per operation |
| `leancorpus.index.backup.validate.duration` | Histogram | ms | `operation.succeeded` | Always | Each backup validation | Per operation |
| `leancorpus.index.backup.restore.count` | Counter | `{operation}` | `operation.succeeded`, `index.restore.validate_after_restore`, `index.restore.restore_commit_stats`, `index.restore.overwrite` | Always | Each restore | Per operation |
| `leancorpus.index.backup.restore.duration` | Histogram | ms | as above | Always | Each restore | Per operation |

`leancorpus.index.position_contract.legacy_segments` predates this inventory and tags its own segment
count, which is not a bounded value. It is recorded once per format inspection and is kept unchanged
for compatibility.

## See also

- [Store and commit diagnostics](07-store-and-commit-diagnostics.md)
- [OpenTelemetry](04-opentelemetry.md)
