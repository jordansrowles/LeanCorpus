# LeanCorpus: unreleased

## Added

- `LeanCorpusIndexHandle` opens one index directory with a writer or read-only, runs work inside `LeanCorpusIndexOperation` leases, hands out searcher leases and closes only after both are released. `LeanCorpusIndexCreation` chooses between opening an existing index, creating one with an empty first commit, either, or opening an existing directory as it is without writing. ([816003c00](https://github.com/jordansrowles/LeanCorpus/commit/816003c00f9cac093af1cc451ba7a17101fb3767))
- `LeanCorpusIndexHandle.OpenInspector` inspects the handle's current snapshot and keeps the index open until the inspector is disposed. ([816003c00](https://github.com/jordansrowles/LeanCorpus/commit/816003c00f9cac093af1cc451ba7a17101fb3767))
- `LeanCorpusConfigurationProfile` gives each index its own settings: an immutable, validated set of defaults that creates fresh writer, searcher, searcher manager, query and JSON mapping configurations without changing process-wide `LeanCorpusDefaults`. ([816003c00](https://github.com/jordansrowles/LeanCorpus/commit/816003c00f9cac093af1cc451ba7a17101fb3767))
- `Validate()` is public on `IndexWriterConfig`, `IndexSearcherConfig`, `SearcherManagerConfig` and `JsonMappingOptions`. ([816003c00](https://github.com/jordansrowles/LeanCorpus/commit/816003c00f9cac093af1cc451ba7a17101fb3767))
- `QueryParseException.IsLimitExceeded` reports whether a query was refused for exceeding a `QueryParserOptions` budget rather than for invalid syntax, so callers no longer need to read the message. ([407c53c55](https://github.com/jordansrowles/LeanCorpus/commit/407c53c55a697c430bd8e67519b4233a4412541b))

## Fixed

- When `LeanCorpusIndexHandle` creates an index and its first commit fails, it removes only the files it recorded while holding the writer lock, and only if it can take the lock again and finds them unchanged; a writer that took the lock in between keeps its directory. ([d26c9b447](https://github.com/jordansrowles/LeanCorpus/commit/d26c9b447a5e6879345b417a4dcaa761900cdb30))
- When two callers create the same index directory at once and the loser's open fails, `LeanCorpusIndexHandle` no longer deletes the directory the winner created and committed; it removes the directory only when it holds no commit. ([9fe24c7cd](https://github.com/jordansrowles/LeanCorpus/commit/9fe24c7cd662bfc32b3122297771b03caa9065ef))
