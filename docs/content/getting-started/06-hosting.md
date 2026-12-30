# Index handles, dependency injection and options

`LeanCorpusIndexHandle` owns one index directory: its writer, its searchers and
a close that waits for work in progress. `LeanCorpus.DI` registers handles with
Microsoft dependency injection, and `LeanCorpus.Options` binds their settings
from configuration. Both packages are optional and Native AOT compatible, and
each has its own release notes: [LeanCorpus.DI](<../changelog/di/1.0.0-preview.1 - 2026-12-18.md>)
and [LeanCorpus.Options](<../changelog/options/1.0.0-preview.1 - 2026-12-18.md>).

The preview packages target .NET 10 and .NET 11 and require LeanCorpus 4.2.0 or later.
Install either package independently, or both to configure named indexes through DI.

```sh
dotnet add package LeanCorpus.DI --version 1.0.0-preview.2
dotnet add package LeanCorpus.Options --version 1.0.0-preview.2
dotnet add package LeanCorpus --version 4.4.0
```

Reference LeanCorpus directly as shown to get the latest fixes.

## Opening an index

```csharp
await using LeanCorpusIndexHandle index = LeanCorpusIndexHandle.Open("data/products", new()
{
    Creation = LeanCorpusIndexCreation.OpenOrCreate,
});

using (LeanCorpusIndexOperation operation = index.EnterOperation())
{
    operation.Writer.AddDocument(document);
    operation.Commit(refresh: true);
}

using SearcherLease lease = index.AcquireSearcher();
TopDocs hits = lease.Searcher.Search(query, 10);
```

| `Creation` | Behaviour |
|---|---|
| `OpenExisting` (default) | The directory must contain a committed index. |
| `CreateNew` | The directory must not contain one; the handle writes an empty first commit. |
| `OpenOrCreate` | Opens a committed index or creates one. |
| `OpenDirectory` | The directory must exist; an empty directory opens as an empty index and nothing is written until a commit. |

A read-only handle (`Mode = LeanCorpusIndexOpenMode.ReadOnly`) never creates a
writer or storage. `CloseAsync` refuses new work at once, then waits for
operations, searcher leases and inspectors to be released before it releases
the files. `OpenInspector` reads the handle's current snapshot and holds the
index open until it is disposed.

## Settings for one index

`LeanCorpusDefaults.Configure` changes every configuration created afterwards
in the process. To give indexes different settings, use a profile instead:

```csharp
LeanCorpusConfigurationProfile shared = LeanCorpusConfigurationProfile.Create(options =>
    options.IndexWriter.RamBufferSizeMB = 128);
LeanCorpusConfigurationProfile audit = shared.With(options => options.IndexWriter.DurableCommits = true);

IndexWriterConfig writer = audit.CreateWriterConfig();
```

A profile is immutable and validated when it is created. Every configuration it
creates is new, and its factories run again, so nothing is shared between
indexes. `Validate()` on `IndexWriterConfig`, `IndexSearcherConfig`,
`SearcherManagerConfig` and `JsonMappingOptions` applies the same rules to a
configuration built by hand.

## Dependency injection

```csharp
services.AddLeanCorpus(indexes =>
{
    indexes.Add("products", definition =>
    {
        definition.Path = "data/products";
        definition.Creation = LeanCorpusIndexCreation.OpenOrCreate;
        definition.Profile = shared;
        definition.ConfigureWriter(config => config.IndexingConcurrency = 4);
    });
    indexes.Add("audit", definition =>
    {
        definition.Path = "data/audit";
        definition.Mode = LeanCorpusIndexOpenMode.ReadOnly;
    });
});

LeanCorpusIndexReference products = await provider
    .GetRequiredService<ILeanCorpusIndexProvider>()
    .AcquireAsync("products");
```

- Indexes open on first use. Every caller shares one open index per directory.
- A `LeanCorpusIndexReference` gives access to the index but cannot close it.
- `ILeanCorpusIndexFactory` opens and closes indexes defined while the
  application runs. Closing a directory and opening it again waits for the close.
- Two names for one directory, or a second mode for an open directory, are rejected.
- Disposing the service provider closes every index.

### Language packs

Requires LeanCorpus 5.0 and `LeanCorpus.DI` 1.0.0-preview.3. Register the lexicon of each
[language pack](../analysis/01-analysers.md#language-packs) you installed:

```csharp
services.AddLeanCorpusLexicon(JapaneseLexiconPack.LanguageCode, JapaneseLexiconPack.Open, JapaneseLexiconPack.Identity);
```

- The data loads when the language is first used, so registering many languages costs little.
- A `LanguageLexicon` works too, for a dictionary file of your own. The last one registered for a language is used.
- A language has one lexicon for the life of the process. Resolving the index services fails if a different one is
  already in use.

## Options

```json
{
  "LeanCorpus": {
    "Defaults": {
      "Writer": { "RamBufferSizeMB": 128 },
      "SearcherManager": { "RefreshInterval": "00:00:02" }
    },
    "Indices": {
      "products": { "Path": "data/products", "Writer": { "IndexingConcurrency": 4 } },
      "audit": { "Path": "data/audit", "OpenMode": "ReadOnly" }
    }
  }
}
```

```csharp
services.AddLeanCorpusOptions(configuration.GetSection("LeanCorpus"));

ILeanCorpusIndexOptionsCatalogue catalogue = provider.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>();
LeanCorpusIndexOptions products = catalogue.Get("products");
LeanCorpusConfigurationProfile profile = products.CreateProfile();
```

Each index receives `Defaults` with its own section applied. Only plain values
bind: analysers, similarities, codecs and policies come from the code-owned
profile passed to `CreateProfile`. Unknown keys, undeclared index names and
out-of-range values fail with their configuration path. `Path` is not allowed
in `Defaults`. A configuration reload changes indexes opened afterwards, never
an index that is already open.

Community Server reads `LeanCorpus:Defaults` the same way for every index it
opens. Its own schema, analysers, sequence tracking and refresh interval still
apply.
