---
adr: ADR005
title: "Each DWPT flushes its own segment"
date: 2026-06-16
last-updated: 2026-12-25
status: Accepted
version-added: 2.0.0
summary: "Flush each document-writing thread directly to its own segment."
areas: [indexing, merging, concurrency]
relates-to: [ADR031, ADR032]
---

# ADR005: Each DWPT flushes its own segment

- **Date:** 2026-06-16
- **Status:** Accepted

## Context

`AddDocumentsConcurrent` built per-thread `DocumentsWriterPerThread` buffers in parallel
via `Parallel.ForEach`, then merged every DWPT into the main `DocumentBufferState` under
`_writeLock` via `MergeDwpt`. The merge phase re-copied every collection: postings with
doc-ID remapping, stored fields, doc token counts, field boosts, numeric index entries,
sorted/numeric/binary doc values with list padding and collection-expression copies, and
vector dictionaries. `AddDocumentLockFree` followed the same pattern.

A `ConcurrentVsSequentialBenchmarks` suite measured the three paths at batch sizes of
100, 1000, and 10 000 documents. The concurrent path was 4 to 36% slower than sequential
`AddDocument` at every size, with 41 to 83% more allocations. The merge tax dominated any
parallelism benefit from the analysis phase.

## Decision

Each DWPT detaches an owned `DwptFlushSnapshot` that becomes one segment through the
writer-owned bounded `FlushCoordinator`. No data is merged into a shared document
buffer. Physical segment construction is independent bounded work and the coordinator
publishes completed `SegmentInfo` instances in submission order. The existing
`TieredMergePolicy` consolidates the resulting segments.

## Rationale

- Doc IDs need no remapping. Each DWPT uses local IDs (0, 1, 2, ...) that become the segment's
  final IDs. The `docBase + localId` arithmetic is eliminated.
- `_writeLock` is not held during analysis or physical segment construction. The
  coordinator owns detached snapshots until terminal success or failure, then takes the
  writer lock only to publish the completed ordered prefix.
- Ordinary and concurrent ingestion use the same DWPT pool. `SegmentFlusher.FlushFromSnapshot`
  consumes the exclusively owned detached snapshot directly; there is no shared document
  buffer or secondary flush source.
- Segment count increases proportional to partition count. `TieredMergePolicy` groups
  segments by size tier and merges the smallest when a tier exceeds the threshold.

## Consequences

- `MergeDwpt` (134 lines), `MergeMultiValuedDocValues` (14 lines), and
  `AppendMergedStoredField` (13 lines) are deleted. `ResetDwpt` is deleted.
- `DwptFlushSnapshot` owns all detached resources, including the pooled `PostingsStore`,
  term arena and posting readers, until one-shot cleanup. `FlushPendingState` retains that
  snapshot only until physical execution takes ownership through an atomic transfer. The
  execution task then disposes it; ordered publication retains only scalar and completed-task
  metadata. `SegmentFlusher.FlushFromSnapshot` is the only production flush entry point. The
  postings writer and FST sort compact term IDs against the snapshot's UTF-8 term pool,
  without allocating per-term byte arrays or managed term strings.
- `AddDocumentsConcurrent`, ordinary `AddDocument`, and concurrent async ingestion use the
  same DWPT and coordinator pipeline. `FlushDwptPool` submits remaining owned batches and
  commit, mutation, merge, snapshot, and dispose boundaries drain the required work.
- `DocumentsWriterPerThread.StoredFieldNameToId` exposed.
- Flush execution is bounded by `MaxConcurrentFlushes`; accepted detached work reaches a
  terminal success or writer-poisoning failure even when shutdown begins.
- Throughput is equivalent to the old path. The sequential `AddDocument` remains baseline.
  The primary benefit is maintainability: no double-buffering, no merge phase, no remapping.
- A flush builds a vector graph only when that is turned on, for any field with at least two vectors in the segment
  ([ADR052](ADR052-float32-vector-graph.md)). There is no minimum number of documents.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-06-16 | Accepted | Original decision accepted. | `12861186e` |
| 2026-09-14 | Amended | Detached DWPT batches moved to bounded flush coordination and ordered publication. | `38f7aefdc`, `84ba35bf4` |
| 2026-09-21 | Amended | Pooled postings snapshots gained explicit ownership transfer and bounded arena cleanup. | `e57a2163f`, `b277de218` |
| 2026-12-25 | Clarified | Removed a field that no longer exists and the old minimum of 128 documents for a vector graph. | 4.3.0 |
