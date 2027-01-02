# Installation and first index

## Install

```bash
dotnet add package LeanCorpus --version 4.5.0
```

Targets `net10.0` and `net11.0`.

## Index two documents

```csharp
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Store;

using var dir = new MMapDirectory("./index");
using var writer = new IndexWriter(dir, new IndexWriterConfig());

var doc1 = new LeanDocument();
doc1.Add(new TextField("title", "The quick brown fox"));
doc1.Add(new StringField("id", "1"));
writer.AddDocument(doc1);

var doc2 = new LeanDocument();
doc2.Add(new TextField("title", "Lazy dogs and slow cats"));
doc2.Add(new StringField("id", "2"));
writer.AddDocument(doc2);

writer.Commit();
```

## Search

```csharp
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;

using var searcher = new IndexSearcher(dir);
var hits = searcher.Search(new TermQuery("title", "fox"), topN: 10);

foreach (var hit in hits.ScoreDocs)
    Console.WriteLine($"docId={hit.DocId} score={hit.Score}");
```

## What is on disk

The directory holds segment files (`*.seg`, `*.dic`, `*.pos`, `*.fdt`, `*.fdx`, `*.nrm`, etc.) and one or more `segments_N` commit files. See the [architecture overview](../architecture.md) for details.

## Native AOT

`LeanCorpus` is marked AOT-compatible for `net10.0` and `net11.0`. The core library avoids reflection-based JSON metadata and is validated by a dedicated xUnit smoke test (run with `./devops aot`).

The smoke test is published as a native executable and then run. It covers indexing, search, analysis, the language packs, the compression packages and the source generator.

> [!NOTE]
> If you use one of the optional compression packages, call its `Register()` method at startup:
> ```csharp
> Lz4Compression.Register();
> SnappyCompression.Register();
> ZstandardCompression.Register();
> ```
> Call these before creating writer or searcher configuration so the selected immutable `CodecCatalog` captures the codecs. Without the call, a package registers itself when your code first uses one of its types. Registration closes when an index opens, so that can be too late.

## Blazor

Blazor Server and Blazor Hybrid use LeanCorpus like any other application. It also runs in the browser, in Blazor WebAssembly: the index is kept in memory and is gone when the page is reloaded. See [Browser WebAssembly](browser-wasm.md).

## See also

- [Architecture overview](../architecture.md)
- [Why LeanCorpus?](../why-leancorpus.md)
- [Field types](02-fields.md)
