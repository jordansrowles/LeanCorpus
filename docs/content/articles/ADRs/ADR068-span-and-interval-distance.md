---
adr: ADR068
title: "Span and interval distance"
date: 2026-12-24
status: Accepted
version-added: v4.3.0
summary: "Near span and interval queries share one rule: slop limits the total number of unfilled positions across the match, spans in order do not overlap, and unordered spans may."
areas: [search]
relates-to: [ADR044, ADR048]
---

# ADR068: Span and interval distance

- **Date:** 2026-12-24
- **Status:** Accepted

## Context

The same `SpanNearQuery` could give different answers depending on where it
was used. A query on its own compared each term with the one before it in the
clause list, so slop applied to each gap separately. A query inside another
span query, and the interval sources, counted the gaps of the whole match.
Comparing the results with every combination of positions showed these faults:

- `a, b, c` in any order with slop 0 did not match "b a c", although the words
  are next to each other.
- `a, b, c` in order with slop 1 matched "a x b x c", which has two gaps.
- A slop of `int.MaxValue` matched nothing, because adding one to it overflowed.
- A query with clauses other than terms used only the start of each span and
  the first position that fitted, so it missed matches and accepted others.
- A `SpanNotQuery` inside another query removed whole documents, which ADR048
  had already changed for one on its own.
- An `IntervalsPhraseSource` of one term covered every position from the start
  of the field to that term.

## Decision

A near match takes one span from every clause. With `start` and `end` as the
first position and the position after the last one, it matches when

```text
(end - start) - (sum of the lengths of the spans) <= slop
```

- With `InOrder`, each span starts at or after the end of the one before it.
- Without it, spans can come in any order and can overlap. Each counts for its
  whole length.
- The rule is the same for `SpanNearQuery`, `IntervalsOrderedSource`,
  `IntervalsUnorderedSource` and `IntervalsPhraseSource`, on their own or inside
  another query.
- `SpanNotQuery` removes only the spans that overlap an excluded span,
  wherever it is used, as ADR048 states.

Scoring does not change. `MultiPhraseQuery` keeps its own rule (ADR044).

## Rationale

This is how Lucene.NET 4.8 defines slop for spans. It gave the same answer for
each case above, including overlapping spans. It is also how `PhraseQuery`
counts slop since ADR044. Comparing neighbours in the clause list has no useful
meaning when the clauses can match in any order.

## Consequences

- A near query of three or more ordered clauses that relied on slop applying to
  each gap finds fewer documents. Use the total: two gaps of 1 need slop 2.
- Unordered near queries, large slops and nested queries find documents that
  they missed before.
- `ComplexPhraseQueryParser` builds `SpanNearQuery`, so phrases with
  alternatives follow the same rule.
- No index format changes, and no index needs rebuilding.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-24 | Accepted | Original decision recorded. | 4.3 |
