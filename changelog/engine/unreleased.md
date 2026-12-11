# LeanCorpus: unreleased

## Added

- `LeanCorpusIndexHandle` opens one index directory with a writer or read-only, runs work inside `LeanCorpusIndexOperation` leases, hands out searcher leases and closes only after both are released. `LeanCorpusIndexCreation` chooses between opening an existing index, creating one with an empty first commit, either, or opening an existing directory as it is without writing. ([816003c00](https://github.com/jordansrowles/LeanCorpus/commit/816003c00f9cac093af1cc451ba7a17101fb3767))
- `LeanCorpusIndexHandle.OpenInspector` inspects the handle's current snapshot and keeps the index open until the inspector is disposed. ([816003c00](https://github.com/jordansrowles/LeanCorpus/commit/816003c00f9cac093af1cc451ba7a17101fb3767))
- `LeanCorpusConfigurationProfile` gives each index its own settings: an immutable, validated set of defaults that creates fresh writer, searcher, searcher manager, query and JSON mapping configurations without changing process-wide `LeanCorpusDefaults`. ([816003c00](https://github.com/jordansrowles/LeanCorpus/commit/816003c00f9cac093af1cc451ba7a17101fb3767))
- `Validate()` is public on `IndexWriterConfig`, `IndexSearcherConfig`, `SearcherManagerConfig` and `JsonMappingOptions`. ([816003c00](https://github.com/jordansrowles/LeanCorpus/commit/816003c00f9cac093af1cc451ba7a17101fb3767))
- `QueryParseException.IsLimitExceeded` reports whether a query was refused for exceeding a `QueryParserOptions` budget rather than for invalid syntax, so callers no longer need to read the message. ([407c53c55](https://github.com/jordansrowles/LeanCorpus/commit/407c53c55a697c430bd8e67519b4233a4412541b))
- `IndexOutput.WriteVarInt64` and `IndexInput.ReadVarInt64` write and read non-negative 64-bit LEB128 integers of up to 10 bytes, rejecting negative values and overlong or overflowing input. ([3dbe9d312](https://github.com/jordansrowles/LeanCorpus/commit/3dbe9d312000a1357512a700e6bdbbbc9b8edd77))

## Changed

- The writer produces postings version 5, which makes `.pos` files about 39% smaller: a term with one document is stored inline in its term record, term records and skip entries are variable-length, documents-only terms store no frequencies, and positions carry no per-document count when it equals the frequency. Versions 1 to 4 stay readable for search, but `IndexWriter` refuses a 4.x index until `IndexCodecMigrator` has rewritten its postings to version 5, which preserves every posting and score exactly. 4.x cannot open an index written or migrated by 5.0. ([3dbe9d312](https://github.com/jordansrowles/LeanCorpus/commit/3dbe9d312000a1357512a700e6bdbbbc9b8edd77))

## Fixed

- Merges, `ForceMerge` and `AddIndexes` write stored fields with the writer's `CompressionPolicy` and `StoredFieldBlockSize`; they always wrote `Deflate` with 16-document blocks, so an index configured for `Lz4`, `Zstandard`, `Brotli` or `None` lost that policy at its first merge. ([9809d2eb2](https://github.com/jordansrowles/LeanCorpus/commit/9809d2eb2904b890b566a4951138e59028c99073))
- Merging no longer misaligns positions when a source term has no positions, and payloads are read with the source segment's own payload flag. ([3dbe9d312](https://github.com/jordansrowles/LeanCorpus/commit/3dbe9d312000a1357512a700e6bdbbbc9b8edd77))
- Block postings decode every document of a term with more than 524,288 documents; skip entries past the 4,096th were treated as tail data. ([3dbe9d312](https://github.com/jordansrowles/LeanCorpus/commit/3dbe9d312000a1357512a700e6bdbbbc9b8edd77))
- When `LeanCorpusIndexHandle` creates an index and its first commit fails, it removes only the files it recorded while holding the writer lock, and only if it can take the lock again and finds them unchanged; a writer that took the lock in between keeps its directory. ([d26c9b447](https://github.com/jordansrowles/LeanCorpus/commit/d26c9b447a5e6879345b417a4dcaa761900cdb30))
- When two callers create the same index directory at once and the loser's open fails, `LeanCorpusIndexHandle` no longer deletes the directory the winner created and committed; it removes the directory only when it holds no commit. ([9fe24c7cd](https://github.com/jordansrowles/LeanCorpus/commit/9fe24c7cd662bfc32b3122297771b03caa9065ef))
