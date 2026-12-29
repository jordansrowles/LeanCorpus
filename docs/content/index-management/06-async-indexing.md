# Async indexing

`IndexWriter` provides asynchronous ingestion for applications that must avoid blocking while waiting for the writer queue and backpressure. Indexing semantics, validation, flushes, merges, and commits are shared with the synchronous path.

Async admission is distinct from asynchronous engine execution. The writer uses a bounded FIFO command channel and one ordered consumer; after admission, the consumer runs the normal synchronous indexing pipeline. `AddDocumentsConcurrentAsync` is the separate throughput-oriented API and uses bounded DWPT producer concurrency inside that ordered command.

## One document

```csharp
await writer.AddDocumentAsync(document, cancellationToken);
```

The document is validated, written to the writer's bounded asynchronous command channel, and completed after the command has passed through the normal documents-writer-per-thread pipeline. It is not implemented as one `Task.Run` per document.

Use synchronous `AddDocument` in a dedicated indexing worker when the caller is already allowed to block. Use the async form in request, stream, or channel consumers that need cooperative backpressure.

## A known batch

```csharp
IReadOnlyList<LeanDocument> batch = BuildBatch();
await writer.AddDocumentsAsync(batch, cancellationToken);
```

The batch is validated before it is queued. If backpressure is enabled and the batch exceeds `MaxQueuedDocs`, LeanCorpus submits it in list order as chunks of at most `MaxQueuedDocs` documents. Each chunk completes before the next is queued, so a caller never holds more queued documents than a batch at the limit. Cancellation stops further chunks from being queued; chunks already accepted remain owned by the writer and are indexed.

## Stream documents

```csharp
await writer.AddDocumentsAsync(
    GetDocumentsAsync(cancellationToken),
    batchSize: 256,
    cancellationToken);
```

The effective batch size is the smaller of the requested size and `MaxQueuedDocs` when that limit is enabled. The writer consumes the `IAsyncEnumerable` with cancellation and sends each full batch through the same asynchronous channel. A positive `MaxQueuedDocs` sets the channel's command capacity and limits documents admitted into DWPT buffers; a full admission limit triggers a flush snapshot so producers can proceed. When the document limit is disabled, the async command channel uses its default capacity of 4,096.

The channel capacity counts commands, not documents. A queued command refers to the caller's documents without copying them, and each async add waits for its own command to complete, so the documents waiting in the channel are bounded by the adds a caller has in flight, not by `MaxQueuedDocs`. `MaxQueuedBytes` bounds indexed data in DWPT buffers and pending flushes, not documents still waiting in the channel.

This method does not commit each batch. Call `CommitAsync` according to the application's durability and visibility policy.

## Document blocks

```csharp
await writer.AddDocumentBlockAsync(
    [childOne, childTwo, parent],
    cancellationToken);
```

A block requires at least one child and one final parent. It is rejected when it exceeds `MaxQueuedDocs` under bounded backpressure because splitting it would break block-join adjacency.

## Commit

```csharp
await writer.CommitAsync(cancellationToken);
```

`CommitAsync` runs the synchronous commit manager on a thread-pool worker. Completion means the normal commit contract has completed, including durability when `DurableCommits` is enabled. A `SearcherManager` still needs to refresh before its readers observe the new generation.

## Cancellation and failures

Cancellation can stop waiting to enqueue, stream enumeration, or a commit before its work begins. Once a command has been accepted by the writer, its detached work remains writer-owned: it completes successfully or causes the writer to enter its normal failed state. Caller cancellation never silently abandons accepted documents or a detached flush batch.

An indexing call does not imply a commit. On exception:

1. record the source checkpoint or failed document;
2. decide whether to retry that unit;
3. commit only the accepted work the application wants to retain;
4. to abandon everything since the last commit, dispose the writer without committing. `Rollback()` discards only a commit staged by `PrepareCommit()`, and keeps later changes.

Do not blindly retry a batch unless the source operation is idempotent or documents have stable update keys.

## Writer shutdown

`Dispose()` closes admission, completes the command channel, drains admitted
operations and joins the ordered consumer before releasing writer resources.
The dedicated consumer uses a direct wake signal when commands arrive or the
channel closes, so waking an idle consumer does not require a ThreadPool
continuation. Async producer backpressure remains channel-based.

The operation drain and consumer join each retain their 30-second deadline.
If either times out, the writer remains Closing, rejects new writes and keeps
its exclusive write lock and synchronisation resources. After the blocked work
exits, a later `Dispose()` can complete teardown. Timeout messages include active
operation count, queued command count and consumer state; consumer-join failures
also report whether the channel has completed.

## Parallel producers

Multiple producers may call the writer, but increasing caller parallelism beyond flush and storage capacity only increases queue pressure. Start with a small number of producers and observe `MaxQueuedDocs`, `MaxQueuedBytes`, flush latency, and pending merge bytes.

Use an application `Channel<LeanDocument>` when source acquisition itself needs a separate bound or prioritisation policy. The writer already provides its own downstream bound.

## Sync or async

| Situation | Prefer |
|---|---|
| Dedicated worker thread, simple batch job | Synchronous methods |
| ASP.NET request or asynchronous message consumer | Async methods |
| `IAsyncEnumerable` source | `AddDocumentsAsync` |
| Atomic child and parent adjacency | `AddDocumentBlock` or `AddDocumentBlockAsync` |

## Measuring ingestion

Writing a segment or committing can schedule a background merge. Disposal cancels merges that have not started and waits for any that have, so timing creation, indexing, commit and disposal together measures whether a merge happened to start, not the async API. Compare ingestion with merges disabled, or complete every scheduled merge before disposal so each variant does the same merge work, and report ingestion, commit, merge completion and disposal separately.

Async improves caller scheduling, not codec or storage throughput by itself. `SearchAsync` likewise yields between synchronous per-segment query executions; it is a streaming and fairness API, not asynchronous scoring. Measure end-to-end indexing rate and allocation before increasing concurrency.
