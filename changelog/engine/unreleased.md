# LeanCorpus 5.0.0 (unreleased)

## Added

- Recovery telemetry: a `leancorpus.index.recovery` activity with an `index.recovery.commit_rejected` event per rejected commit, and `leancorpus.index.recovery.commit_rejections`, `leancorpus.index.recovery.fallbacks` and `leancorpus.index.recovery.refusals` counters with bounded `reason` and `outcome` tags. ([2ac8d0db4](https://github.com/jordansrowles/LeanCorpus/commit/2ac8d0db4f821549d94870f793c885acba8c5b93))

## Changed

- Recovery stops with an `IOException` naming the index, commit, file and reason when a segment file opens but cannot be memory-mapped, for example because memory or address space is exhausted. It no longer falls back to an older commit, deletes newer segments as orphans, or reports the index as corrupt in that case. ([2ac8d0db4](https://github.com/jordansrowles/LeanCorpus/commit/2ac8d0db4f821549d94870f793c885acba8c5b93))
- When no commit validates, the corruption message lists each rejected commit's reason (`missing_file`, `invalid_data`, `access_denied` or `io_error`) and file. ([2ac8d0db4](https://github.com/jordansrowles/LeanCorpus/commit/2ac8d0db4f821549d94870f793c885acba8c5b93))
