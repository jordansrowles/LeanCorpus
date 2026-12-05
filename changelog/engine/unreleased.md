# LeanCorpus: unreleased

## Added

- `LeanCorpusIndexHandle` opens one index directory with a writer or read-only, runs work inside `LeanCorpusIndexOperation` leases, hands out searcher leases and closes only after both are released. `LeanCorpusIndexCreation` chooses between opening an existing index, creating one with an empty first commit, either, or opening an existing directory as it is without writing.
- `LeanCorpusIndexHandle.OpenInspector` inspects the handle's current snapshot and keeps the index open until the inspector is disposed.
- `LeanCorpusConfigurationProfile` gives each index its own settings: an immutable, validated set of defaults that creates fresh writer, searcher, searcher manager, query and JSON mapping configurations without changing process-wide `LeanCorpusDefaults`.
- `Validate()` is public on `IndexWriterConfig`, `IndexSearcherConfig`, `SearcherManagerConfig` and `JsonMappingOptions`.
- `LeanCorpus.DI` `0.1.0-alpha.1`: Microsoft dependency injection with named indexes (`AddLeanCorpus`, `ILeanCorpusIndexProvider`), indexes defined at run time (`ILeanCorpusIndexFactory`), one shared open index per directory, and every index closed when the service provider is disposed.
- `LeanCorpus.Options` `0.1.0-alpha.1`: binds `LeanCorpus:Defaults` and `LeanCorpus:Indices:{name}` into validated per-index settings with the configuration source generator, so it works with Native AOT. Unknown keys and undeclared index names fail.
