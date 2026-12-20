# Browser WebAssembly

Use LeanCorpus in a single-threaded .NET 10 or .NET 11 Blazor WebAssembly application. A commit makes documents visible to new readers in the same runtime. **Reloading the page or terminating the worker discards the index.**

## Create an index

```csharp
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

using var directory = new MMapDirectory("/search/catalogue");
using var writer = new IndexWriter(directory, new IndexWriterConfig());
var document = new LeanDocument();
document.Add(new StringField("id", "one"));
document.Add(new TextField("body", "Search this browser catalogue"));
await writer.AddDocumentAsync(document);
await writer.CommitAsync();
using var searcher = new IndexSearcher(directory);
var results = searcher.Search(new TermQuery("body", "browser"), 10);
```

Dispose searchers and their leases before the writer and directory. Finish suspended operations before closing. If synchronous disposal reports an outstanding lease, release it and retry. Await asynchronous disposal on the composed runtime.

## Keep the page responsive

Async ingestion can wait for a source. Indexing, flushes, merging and search still use the calling thread. Cancellation stops the next admission. Accepted work completes.

The [browser catalogue](../examples/browser-wasm.md) runs the engine inside a dedicated Web Worker. Keep indexing and querying in that worker because the page cannot see its virtual files. A second runtime costs memory. Import `dotnet.js` statically at the top of the worker module. The runtime treats a worker that already has a message handler as one of its own threads, and startup then never completes.

## Configure the writer and searcher

| Setting | Browser | Desktop |
| --- | ---: | ---: |
| `DurableCommits` | false | true |
| `IndexingConcurrency` | 1 | 0, automatic |
| `RamBufferSizeMB` | 16 | 512 |
| `RamPerThreadHardLimitMB` | 8 | 256 |
| `MaxBufferedDocs` | 1,000 | 10,000 |
| `MaxQueuedDocs` | 2,000 | 20,000 |
| `MaxQueuedBytes` | 16 MiB | 512 MiB |
| `MaxCachedSegmentReaders` | 32 | 256 |
| `MaxCachedSegmentReaderBytes` | 16 MiB | 256 MiB |

These thresholds limit individual buffers and caches. Allow additional memory for the downloaded files, active readers, vectors and merge output. For a prebuilt index, transfer one file at a time and release the download buffer before fetching the next file. Readers share identical leased compound ranges until the last reader closes. A mapped file is a copy in WebAssembly memory, so postings, stored fields and DocValues files count against `MaxCachedSegmentReaderBytes` in a browser. They do not on desktop.

Use serial execution. The browser rejects durable commits, parallel search, concurrent flushes or merges, background slow-query logging, backup, restore and codec migration. An exclusive writer lock applies within one runtime. IndexedDB, OPFS and cross-tab sharing are outside this storage model.

## Move an index between hosts

Use a compatible index format and the same analyser identities. Register the same optional Chinese and Japanese lexicons on both hosts before creating analysers. Use None or Deflate for stored fields. Transcode Brotli segments on desktop before transfer. Changing a writer default alone leaves existing segments unchanged.

## Run the browser tests

Bootstrap DevOps and install the matching Playwright Chromium and Firefox browsers. The AOT commands also require the SDK workloads for the selected frameworks.

```bash
./devops lexicon build
./devops test browser --framework net10.0
LEANCORPUS_BROWSER_ENGINE=firefox ./devops test browser --framework net11.0
LEANCORPUS_BROWSER_AOT=true ./devops test browser --framework net11.0
```

Use `LEANCORPUS_BROWSER_EXTENDED=true` to increase the larger interchange fixtures from 4,096 to 40,000 documents. See [ADR053](../articles/ADRs/ADR053-browser-wasm-execution-and-volatile-storage.md) for the ownership rules.

The explicit browser suite publishes a trimmed test client. Pull requests selected by the CI planner exercise interpreted Chromium on both frameworks. Integration and release qualification exercise both browsers in interpreted and AOT modes.
