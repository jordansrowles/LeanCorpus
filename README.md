# LeanCorpus Monorepo

[![Build](https://github.com/jordansrowles/LeanCorpus/actions/workflows/build.yml/badge.svg)](https://github.com/jordansrowles/LeanCorpus/actions/workflows/build.yml) [![LeanCorpus on NuGet](https://img.shields.io/nuget/v/LeanCorpus?label=LeanCorpus&logo=nuget&style=flat)](https://www.nuget.org/packages/LeanCorpus/) ![Downloads](https://img.shields.io/nuget/dt/LeanCorpus?logo=nuget) ![.NET](https://img.shields.io/badge/10%20%7C%2011-512BD4?logo=dotnet)

![Native AOT](https://img.shields.io/badge/Native%20AOT-compatible-8A2BE2) [![Documentation](https://img.shields.io/badge/docs-leancorpus.com-blue)](https://leancorpus.com) [![Changelog](https://img.shields.io/badge/changelog-releases-blue)](https://github.com/jordansrowles/LeanCorpus/tree/main/changelog)

**Branches**

![Live](https://img.shields.io/badge/Live-4.4.0-512BD4) ![Main](https://img.shields.io/badge/Main-4.4.0-512BD4) ![vNext](https://img.shields.io/badge/vNext-5.0.0-512BD4)

LeanCorpus is an embeddable, segment-centric full-text search engine for modern .NET. It provides indexing, search, vector retrieval, typed mapping, optional compression and observability without requiring a separate search service.

> [!NOTE]
> The core package targets `net10.0` and `net11.0`. It has no external runtime dependencies and is designed for Native AOT.

## Build your first search

Install the core package:

```bash
dotnet add package LeanCorpus
```

Create an index, add a document and search it:

```csharp
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

using var directory = new MMapDirectory("./my-index");
using var writer = new IndexWriter(directory, new IndexWriterConfig());

var document = new LeanDocument();
document.Add(new StringField("id", "1"));
document.Add(new TextField("title", "The quick brown fox"));
writer.AddDocument(document);
writer.Commit();

using var searcher = new IndexSearcher(directory);
var results = searcher.Search(new TermQuery("title", "fox"), topN: 10);

Console.WriteLine($"Found {results.TotalHits} document(s).");
```

The program creates `./my-index` and prints:

```text
Found 1 document(s).
```

> [!TIP]
> Start with [Installation and first index](https://leancorpus.com/getting-started/01-installation.html), then learn when to use each [field type](https://leancorpus.com/getting-started/02-fields.html).

## Packages

Start with the engine, standalone text analysis or typed document mappings.
Server packages marked **Planned for 5.0** describe the forthcoming
LeanCorpus 5.0 package family. Package versions and compatibility requirements
vary; published packages show their NuGet versions.

<details open>
<summary>Core libraries</summary>

| Package | Availability | Purpose |
|---|---|---|
| **[LeanCorpus](https://leancorpus.com/getting-started/01-installation.html)** | [![LeanCorpus NuGet version](https://img.shields.io/nuget/v/LeanCorpus?style=flat)](https://www.nuget.org/packages/LeanCorpus/) | Full-text and vector indexing and search. |
| **[Rowles.Text](https://leancorpus.com/analysis/08-rowles-text.html)** | [![Rowles.Text NuGet version](https://img.shields.io/nuget/v/Rowles.Text?style=flat)](https://www.nuget.org/packages/Rowles.Text/) | Standalone tokenisation, analysis and stemming. |
| **[LeanCorpus.SourceGen](https://leancorpus.com/getting-started/04-source-generated-mapping.html)** | [![LeanCorpus.SourceGen NuGet version](https://img.shields.io/nuget/v/LeanCorpus.SourceGen?style=flat)](https://www.nuget.org/packages/LeanCorpus.SourceGen/) | Source-generated document maps, schemas and typed query helpers. |
| **[LeanCorpus.Options](https://leancorpus.com/getting-started/06-hosting.html)** | [![LeanCorpus.Options NuGet version](https://img.shields.io/nuget/vpre/LeanCorpus.Options?style=flat)](https://www.nuget.org/packages/LeanCorpus.Options/) | Configuration binding and validated per-index settings. |
| **[LeanCorpus.DI](https://leancorpus.com/getting-started/06-hosting.html)** | [![LeanCorpus.DI NuGet version](https://img.shields.io/nuget/vpre/LeanCorpus.DI?style=flat)](https://www.nuget.org/packages/LeanCorpus.DI/) | Dependency injection, named indexes and managed index lifetimes. |

</details>

<details>
<summary>Optional stored-field compression</summary>

Core includes Deflate and Brotli. Add an optional codec when your stored-field workload needs it, and check its supported Core versions.

| Package | Availability | Purpose |
|---|---|---|
| **[LeanCorpus.Compression.LZ4](https://leancorpus.com/tips/compression/lz4.html)** | [![LeanCorpus.Compression.LZ4 NuGet version](https://img.shields.io/nuget/v/LeanCorpus.Compression.LZ4?style=flat)](https://www.nuget.org/packages/LeanCorpus.Compression.LZ4/) | Fast stored-field compression. |
| **[LeanCorpus.Compression.Snappy](https://leancorpus.com/tips/compression/snappy.html)** | [![LeanCorpus.Compression.Snappy NuGet version](https://img.shields.io/nuget/v/LeanCorpus.Compression.Snappy?style=flat)](https://www.nuget.org/packages/LeanCorpus.Compression.Snappy/) | Low-overhead stored-field compression. |
| **[LeanCorpus.Compression.Zstandard](https://leancorpus.com/tips/compression/zstandard.html)** | [![LeanCorpus.Compression.Zstandard NuGet version](https://img.shields.io/nuget/v/LeanCorpus.Compression.Zstandard?style=flat)](https://www.nuget.org/packages/LeanCorpus.Compression.Zstandard/) | Configurable stored-field compression. |

</details>

<details>
<summary>Optional language pack resources</summary>

Optional dictionary resources for specialised text analysis. Register each pack in the analysis library your application uses.

| Package | Availability | Purpose |
|---|---|---|
| **[LeanCorpus.Chinese](https://leancorpus.com/analysis/01-analysers.html#language-packs)** | [![LeanCorpus.Chinese NuGet version](https://img.shields.io/nuget/v/LeanCorpus.Chinese?style=flat)](https://www.nuget.org/packages/LeanCorpus.Chinese/) | Chinese (zh) word-segmentation data. |
| **[LeanCorpus.Japanese](https://leancorpus.com/analysis/01-analysers.html#language-packs)** | [![LeanCorpus.Japanese NuGet version](https://img.shields.io/nuget/v/LeanCorpus.Japanese?style=flat)](https://www.nuget.org/packages/LeanCorpus.Japanese/) | Japanese (ja) morphological-analysis data. |
| **[LeanCorpus.Korean](https://leancorpus.com/analysis/01-analysers.html#language-packs)** | [![LeanCorpus.Korean NuGet version](https://img.shields.io/nuget/v/LeanCorpus.Korean?style=flat)](https://www.nuget.org/packages/LeanCorpus.Korean/) | Korean (ko) morphological-analysis data. |
| **[LeanCorpus.SouthEastAsian](https://leancorpus.com/analysis/01-analysers.html#language-packs)** | [![LeanCorpus.SouthEastAsian NuGet version](https://img.shields.io/nuget/v/LeanCorpus.SouthEastAsian?style=flat)](https://www.nuget.org/packages/LeanCorpus.SouthEastAsian/) | Thai, Lao, Burmese and Khmer word-segmentation data. |

</details>

<details>
<summary>Server and integrations</summary>

The planned 5.0 server family provides components for applications and packages that compose the Community Server. Package links show the vnext implementation.

### Server components

Connect applications, embed administration or integrate with Orchard Core.

| Package | Availability | Purpose |
|---|---|---|
| **[LeanCorpus.Server.Client](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Client/Rowles.LeanCorpus.Server.Client.csproj)** | Planned for 5.0 | Typed gRPC client with streaming scan and ingest. |
| **[LeanCorpus.Server.AdminUI](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.AdminUI/Rowles.LeanCorpus.Server.AdminUI.csproj)** | Planned for 5.0 | Blazor components for embedded index administration. |
| **[LeanCorpus.Server.AdminUI.DI](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.AdminUI.DI/Rowles.LeanCorpus.Server.AdminUI.DI.csproj)** | Planned for 5.0 | Connects AdminUI to indexes registered with LeanCorpus.DI. |
| **[LeanCorpus.OrchardCore.Search](https://leancorpus.com/server/orchard-core-search-provider.html)** | [![LeanCorpus.OrchardCore.Search NuGet version](https://img.shields.io/nuget/vpre/LeanCorpus.OrchardCore.Search?style=flat)](https://www.nuget.org/packages/LeanCorpus.OrchardCore.Search/) | Orchard Core search integration. |

### Server implementation

Hosting, services and infrastructure used to run the Community Server.

| Package | Availability | Purpose |
|---|---|---|
| **[LeanCorpus.Server.Local](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Local/Rowles.LeanCorpus.Server.Local.csproj)** | Planned for 5.0 | Reference HTTP and gRPC server executable. |
| **[LeanCorpus.Server.Studio](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Studio/Rowles.LeanCorpus.Server.Studio.csproj)** | Planned for 5.0 | Server management, sign-in, users and API keys. |
| **[LeanCorpus.Server.Security](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Security/Rowles.LeanCorpus.Server.Security.csproj)** | Planned for 5.0 | Server authentication, roles, initial setup and audit logging. |
| **[LeanCorpus.Server.AspNetCore](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.AspNetCore/Rowles.LeanCorpus.Server.AspNetCore.csproj)** | Planned for 5.0 | Reusable HTTP endpoints and host integration. |
| **[LeanCorpus.Server.Grpc](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Grpc/Rowles.LeanCorpus.Server.Grpc.csproj)** | Planned for 5.0 | gRPC search, indexing and streaming services. |
| **[LeanCorpus.Server.Core](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Core/Rowles.LeanCorpus.Server.Core.csproj)** | Planned for 5.0 | Index registry, schemas, writes, search and inspection. |
| **[LeanCorpus.Server.Abstractions](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Abstractions/Rowles.LeanCorpus.Server.Abstractions.csproj)** | Planned for 5.0 | Shared server contracts and interception interfaces. |

</details>

## Choose your next path

- Build a typed model with the [source generator](https://github.com/jordansrowles/LeanCorpus/blob/main/src/core/Rowles.LeanCorpus.SourceGen/README.md).
- Run a complete application from the [examples guide](https://github.com/jordansrowles/LeanCorpus/blob/main/src/examples/README.md).
- Understand documents, commits, segments and readers in the [architecture guide](https://leancorpus.com/architecture.html).
- Add metrics, tracing and slow-query logging through [observability](https://leancorpus.com/observability/index.html).
- Compare features and trade-offs in [Why LeanCorpus?](https://leancorpus.com/why-leancorpus.html).
- Explore [repository statistics](https://leancorpus.com/about/repository-statistics.html) and their downloadable JSON.
- Work on the repository using [CONTRIBUTING.md](https://github.com/jordansrowles/LeanCorpus/blob/main/CONTRIBUTING.md).

## Native AOT

Validate Native AOT paths in the repository with:

```bash
./devops aot
```

Optional compression packages register themselves when your code first uses one of their types, which has to be before an index is opened. Call the package's `Register()` method at startup to be sure of that, with or without Native AOT.

> [!NOTE]
> LeanCorpus also runs in the browser, in Blazor WebAssembly. The index is kept in memory and is gone when the page is reloaded. See the [browser guide](https://leancorpus.com/getting-started/browser-wasm.html).

## Monorepo map

| Path | Purpose |
| --- | --- |
| `src/core/Rowles.LeanCorpus` | Core indexing, search, storage and codec implementation |
| `src/core/Rowles.Text` | Canonical text-analysis source and standalone package |
| `src/core/Rowles.LeanCorpus.SourceGen` | Typed mapping source generator |
| `src/core/Rowles.LeanCorpus.Compression.*` | Optional compression packages |
| `src/core/langs` | Optional language pack resources |
| `src/server` | Server contracts, core, HTTP/gRPC hosting and integrations |
| `src/devops/tooling/Rowles.LeanCorpus.DevOps` | Managed build, docs, coverage, report and validation commands |
| `src/devops` | Tests, benchmarks, CLI and profiling projects |
| `src/examples` | Runnable examples and end-to-end workloads |
| `docs` | DocFX documentation source |
| `lexicons` | Language data and generated lexicon assets |

## Plans and discussion

The public roadmap is developed in GitHub Discussions:

- [LeanCorpus 3.x and 4.x roadmap](https://github.com/jordansrowles/LeanCorpus/discussions/52)
- [LeanCorpus .NET 11 plan](https://github.com/jordansrowles/LeanCorpus/discussions/58)

## Coverage

| Report | Lines | Branches |
| --- | --- | --- |
| [Complete](https://leancorpus.com/coverage/complete/index.html) | [![Complete line coverage](https://leancorpus.com/coverage/badges/complete-lines-value.svg)](https://leancorpus.com/coverage/complete/index.html) | [![Complete branch coverage](https://leancorpus.com/coverage/badges/complete-branches-value.svg)](https://leancorpus.com/coverage/complete/index.html) |
| [Property based](https://leancorpus.com/coverage/techniques/PropertyBased/index.html) | [![Property based line coverage](https://leancorpus.com/coverage/badges/PropertyBased-lines-value.svg)](https://leancorpus.com/coverage/techniques/PropertyBased/index.html) | [![Property based branch coverage](https://leancorpus.com/coverage/badges/PropertyBased-branches-value.svg)](https://leancorpus.com/coverage/techniques/PropertyBased/index.html) |
| [State machine](https://leancorpus.com/coverage/techniques/StateMachine/index.html) | [![State machine line coverage](https://leancorpus.com/coverage/badges/StateMachine-lines-value.svg)](https://leancorpus.com/coverage/techniques/StateMachine/index.html) | [![State machine branch coverage](https://leancorpus.com/coverage/badges/StateMachine-branches-value.svg)](https://leancorpus.com/coverage/techniques/StateMachine/index.html) |
| [Metamorphic](https://leancorpus.com/coverage/techniques/Metamorphic/index.html) | [![Metamorphic line coverage](https://leancorpus.com/coverage/badges/Metamorphic-lines-value.svg)](https://leancorpus.com/coverage/techniques/Metamorphic/index.html) | [![Metamorphic branch coverage](https://leancorpus.com/coverage/badges/Metamorphic-branches-value.svg)](https://leancorpus.com/coverage/techniques/Metamorphic/index.html) |

Complete covers Core and SourceGen. An asterisk marks preview evidence. Technique
coverage overlaps and is not additive. [Coverage scope, source revision and JSON
data](https://leancorpus.com/reference/coverage.html).

LeanCorpus is licensed under the repository [LICENCE](https://github.com/jordansrowles/LeanCorpus/blob/main/LICENCE).
