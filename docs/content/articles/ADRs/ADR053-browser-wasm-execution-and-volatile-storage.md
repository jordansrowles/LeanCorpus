---
adr: ADR053
title: "Browser WASM uses serial execution and volatile storage"
date: 2026-12-15
status: Accepted
version-added: v4.2.0
summary: "Adapt execution at engine boundaries without creating a second index format or promising browser persistence."
areas: [indexing, search, store, concurrency]
depends-on: [ADR021, ADR027, ADR029, ADR030, ADR032, ADR041]
---

# ADR053: Browser WASM uses serial execution and volatile storage

- **Date:** 2026-12-15
- **Status:** Accepted

## Context

Blazor WebAssembly applications need client-side indexing and search without a server round trip. The existing segment codecs and memory-mapped reader work with the .NET browser runtime's virtual filesystem, so the index formats themselves are not the obstacle.

The desktop execution model is. It includes a dedicated asynchronous writer consumer, thread-pool flushes and merges, parallel segment search, synchronous lifecycle drains and native durability calls. The supported browser runtime has one thread, shared with the page's event loop. Work queued to the thread pool runs on that same thread, a synchronous wait for it can never complete, and native durability calls do not exist. Merely setting `DurableCommits = false` leaves asynchronous ingestion capable of hanging the renderer.

The browser filesystem is held in WebAssembly memory and is discarded on page reload. It accepts every advisory lock, so file sharing modes give no exclusion.

## Decision

Use `OperatingSystem.IsBrowser()` at existing execution and filesystem seams. Do not add a second directory abstraction, codec implementation or index format. `MMapDirectory` addresses volatile runtime files in a browser; neither its name nor a successful commit implies durable browser persistence.

Browser producers, physical flushes, merges and segment search run serially. Physical flush results retain the existing ordered coordinator publication and failure ownership. Automatic merge output is adopted into writer state; commit publication still requires the normal commit path. No browser operation depends on `Task.Run` running inline or on a dedicated thread.

Async write APIs process accepted commands inline in a browser. They retain validation, chunking, block adjacency, partial-success, cancellation-before-admission and writer-owned completion semantics. Streaming ingestion can suspend while consuming its source. `CommitAsync` performs commit work inline. These signatures do not promise UI offloading or asynchronous storage I/O.

Select conservative browser buffering and cache defaults. They are configurable thresholds, not a heap ceiling. Caller documents, virtual files, mappings, active reader states, vectors and merge output remain additional allocations. Leave desktop defaults and execution unchanged.

Reject Brotli stored-field writes (unsupported by the interpreted browser runtime), native durability, producer concurrency above one, flush or merge concurrency other than one, parallel segment search and the background slow-query logger with explicit capability errors. Writer construction validates before acquiring `write.lock`; later operation admission and commit preparation and publication recheck mutable configuration. Browser filesystem barriers throw instead of attempting `libc` or silently succeeding. Search never enables parallel segment work after configuration mutation.

`FileShare.None` opens made through the Store facade use an in-process exclusive-ownership registry in a browser. This keeps `write.lock`, the migration lock and spill files exclusive within one runtime; it does not provide cross-tab or persistent locking. Backup, restore and codec migration depend on durable barriers and are rejected with `PlatformNotSupportedException` before they write output.

Synchronous close must not wait for an incomplete browser operation or retained child mapping. Close admission and retain ownership, throw a clear `InvalidOperationException`, then allow disposal to be retried after operations finish and child leases are released. A composed runtime uses asynchronous drains directly; its synchronous adapter rejects an incomplete close instead of blocking the event loop. Desktop waiting and retry contracts remain unchanged.

## Memory and hosting

A browser mapping can copy a file from the virtual filesystem into linear memory. Share an identical compound range while directory leases protect its immutable contents. Release the mapping before releasing the last file lease. Other ranges and unleased paths retain their own mappings. A failed mapping must remain distinguishable from invalid index data.

A dedicated Web Worker can own the whole index. Its .NET runtime and filesystem are private to the worker. Applications send queries and receive results through messages. Closing the worker discards the index.

## Consequences

- Existing public APIs, index formats and desktop defaults remain unchanged.
- Register matching Chinese and Japanese language packs on both hosts before creating analysers. Check token output and analyser identity during interchange.
- The browser test application exercises Core internals through friend assembly access. The example uses public APIs only.
- Exercise interpreted and AOT builds separately. Use Chromium and Firefox on both supported frameworks for integration. A passing test gives no mobile memory or throughput guarantee.
- Persistent storage, cross-tab coordination, shared-memory builds and WASI remain outside the contract.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-15 | Accepted | Define serial browser execution and volatile storage. | #138 |
