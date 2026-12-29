---
adr: ADR065
title: "Every value of a repeated numeric field is a range point"
date: 2026-12-22
last-updated: 2026-12-26
status: Accepted
version-added: v4.3.0
summary: "Earlier values of a repeated numeric field go into the existing point tree under a reserved field name, so range and set queries find them while older releases keep reading the last value only."
areas: [indexing, search, codecs]
relates-to: [ADR025, ADR033]
---

# ADR065: Every value of a repeated numeric field is a range point

- **Date:** 2026-12-22
- **Status:** Accepted

## Context

A document may add a `NumericField` or `Int64Field` with the same name more than once. `JsonDocumentMapper`
does this for every JSON array of numbers, and so do the Server document mapper and the Orchard Core provider
for multi-valued fields. Multi-valued doc values keep every value, so aggregations, facets and sorting see all
of them.

Range and set queries did not. Since 1.3.0 the writer has kept one value per document for the point tree
(`.bkd`, `.bkdl`) and the scalar numeric index (`.num`, `.numl`): each repeated value replaced the previous
one. Merges rebuild the point tree from the scalar index, so they keep only that value too. A document with
`price` 5 and `price` 50 was not found by a range from 0 to 10, with no error.

The point tree format has no per-field flag for several points per document. Raising the `.bkd` codec version
would make every existing tree an older supported version, which the open guard requires to be migrated before
a writer opens the index. Writing several points per document under the field's own name would make 4.2 and
older readers return such a document once per matching value.

## Decision

1. **Reserved companion field.** The point entry for a field keeps exactly one point per document: the last
   value added, which is also the value in the scalar index and the single-valued doc values. Every earlier
   value of a repeated field is written to the same `.bkd` or `.bkdl` file under a companion field whose name is
   the field name followed by U+001F and `values`. Field names cannot contain control characters, so the
   companion cannot collide with a user field. A field that is never repeated in a segment has no companion.
2. **No format change.** The file layout, codec versions and catalogue entries are unchanged. 4.2 and older
   only look up the field's own name, so on a 4.3 index they behave exactly as before: the last value only, each
   document once. Migration in those releases copies every point field, so it keeps the companion.
3. **Readers count a document once.** The segment reader returns every point within inclusive bounds, from the
   field and its companion, with its value. Range queries apply their exclusive bounds and then count each
   document once, using a per-segment set only when the companion exists. Set queries deduplicate in the
   reader. A segment without a companion takes the existing path with no extra work.
4. **Merges keep and repair.** A merge copies each source segment's companion points through the document map.
   Where a source document has several multi-valued doc values but no companion points, which is every segment
   written before 4.3, the merge adds every doc value except one occurrence of the scalar value as companion
   points. Existing indexes therefore gain the earlier values when their segments are merged or force merged.
   Fields indexed with `storeDocValues: false` have no other copy of the earlier values and need reindexing.
   Companion points are therefore copied for every field that has them, and a merge that cannot read the point tree of
   a 4.3 segment fails and leaves its sources, instead of rebuilding the tree without them. Two number fields whose
   names end in `_lat` and `_lon` look the same as a geographic point in a segment written before 4.3. Their earlier
   values are not added, because searches could then mix the halves of different points, so they need reindexing too.

5. **Columns answer ranges beside other clauses.** In a Boolean query with a range, the other clauses find the
   documents and the range looks up each one's number in the packed single-value column. That is only right when the
   column holds the same documents and values as the points. A segment is searched as in point 3 when the field has a
   companion, or when the column has fewer values than the tree has points, which is the case for documents indexed
   with `storeDocValues: false`. A segment from before 4.3 can lack a companion it should have, so its column is
   compared with its points once. A range that has far fewer points than there are documents to look up is searched
   instead, and when only ranges are required, the smallest is searched and the others looked up. Leaf sizes in the
   tree give the estimate, without reading points.

## Rationale

The companion field keeps the change additive. Older releases read a 4.3 index with today's behaviour instead
of double counting, and 4.3 opens every existing index without a migration. Keeping the last value in the
field's own entry preserves the scalar index, sort fallbacks and single-valued doc values exactly. Repair from
multi-valued doc values reuses data that every default-configured index already holds.

A codec version bump would force a migration of every index for a change that only affects documents with
repeated numeric fields. Deduplicating inside the reader for range queries would apply inclusive bounds before
the query's exclusive bounds, and could drop a document whose last value sits on an excluded bound while an
earlier value lies inside the range.

## Consequences

- Range, set and Boolean range clauses find a document through any of its values, once.
- A segment with repeated numeric fields stores the earlier values twice: in the companion points and in the
  multi-valued doc values.
- 4.2 and older still find only the last value on a 4.3 index. If such a release merges a 4.3 segment, the merged
  segment has no companion; 4.3 restores it from doc values at its next merge.
- `SegmentReader.GetNumericRange` and `GetInt64Range` may return one document more than once, once per
  matching value.
- The 5.0 line builds the point tree from the last value of each column and needs the same change.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-22 | Accepted | Original decision recorded for 4.3. | `4.3/hardening` |
| 2026-12-26 | Clarified | Ranges beside other clauses read the column where it matches the points. | `4.4/hardening` |
