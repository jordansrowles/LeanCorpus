---
adr: ADR069
title: "Repeated text values continue positions with a gap"
date: 2026-12-25
last-updated: 2026-12-25
status: Accepted
version-added: v4.3.0
summary: "The values of a repeated text field share one increasing position sequence with a configurable gap between values, 100 by default. Offsets stay relative to each value."
areas: [indexing, search, compatibility]
relates-to: [ADR031, ADR043, ADR044, ADR068]
---

# ADR069: Repeated text values continue positions with a gap

- **Date:** 2026-12-25
- **Status:** Accepted

## Context

A document may hold several `TextField` values with one name. Up to 4.2.2 every
value started again at position 0. The postings buffer needs positions that do
not decrease, so a document with the values `red apple` and `apple pie` was
refused after some of its terms were buffered. That stopped the writer and lost
every document since the last commit.

Documents that were accepted had overlapping positions, so a phrase could match
words from two values.

## Decision

The first token of a later value continues from the last position of the field in
the same document, plus a gap and its own increment. A value without tokens
changes nothing.

The gap is `IndexWriterConfig.RepeatedValuePositionGap`, 100 by default and from 0
to 10,000. It applies to all text fields of the writer. It is not stored in the
index, so a change affects only documents indexed afterwards. LeanCorpus and the
Server have the same default, so the same documents give the same phrase results
in both.

A position never exceeds `int.MaxValue - 1`. Words that would lie further out share
that position, so an analyser with very large increments cannot stop the writer.

Offsets stay relative to their own value. A highlighter receives the text of one
value, and offsets into a joined text would not fit it.

## Rationale

Lucene continues positions in the same way and has a gap of 0 by default. Then
the values `Duke of York` and `City Road` match the phrase `"york city"`, which no
value contains. Elasticsearch uses 100 by default for that reason. It is larger
than the slop of ordinary phrases and adds about one byte to a stored position in
a later value.

Refusing the document before indexing would keep the other documents, but
repeated text values are a supported feature.

## Consequences

- Every combination of values can be indexed.
- By default, a phrase, span or interval query with a slop below 100 does not match
  across values.
- An index can hold documents with different gaps. Merges keep positions as written.
- Segments written earlier keep their overlapping positions. Phrases can still
  match across values there until the documents are indexed again. The files are
  valid, so there is no format change, marker or migration.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-25 | Accepted | Original decision accepted. | 4.3.0 |
| 2026-12-25 | Amended | The gap is a setting instead of a constant. | 4.3.0 |
| 2026-12-25 | Amended | Positions stop at a maximum instead of overflowing. | 4.3.0 |
