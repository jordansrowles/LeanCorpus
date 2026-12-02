# LeanCorpus 5.0.0 (unreleased)

## Added

- Optional language-pack registration and lexicon-bound analysis identities, with Chinese word-graph segmentation, Japanese and Korean lattice dictionaries, Thai, Lao, Burmese and Khmer segmentation, and a deterministic MeCab compiler. The shared analysis API adds `LanguageLexicon` and `AnalyserFactory.CreateWithLexicon`; existing pipelines and identities remain unchanged until a lexicon is selected.

- Recovery telemetry: a `leancorpus.index.recovery` activity with an `index.recovery.commit_rejected` event per rejected commit, and `leancorpus.index.recovery.commit_rejections`, `leancorpus.index.recovery.fallbacks` and `leancorpus.index.recovery.refusals` counters with bounded `reason` and `outcome` tags. ([2ac8d0db4](https://github.com/jordansrowles/LeanCorpus/commit/2ac8d0db4f821549d94870f793c885acba8c5b93))

- `IndexWriter.LastCommitDiagnostics` reports the most recent commit, prepared commit, compaction or forced merge as phases in protocol order, with durability candidates kept separate from persistence requests (files and bytes), pre- and post-publication directory barrier results including unsupported volumes, compound packing during and before the operation, the reopen durability baseline, and process-wide retry deltas. A failed operation keeps the evidence of the phases it completed and names the phase that failed. ([dfd624fa7](https://github.com/jordansrowles/LeanCorpus/commit/dfd624fa7bfbaa26734eb2e22ce65f1594a9a971))
- Store and commit metrics on the `Rowles.LeanCorpus` meter: `leancorpus.index.commit.phase.duration`, `leancorpus.index.commit.operations`, `leancorpus.store.durability.candidate_files`, `leancorpus.store.durability.candidate_bytes`, `leancorpus.store.persistence.requests`, `leancorpus.store.persistence.duration`, `leancorpus.store.durability.baselines`, `leancorpus.store.durability.baseline_files` and the `leancorpus.store.compound.*` packing instruments, all with bounded tags. The `leancorpus.index.commit` activity gains durability, compound, store-kind, success and failed-phase tags. ([dfd624fa7](https://github.com/jordansrowles/LeanCorpus/commit/dfd624fa7bfbaa26734eb2e22ce65f1594a9a971))
- Store instruments for logical inputs and shared slices, physical mappings and mapped bytes, drain waits, file leases, deferred and completed deletes, retries by operation, buffered outputs (bytes, buffer flushes, preallocation), and file lifetime registry lock contention, with observable gauges for active leases, pending deletes and tracked files. Registry lock hold time, read sessions and lease acquisitions are recorded only during `FileSystemDiagnostics.BeginDetailedMeasurement()`; `FileSystemDiagnosticsSnapshot` gains `ReadSessionCount` and `LifetimeLeaseAcquisitionCount`. ([f74d5b062](https://github.com/jordansrowles/LeanCorpus/commit/f74d5b062fd1cc2f6920d6630e9edc89cd2af9b2))
- `MMapDirectory.CaptureDiagnostics` and `IndexWriter.CaptureStoreDiagnostics` return a `StoreDiagnosticSnapshot` of open inputs, physical mappings and mapped bytes, shared slices grouped under their compound container, operation and file leases, pending deletes and the directory persistence capability observed by the process, with file names and paths only when requested and a plain-text `Format()`. Capturing does no filesystem work under Store locks. ([32d875e20](https://github.com/jordansrowles/LeanCorpus/commit/32d875e202f9d9a321ee5f54c280cd6180aa9774))
- `IndexWriterConfig.StoreTraceLevel` keeps a bounded Store trace: `Checkpoints` records the public `StoreCheckpoint` boundaries reached by commits, flushes, compound packs and merges, and `Verbose` adds each data file a durable commit persists. The default, `Summary`, keeps only the last commit. ([32d875e20](https://github.com/jordansrowles/LeanCorpus/commit/32d875e202f9d9a321ee5f54c280cd6180aa9774))

## Changed

- Recovery stops with an `IOException` naming the index, commit, file and reason when a segment file opens but cannot be memory-mapped, for example because memory or address space is exhausted. It no longer falls back to an older commit, deletes newer segments as orphans, or reports the index as corrupt in that case. ([2ac8d0db4](https://github.com/jordansrowles/LeanCorpus/commit/2ac8d0db4f821549d94870f793c885acba8c5b93))
- When no commit validates, the corruption message lists each rejected commit's reason (`missing_file`, `invalid_data`, `access_denied` or `io_error`) and file. ([2ac8d0db4](https://github.com/jordansrowles/LeanCorpus/commit/2ac8d0db4f821549d94870f793c885acba8c5b93))
- Activity naming follows one convention (ADR055). The investigation-only `Rowles.LeanCorpus.FileSystem` spans are renamed to `leancorpus.store.*` with `store.bytes`, `store.retry_delay_ms`, `store.durable` and `store.result` tags, the last now using the persistence metric's `success`, `failure`, `unsupported` and `skipped_unsupported` values. On `Rowles.LeanCorpus`, `query.type`, `runtime.id` and `close.duration_ms` become `search.query_type`, `index.runtime.id` and `index.runtime.close_duration_ms`, and the filesystem failure and swallowed-exception events use `filesystem.retry_count`, `filesystem.elapsed_ms` and `operation.context`. ([eb1277b25](https://github.com/jordansrowles/LeanCorpus/commit/eb1277b259e8f21f554a14a9e2aba3adc8592cf8))

## Fixed

- Reject MeCab matrices that exceed the codec section limit before allocation, reject invalid embedded-stream positions, and prevent embedded lexicon reads after disposal.

- Japanese dictionary lookups borrow codec sections while holding the dictionary lifetime lock, avoiding repeated copies of the target maps, entries and connection-cost matrix.

- Merges emit the documented `leancorpus.index.merge` activity and record `leancorpus.index.merge.duration`, `leancorpus.index.merge.segments` and the metrics snapshot's merge totals, none of which were recorded before. ([eb1277b25](https://github.com/jordansrowles/LeanCorpus/commit/eb1277b259e8f21f554a14a9e2aba3adc8592cf8))

## Deprecated

- `ChineseLexicon.Default`: use explicit language-pack or file registration. The legacy fallback remains available and reports its use through `IsFallback` and a trace warning.
