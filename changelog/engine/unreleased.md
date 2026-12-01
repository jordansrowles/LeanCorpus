# LeanCorpus 5.0.0 (unreleased)

## Added

- Recovery telemetry: a `leancorpus.index.recovery` activity with an `index.recovery.commit_rejected` event per rejected commit, and `leancorpus.index.recovery.commit_rejections`, `leancorpus.index.recovery.fallbacks` and `leancorpus.index.recovery.refusals` counters with bounded `reason` and `outcome` tags. ([2ac8d0db4](https://github.com/jordansrowles/LeanCorpus/commit/2ac8d0db4f821549d94870f793c885acba8c5b93))

- `IndexWriter.LastCommitDiagnostics` reports the most recent commit, prepared commit, compaction or forced merge as phases in protocol order, with durability candidates kept separate from persistence requests (files and bytes), pre- and post-publication directory barrier results including unsupported volumes, compound packing during and before the operation, the reopen durability baseline, and process-wide retry deltas. A failed operation keeps the evidence of the phases it completed and names the phase that failed.
- Store and commit metrics on the `Rowles.LeanCorpus` meter: `leancorpus.index.commit.phase.duration`, `leancorpus.index.commit.operations`, `leancorpus.store.durability.candidate_files`, `leancorpus.store.durability.candidate_bytes`, `leancorpus.store.persistence.requests`, `leancorpus.store.persistence.duration`, `leancorpus.store.durability.baselines`, `leancorpus.store.durability.baseline_files` and the `leancorpus.store.compound.*` packing instruments, all with bounded tags. The `leancorpus.index.commit` activity gains durability, compound, store-kind, success and failed-phase tags.

## Changed

- Recovery stops with an `IOException` naming the index, commit, file and reason when a segment file opens but cannot be memory-mapped, for example because memory or address space is exhausted. It no longer falls back to an older commit, deletes newer segments as orphans, or reports the index as corrupt in that case. ([2ac8d0db4](https://github.com/jordansrowles/LeanCorpus/commit/2ac8d0db4f821549d94870f793c885acba8c5b93))
- When no commit validates, the corruption message lists each rejected commit's reason (`missing_file`, `invalid_data`, `access_denied` or `io_error`) and file. ([2ac8d0db4](https://github.com/jordansrowles/LeanCorpus/commit/2ac8d0db4f821549d94870f793c885acba8c5b93))
