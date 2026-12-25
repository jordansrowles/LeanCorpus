---
adr: ADR037
title: "Block joins preserve parent boundaries across deletion and merge"
date: 2026-09-26
status: Accepted
version-added: vNext
last-updated: 2026-12-24
summary: "Treat each parent and its preceding children as one merge unit when the parent will not be retained."
areas: [indexing, search, merging]
relates-to: [ADR049]
---

# ADR037: Block joins preserve parent boundaries across deletion and merge

- **Date:** 2026-09-26
- **Status:** Accepted

## Context

Block indexing writes each parent's children contiguously before the parent and
stores parent document IDs in the segment's `.pbs` bitset. Block-join search
maps matching child documents to the next parent marker. A document-level merge
can remove a hard-deleted parent while retaining its live children. Without the
parent marker, those children can then map to the next block's parent. Search
also reads postings that remain physically present for deleted children and
does not check that a mapped parent is live.

## Decision

Block-join search considers only live children and returns only live parents.
This rule applies to the term fast path, Boolean child-query path and general
child-query path.

A Boolean child query applies the general Boolean rules to each child
document (ADR049): Must clauses intersect, MustNot clauses exclude, and
`MinimumNumberShouldMatch` counts the Should clauses one child matches. With
Must present, Should clauses are optional unless a positive minimum is set;
without Must, at least `max(1, minimum)` must match. Matches from different
children of one parent are never combined to satisfy a minimum. Top-level and
nested block-join queries use the same segment matcher.

Blocks and documents added on their own can share a segment. In a segment that
has blocks, every document except a child carries a marker, so a document added
on its own is a block of one and never joins the block after it. Each marker and
the documents since the previous marker form one block. `MarksEveryBlock` in the
segment metadata records that the markers follow this rule.

During merge, if the parent is live or is a soft-deleted document retained by
the configured retention window, preserve its structural parent marker. The
retained soft-deleted parent remains hidden from search. If a hard-deleted
parent or an expired soft-deleted parent will be omitted, omit its entire block,
including otherwise-live children. Documents outside a marked block continue
to follow normal document-level merge retention.

Segments written before 4.3 mark only parents, so a document in front of a
parent may be its child or may have been added on its own. When such a parent is
omitted, its live preceding documents are kept as blocks of one. Merging never
turns an uncertain block into a certain one: the output has `MarksEveryBlock`
only when every source with blocks has it.

The `.pbs` representation remains unchanged; no structural tombstone or
additional persisted file is introduced.

## Rationale

Dropping the whole block when its parent is omitted preserves the meaning of the
existing next-parent mapping without retaining hard-deleted document payloads or
introducing another kind of parent marker. Keeping a soft-deleted parent while
it remains inside the established retention window preserves the structural
boundary already required by soft-delete recovery. Filtering both children and
parents at search time keeps logical visibility consistent with `SegmentReader`
while leaving the postings and parent bitset formats intact.

## Consequences

- A deleted child cannot produce a parent result through stale postings.
- A deleted parent cannot be returned as a block-join result.
- An optional child clause cannot widen a Must child result, and a child
  minimum is satisfied only within one child.
- Merges cannot attach children from an omitted block to a later parent.
- Soft-deleted retained parents preserve boundaries but remain invisible to
  search results.
- Merges may discard live children when their parent is no longer retained.
- Merges never discard a document that was added on its own.
- Children of a parent deleted from a segment written before 4.3 stay as ordinary
  documents until the application deletes them.
- Block joins over a segment written before 4.3 can still return the next parent
  for a document that was added on its own. Indexing the documents again corrects
  this.
- The `.pbs` and commit formats do not change. Older 4.x versions ignore the new
  metadata and can read the segments.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-09-26 | Accepted | Original decision accepted. | `f03538876` |
| 2026-11-20 | Amended | Boolean child queries follow general Must, Should, MustNot and minimum-Should rules; nested block join shares the segment matcher. | `#121` |
| 2026-12-24 | Amended | Documents added on their own beside blocks carry a marker, and merging older segments keeps every live document whose block is uncertain. | `#208` |
