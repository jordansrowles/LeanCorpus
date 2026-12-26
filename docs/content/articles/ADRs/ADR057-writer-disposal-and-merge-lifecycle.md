---
adr: ADR057
title: "Maintenance merges publish before reclaiming, and disposal cancels merges and removes unpublished output"
date: 2026-12-02
status: Accepted
last-updated: 2026-12-26
version-added: v4.1.0
summary: "ForceMerge and Compact publish a commit before any segment it replaces is deleted; merges check cancellation between and inside stages, so Dispose stops them promptly, deletes partial and unpublished merge output, and WaitForMerges is the public barrier for background merges."
areas: [indexing, durability, merging]
extends: [ADR007, ADR036]
relates-to: [ADR029, ADR055]
---

# ADR057: Maintenance merges publish before reclaiming, and disposal cancels merges and removes unpublished output

- **Date:** 2026-12-02
- **Status:** Accepted

## Context

Issue #139 and its follow-up #145 found four lifecycle faults in `IndexWriter`:

- `ForceMerge` and `Compact` deleted source segments before publishing a commit that no longer
  referenced them. A crash in that window left the latest commit pointing at deleted files. The same
  paths ignored the deletion policy and held snapshots, did not publish deletion-only changes, and a
  retry after a failed publication found nothing to merge and published nothing.
- Merges checked cancellation only before they started and before adoption. `Dispose` cancelled the
  merge token and then waited for the whole merge, which on a large index took minutes.
- A background merge adopted after the last commit left its output on disk after `Dispose` until the
  next writer opened the directory and recovery removed it.
- Callers had no public way to wait for background merges; tests polled internal state.

## Decision

1. **Publish, then reclaim.** `ForceMerge` and `Compact` write and publish a commit through the normal
   commit path (dirty-file sync, atomic marker, ADR029 durability) before any replaced segment is
   deleted. Cleanup then runs the deletion policy with snapshot protection and deletes only segments
   that no retained commit and no held snapshot references. A cleanup failure after publication keeps
   the new commit and is reported through commit diagnostics.
2. **Changed state is always published.** Adopted background merges, applied deletions and merges from
   a failed earlier attempt set the writer's changed flag, so the next `ForceMerge`, `Compact` or
   `Commit` publishes them. A call that changes nothing writes nothing.
3. **Merges are cancellable at checkpoints.** A merge checks the writer's merge token before each
   stage (postings, stored fields, doc values, vectors, spatial, finalisation), every 4,096 merged
   terms, every 1,024 copied documents, values, vectors or shapes, and between doc-values files. Cancellation throws
   `OperationCanceledException`, and the merger deletes the files it owns for that output. `Dispose` cancels
   merges before it waits for running calls, so it also ends a `ForceMerge`, `Compact` or `AddIndexes` on another
   thread. That call throws `ObjectDisposedException`, as every call on a closed writer does.
4. **Disposal removes unpublished merge output.** After running merges stop, `Dispose` deletes merge
   output adopted since the last published commit, and merge sources made obsolete since then, unless
   a retained commit or held snapshot references them. A prepared commit still pending is rolled
   back first, as `Rollback()` would; reopen recovery discards any pending marker left by a crash. Flushed but uncommitted segments remain reopen
   recovery's responsibility, as before.
   A background merge does the same for its own sources as soon as its output is adopted, so a long load without
   commits does not keep every segment it wrote. It leaves the segments that `GetNrtSegments` returned since the last
   commit, because the caller opens those files later.
5. **Merges start while documents are added.** The end of each flush publishes the finished segments to the writer and
   asks the merge policy, and so does `GetNrtSegments`. A flush only tries to take the write lock, because a commit that holds the lock may be waiting for
   that flush. In a browser, where a merge would run on the caller's thread, only commits schedule merges. No merge
   starts while `PrepareCommit`, `ForceMerge` or `Compact` waits for the running ones to end, or a steady load could
   keep them waiting.
6. **`IndexWriter.WaitForMerges(CancellationToken)`** blocks until no background merge is running,
   including merges scheduled while it waits. Cancelling the wait does not cancel the merges.
   Merged output is still unpublished until the next commit, `ForceMerge` or `Compact`.
7. **Maintenance reclaims every document it can.** `ForceMerge(1)` and `Compact` rewrite an index that is
   already one segment when that drops at least one document. Any merge whose sources hold no live or
   retained document removes the sources without a replacement.
8. **A merge that cannot write its output does not stop the writer.** An ordinary I/O error or denied
   access costs only that merge: its partial output is deleted, the sources stay, and the next flush or
   commit schedules a merge again. A missing source file, damaged contents or any other error still stops the
   writer, because it means the index or the merge code is at fault. Metrics that throw after the
   output is written do not cost the merge.

## Rationale

Publishing before reclaiming is the rule `Commit` already followed under ADR036; maintenance was the
exception, and the only one that could lose committed data. Checkpoints at stage boundaries and at
fixed term and document intervals bound the delay after cancellation by the cost of one interval
rather than the size of the merge, with no measurable cost when the token is not cancelled. Deleting
unpublished merge output at disposal is safe because no commit, snapshot or reader of a published
generation can reference it, and it stops a disposed writer from leaving gigabytes of orphans behind
for an unspecified time.

## Consequences

- `Dispose` returns within the duration of one checkpoint interval of a running merge, which the
  regression tests bound at two seconds.
- `WaitForMerges` is new public API in 4.1.0. It does not publish anything.
- A merge cancelled by disposal ends without faulting its task and without poisoning the writer.
- Tests use the internal `MergeCheckpoint` hook to hold a merge at a named stage.
- No on-disk format changes: commits, segments and deletion generations are written as in 4.0.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-02 | Accepted | Original decision recorded. | #145 |
| 2026-12-22 | Amended | Decision 4: with a prepared commit pending, `Dispose` rolls it back first, then removes unpublished merge output as usual. Reopen recovery discards a leftover pending marker instead of publishing it. | 4.2.2 |
| 2026-12-22 | Amended | Reclaim deletes from a lone segment, drop segments with nothing left to keep, and keep the writer usable when a merge cannot write its output. | 4.3.0 |
| 2026-12-25 | Amended | Disposal also stops maintenance merges and imports that a caller is waiting for, more steps check for it, and a throwing metric keeps the merge. | 4.4.0 |
| 2026-12-26 | Amended | Merges start during a load, and delete sources that nothing refers to. Measured with 400,000 documents and one commit: 31 segments instead of 67 with one thread and 163 instead of 385 with four; the load took 18 to 20% longer. | 4.4.0 |
