# LeanCorpus: unreleased

## Added

- `LeanCorpusIndexHandle` opens one index directory with a writer or read-only, runs work inside `LeanCorpusIndexOperation` leases, hands out searcher leases and closes only after both are released. `LeanCorpusIndexCreation` chooses between opening an existing index, creating one with an empty first commit, either, or opening an existing directory as it is without writing. ([816003c00](https://github.com/jordansrowles/LeanCorpus/commit/816003c00f9cac093af1cc451ba7a17101fb3767))
- `LeanCorpusIndexHandle.OpenInspector` inspects the handle's current snapshot and keeps the index open until the inspector is disposed. ([816003c00](https://github.com/jordansrowles/LeanCorpus/commit/816003c00f9cac093af1cc451ba7a17101fb3767))
- `LeanCorpusConfigurationProfile` gives each index its own settings: an immutable, validated set of defaults that creates fresh writer, searcher, searcher manager, query and JSON mapping configurations without changing process-wide `LeanCorpusDefaults`. ([816003c00](https://github.com/jordansrowles/LeanCorpus/commit/816003c00f9cac093af1cc451ba7a17101fb3767))
- `Validate()` is public on `IndexWriterConfig`, `IndexSearcherConfig`, `SearcherManagerConfig` and `JsonMappingOptions`. ([816003c00](https://github.com/jordansrowles/LeanCorpus/commit/816003c00f9cac093af1cc451ba7a17101fb3767))
