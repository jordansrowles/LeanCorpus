---
adr: ADR061
title: "Deletes apply in admission order, block admission is all-or-nothing, and flush sequence ranges are retired"
date: 2026-12-12
last-updated: 2026-12-31
status: Accepted
version-added: v4.2.0
summary: "Documents and deletes share one in-memory admission sequence so a delete removes only documents admitted before it, document blocks are never partially admitted, update-by-query deletes exactly what the query matches, and the public flush-range TrackSequenceNumbers feature is deprecated in 4.2.0 and removed in 5.0.0."
areas: [indexing, concurrency, deletion]
extends: [ADR005, ADR036]
relates-to: [ADR037, ADR057]
---

# ADR061: Deletes apply in admission order, block admission is all-or-nothing, and flush sequence ranges are retired

- **Date:** 2026-12-12
- **Status:** Accepted

## Context

Issue #166 found four writer faults, all reproduced on `main` af2bc233b (the first three also on `vnext` 535382d41):

- **Delete ordering.** `DeleteDocuments` and `SoftDeleteDocuments` only queue a term. `CommitCore`
  flushes every DWPT and then applies the whole queue to every segment (ADR005 flush, then
  `DeletionApplier`). A delete therefore also removes documents admitted after it:
  delete `id:x`, add `x`, commit leaves no `x`.
- **Update barrier.** `UpdateDocument` and both `UpdateDocuments` overloads avoid that by flushing the
  whole pool before queuing their delete. 50 sequential updates produce 51 segments, and each update
  blocks every producer for a physical flush.
- **Update-by-query.** `ResolveQueryToTermsInternal` turns each non-`MustNot` clause into an
  independent term delete and drops `MustNot`. `UpdateDocuments(alpha AND beta)` deleted three
  documents that did not match. Other query types throw `NotSupportedException`, contrary to the docs.
- **Block admission.** `AddDocumentBlock` takes `MaxQueuedDocs` permits one at a time. Concurrent
  blocks can each hold part of their need while every DWPT is empty, and retry forever. A chaos test
  with eight producers and blocks of `MaxQueuedDocs` documents deadlocked in its first round in four
  of four runs.

`TrackSequenceNumbers` already exists, but solves a different problem. When enabled,
`FlushCoordinator.Submit` reserves a contiguous range per detached snapshot, and the segment records
`MinSequenceNumber` and `MaxSequenceNumber`. Merges keep the union. `IndexWriter.NextSequenceNumber`
is rebuilt on open from the highest persisted bound. The numbers are assigned at detach, not
admission, so they cannot order a document against a delete. Its XML docs say so ("flush-generation
ranges, not a guarantee of strict concurrent document-admission order"). However,
`01-update-and-delete.md` advertises it for change-data-capture and replication, which it cannot do:
there are no per-document numbers, deletes are not recorded, and merged ranges contain gaps. Nothing
in the repository reads the values. Server.Core sets `TrackSequenceNumbers = true` in
`IndexRuntime`, but its read-your-writes `WriteToken` uses its own counter (`IndexRuntime.MarkWrite`).

## Decision

### 1. One admission sequence orders documents and deletes

The writer keeps one in-memory 64-bit counter.

- A document takes the next number when it is admitted to a DWPT, under that DWPT's monitor. A
  document block reserves all its numbers with one atomic add, so no delete number falls inside a
  block (ADR037 block boundaries stay intact).
- A delete, hard or soft, takes the next number when it is queued under the write lock.
- **A delete with number `S` removes only matching documents with a number below `S`.**

Resolution:

- A DWPT keeps the admission number of each buffered document. The flush carries them into segment
  document order, including after an index sort permutes the documents.
- When a segment is published while deletes are queued, the writer retains its per-document numbers
  in memory and filters each delete per document. A segment published with no queued delete retains
  nothing: every later delete is later than all its documents.
- A complete application (commit, prepare, compact, force merge, `GetNrtSegments` and, since 4.3.0,
  `CreateSnapshot`) first flushes and publishes every buffered document, so no document older than a queued delete remains outside
  the segment set. It applies the whole queue, clears it and releases every retained number.
- A background merge does not apply queued deletes. When its output is adopted under the write
  lock, the writer gives each kept document the admission number its source recorded, through the
  merge's document map, and drops the sources' entries. A source without an entry contributes 0:
  all its documents precede every queued delete. Deletes applied to the sources while the
  merge ran are carried into its output first (ADR036), so the numbers are read at adoption.
- Queued deletes are therefore only ever applied completely, never to a subset of segments. A query
  is always evaluated over the whole index, which matters for queries whose matches depend on the
  index, such as a fuzzy query with bounded expansions.
- `AddIndexes` admits imported documents at the time of the call: the imported segment is resolved
  through the current number, so earlier queued deletes do not apply to it. A merge that includes it
  carries that number for its documents.
- Applying deletes still writes a new generation-specific `.del` sidecar and publishes it only
  through the next commit (ADR036). Nothing about deletion files or commit records changes.
- The counter is not persisted and starts at 0 for each writer instance. Documents in segments that
  exist at open precede every delete of that session, so no persisted order is needed.

Since 4.5.0 a commit, `PrepareCommit`, `GetNrtSegments` and `CreateSnapshot` make this application at a cut, so that they
do not hold the write lock while segments are written:

1. Under the write lock, hand over every buffered document to be written and set the queued deletes aside.
2. Without the write lock, wait until those documents are written. Updates and deletes go on, into new buffers and a new
   queue. Flushes submitted after the cut are written but not published.
3. Under the write lock, publish the flushes before the cut, apply the deletes that were set aside, and finish.

An update holds the write lock, so both its halves are on the same side of the cut. Every delete queued after the cut
follows every document published by it, so no admission numbers are needed afterwards. When the operation fails before
its deletes are applied, they return to the front of the queue. One operation at a time has a cut: a commit lock, taken
before the write lock, is held from start to end by these four and by `Rollback`, `Compact`, `ForceMerge` and
`AddIndexes`. A caller that adds documents waits for step 2 once `MaxConcurrentFlushes` later flushes are waiting.
Otherwise each commit would leave more to write for the next.

`UpdateDocument` and both `UpdateDocuments` overloads stop flushing the pool. An update is a delete
at `S` followed by an add above `S`, both under the write lock, so concurrent updates of the same term
keep the last replacement. Their documented guarantee is kept: the delete and add publish in the same
commit. The delete is queued only once the whole document is in the buffer, just before the document takes its number,
and a failure after that is recorded before the write lock is released, so no waiting commit can publish the delete
alone. In a batch of term updates each delete is queued with its own replacement, and all of them take the number of the
first, so none removes a replacement of the same batch.

A prepared commit is a cut in the same order. Everything admitted after `PrepareCommit` belongs to the
next commit, whether the prepared one is published or rolled back:

- The writer keeps the deletes queued after the cut until the prepared commit is resolved, even when
  a snapshot or a refresh has already applied them, and keeps admission numbers for as long.
- `Rollback` returns to the published segments, keeps every segment added after the cut and queues
  the kept deletes again. Their numbers stop them from reaching documents admitted later.
- Rolled-back segments are removed like merged ones: not while a snapshot or a retained commit uses
  them.

`GetNrtSegments` already flushed and published every buffered document. It now also applies the
queued deletes, so a near-real-time reader never shows a replaced document beside its replacement.
Since 4.3.0 `CreateSnapshot` does the same. Both write files, so closing the writer waits for them
as it does for a commit, and releasing a snapshot of a closed writer deletes nothing.

### 2. Deletes by query match like search

`UpdateDocuments(Query, LeanDocument)`, and the new `DeleteDocuments(Query)` and
`SoftDeleteDocuments(Query)`, resolve the query with the searcher's matching (ADR049 composition
rules). The query is evaluated once, over one searcher spanning every segment, when the delete is
applied, then restricted by admission number per document as in section 1, so a caller must not
change a query object after passing it to the writer. A `TermQuery` passed to any of these methods,
and the existing `TermQuery` overloads, use the term path.

A query is validated when it is queued, with the composition visitor search uses, so rewritten
forms, nested clauses and custom-weight approximations are checked as search executes them.
`VectorQuery`, `MoreLikeThisQuery` and `RrfQuery` are rejected anywhere in that executable tree:
they rank or limit matches across the index, which an admission filter applied afterwards would
silently change. A rejected call queues nothing.

At application, every hard delete (term, then query) runs before any soft delete, so a document
both match ends hard deleted whatever order they were issued in. A hard delete also clears an
existing soft-delete timestamp. Term deletes read postings and so reach soft-deleted documents;
query deletes match what search sees, which excludes them.

### 3. Block admission is all-or-nothing

Producers of multi-document blocks take a writer-owned single-slot gate around permit acquisition,
so at most one block is partially admitted at a time. With `block.Count <= MaxQueuedDocs`, every
other held permit is in a DWPT, which can be flushed, or belongs to a single-document producer that
will enter one, so the block always progresses. Single-document admission is unchanged. The gate is
released on every exit path, including shutdown and fatal reconciliation.

An analyser that throws part way through a document costs only that document, or the block it belongs to. Its postings are
already in the buffer and cannot be taken out, so the document keeps its ID and the flush writes it as deleted, in the
segment's first `.del` file. A failed block is closed with a parent marker, so its children cannot join the next block.
A buffer that holds nothing but failed documents is emptied. Only a posting that was started and not finished, or a
failure outside analysis, still stops the writer.

### 4. `TrackSequenceNumbers` is deprecated in 4.2.0 and removed in 5.0.0

The following public members get `[RemoveIn("5.0.0")]` and `[Obsolete]` in 4.2.0. They keep working
unchanged until removal:

- `IndexWriterConfig.TrackSequenceNumbers`, and the matching `LeanCorpusDefaultOptions` property;
- `IndexWriter.NextSequenceNumber`;
- `SegmentInfo.MinSequenceNumber` and `MaxSequenceNumber`;
- `SegmentDescriptor.MinSequenceNumber` and `MaxSequenceNumber`.

5.0.0 removes them and stops writing the two `.seg` fields. 5.0 readers ignore those fields in
existing `.seg` files, because `LeanCorpusJsonContext` keeps the System.Text.Json default for unmapped
members. Codec migration drops them when it rewrites segment metadata. The admission sequence from
section 1 is internal and is not exposed as their replacement.

Real change tracking would need persisted per-document numbers and a delete log. That is a separate
feature, to be proposed in its own issue if it is wanted.

## Rationale

- **Sequence numbers rather than a barrier on every delete.** Flushing on each delete would fix
  ordering by multiplying the update barrier's cost by every delete. Ordering by admission number is
  the established DWPT approach and removes the existing barrier as well.
- **In memory only.** Ordering matters only between buffered documents and deletes of one writer
  session. Persisting it would change segment or commit formats for no gain, which ADR036 and the
  4.x compatibility rule avoid.
- **A gate rather than weighted admission.** The gate is enough to rule out the deadlock and keeps
  the semaphore, held-slot accounting and flush election unchanged. A full admission redesign is
  outside this corrective work.
- **Retire the flush ranges rather than redefine them.** Basing the public ranges on admission
  numbers would make segment ranges overlap. That breaks the only property they have today, unique
  non-overlapping ranges, and still would not support change data capture. No caller reads them. Two
  similarly named sequence concepts, one public and one internal, would mislead users. Deprecating in
  4.2.0 and removing in 5.0.0 follows the repository's `[RemoveIn]` deprecation route.

## Consequences

- A delete never removes a document admitted after it, for hard and soft deletes, term and query
  deletes, and document blocks.
- `Rollback` never separates the two halves of an update. Before 4.3.0 it could drop the new version and
  keep the delete.
- Updates no longer flush every DWPT. Sequential updates no longer create a segment each, and
  updates no longer block other producers for a physical flush.
- Since 4.5.0 updates and deletes go on while a commit or refresh writes the buffered documents. The commit itself takes
  longer when they do, because they share the processor and the disk.
- Update-by-query removes exactly the documents the query matches, for any query type.
- Concurrent document blocks cannot deadlock on admission.
- An analyser that fails loses no other document. Its document counts towards term statistics until a merge drops it.
- Memory: 8 bytes per buffered document, retained after flush only while deletes are queued and
  released by the next complete application.
- Background merges run while deletes are queued and carry each document's admission number into
  their output; queued deletes are applied only by complete applications.
- `GetNrtSegments` now shows queued deletes, which it previously did only after a commit.
- `AddIndexes` no longer applies earlier queued deletes to imported documents.
- New public API in 4.2.0: `DeleteDocuments(Query)` and `SoftDeleteDocuments(Query)`.
- Deprecated in 4.2.0 and removed in 5.0.0: the `TrackSequenceNumbers` members in section 4. On
  `vnext`, the `[RemoveIn("5.0.0")]` analyser fails the build once these annotations arrive, so the
  merge from `main` removes them, the `LeanCorpus.Options` `TrackSequenceNumbers` setting and the
  Server.Core `IndexRuntime` use, and updates the tests and docs that used them.
- No on-disk format or codec change in 4.2.0. In 5.0.0, `.seg` files stop carrying two optional
  fields, and older files still open.
- Docs: `01-update-and-delete.md` states the delete ordering contract and correct update-by-query
  semantics. The sequence-number section is replaced by the deprecation note. `vs-lucene.md` and the
  configuration reference are corrected.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-12 | Accepted | Original decision accepted. | #166 |
| 2026-12-12 | Amended | PR review: queries are evaluated over the whole index, merges carry admission numbers instead of applying deletes to their sources, ranked queries are rejected after rewriting, and hard deletes precede soft deletes across term and query deletes. | #167 |
| 2026-12-12 | Amended | 5.0.0 removed the section 4 members and the `LeanCorpus.Options` setting; older `.seg` files with the ranges still load. | #166 |
| 2026-12-22 | Amended | Adoption carries deletes applied to the sources during a merge instead of rejecting it (ADR036). | 4.3.0 |
| 2026-12-25 | Amended | An update queues its delete once its document is accepted, and changes made after preparing a commit survive its rollback. | 4.3.0 |
| 2026-12-25 | Amended | `CreateSnapshot` applies queued deletes, and closing waits for snapshots and refreshes. | 4.3.0 |
| 2026-12-25 | Amended | A document or block whose analysis fails is written as deleted instead of stopping the writer, and a batch of updates is applied one whole update at a time. | 4.4.0 |
| 2026-12-31 | Amended | Commits, refreshes and snapshots no longer hold the write lock while buffered documents are written. | 4.5.0 |
