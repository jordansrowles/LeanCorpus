# Concurrent indexing

This page describes desktop execution. In [browser WebAssembly](../getting-started/browser-wasm.md), producers, flushes and merges execute serially and async writes run inline; they do not start a dedicated consumer or offload CPU work.

`IndexWriter` is thread-safe for `AddDocument`. For high-throughput ingest, use the concurrent path.

## Multi-threaded add

```csharp
var docs = LoadDocuments();
Parallel.ForEach(docs, doc => writer.AddDocument(doc));
writer.Commit();
```

## Concurrent pipeline

```csharp
writer.AddDocumentsConcurrent(docs);
```

`MaxQueuedDocs` (default `20_000`) caps the number of documents admitted into the
DWPT buffers. When the cap is reached, one producer detaches the largest buffered
DWPT as a flush snapshot and the others wait for an admission slot to be released.
The slot is released when the snapshot is detached, before its physical flush
finishes. Only the largest DWPT is flushed, so reaching the cap does not turn every
DWPT into its own small segment. Async writes also use a bounded
command channel sized by this value when it is positive, or by its default
capacity of 4,096 when the document limit is disabled. `MaxBufferedDocs`, `RamBufferSizeMB` and
`MaxQueuedBytes` provide separate automatic-flush limits. A capacity of one can
therefore cause one-document flush snapshots under concurrent single-document adds.

Each DWPT keeps its own postings arena and other document-local state. When a
DWPT reaches a per-DWPT limit (`RamPerThreadHardLimitMB` or `MaxBufferedDocs`),
the writer freezes and detaches that DWPT's state as an owned snapshot, then
reuses the DWPT with fresh buffers. When the shared budget (the smaller of
`RamBufferSizeMB` and `MaxQueuedBytes`) is reached, the writer detaches the
largest buffered DWPT instead, and producers wait for flush progress until the
buffered and pending bytes fall below the budget again. While a flush is in
flight, a DWPT smaller than half of an equal share of the budget is left to grow
rather than flushed as a near-empty segment. The physical flush can run while
producers continue, but the snapshot remains responsible for returning all
pooled postings resources on both success and failure.

## Configure producer concurrency

Set the number of concurrent DWPT producers when the writer is constructed:

```csharp
var config = new IndexWriterConfig { IndexingConcurrency = 4 };
```

`InitialiseDwptPool` was removed in 5.0; configure `IndexingConcurrency` before
constructing the writer. `AddDocumentLockFree` was also removed because it had no distinct lock-free
execution path. Use `AddDocument` instead.

## Tune bulk ingest

The defaults favour bounded memory and predictable segment counts. Measure before
changing them; on a shared four-core machine, raising merge concurrency or
disabling the document-count trigger made a 300,000-document build slower, because
merging, not adding, dominated the total time.

| Setting | Default | When to change it |
| --- | --- | --- |
| `IndexingConcurrency` | `0` (processor count) | Match the number of threads that add documents. More producers than idle cores adds contention without throughput. |
| `MaxConcurrentFlushes` | `1` | Raise to at most half the cores when producers wait on flushes and spare cores exist. Flushes already overlap with adding. |
| `MaxBufferedDocs` | `10,000` | Set to `0` for RAM-driven flushing and fewer, larger segments. Larger segments make later merges more expensive. |
| `MaxConcurrentMerges` | `1` | Raise only on machines with idle cores and fast storage. `ForceMerge` merges its groups concurrently up to this value. |
| `RamBufferSizeMB` | `512` | The memory bound for buffered and pending flush data together. |

Background merges run while documents are added and after each commit, and cascade without waiting for the
next one. For a one-off bulk build, add the documents, call `Commit()`, then
`ForceMerge(n)`: it waits for running merges and merges the remaining segments in
balanced, concurrent groups.

## Commit and refresh while documents change

`Commit()`, `PrepareCommit()`, `GetNrtSegments()` and `CreateSnapshot()` include every change made before the call. They
first write the buffered documents, and other threads can go on adding, updating and deleting meanwhile. Those later
changes are in the next commit or refresh. An update is never split: the old document goes and the new one comes in the
same commit.

A few steps still hold up updates and deletes for a moment: applying the deletes and writing the commit file. A thread
that fills a buffer while an earlier one is still waiting behind the commit waits too, so the backlog cannot grow from
commit to commit.

## See also

- <xref:Rowles.LeanCorpus.Index.Indexer.IndexWriter.AddDocumentsConcurrent(System.Collections.Generic.IReadOnlyList{Rowles.LeanCorpus.Document.LeanDocument})>
- <xref:Rowles.LeanCorpus.Index.Indexer.IndexWriterConfig>
