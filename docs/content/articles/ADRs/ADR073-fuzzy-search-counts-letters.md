---
adr: ADR073
title: "Fuzzy search counts letters"
date: 2026-12-30
last-updated: 2026-12-31
status: Accepted
version-added: v5.0.0
summary: "Edit distance counts Unicode characters instead of UTF-8 bytes. Without a number of edits, the length of the term decides."
areas: [search, compatibility]
relates-to: [ADR048]
---

# ADR073: Fuzzy search counts letters

- **Date:** 2026-12-30
- **Status:** Accepted

## Context

Until 5.0, fuzzy search counted the edits in the UTF-8 bytes of a term, because the term dictionary is a byte
automaton. For English that is the same as letters. For everything else it is not:

- `cafe` was two edits from `café`, so `cafe~1` did not find it.
- One other Chinese character was up to three edits, so fuzzy search found almost nothing there.
- Highlighting and spelling suggestions counted UTF-16 characters, so they did not agree with search.

Two edits were the default for every term. With letters, that would let any Chinese word of two characters match
every other one.

## Decision

1. **A letter is a Unicode character** (a scalar value), in fuzzy search, highlighting and spelling suggestions. A
   letter with a separate accent mark is two.
2. **The length of the term is the default.** One or two letters allow no edits, three to five allow one, and longer
   terms allow two. A number that the caller gives is used as it is.
3. **The automaton still reads bytes.** Between the bytes of one letter it is in a state that accepts nothing, so
   the format of the term dictionary does not change and no index has to be rebuilt.
4. **The walk through the dictionary keeps only the closest terms**, up to `MaxExpansions`. Terms come in order, so
   once that many are found, a branch is passed over when it has as many edits as the furthest term that was kept.
5. **Two swapped letters that are next to each other are one edit**, in fuzzy search, highlighting and spelling
   suggestions. No letter is edited twice: `ca` is three edits from `abc`, not a swap and a letter in between.

## Rationale

Elasticsearch has the same limits for its `AUTO` setting, and Lucene and Elasticsearch count characters as well.

Counting grapheme clusters, so that a letter and its accent mark are one, would need the Unicode data of the system
at search time. Analysers already compose most of those letters.

Swapped letters are a common typing mistake, and in a term of three to five letters two edits are more than the default
allows. Lucene counts them as one edit by default, with the same rule for letters that are edited twice. The automaton
needs only to remember where the last letter can be the first of the two, so it keeps its size within bounds.

## Consequences

- Fuzzy results change for terms outside ASCII, and for short terms without a number of edits. The upgrade guide
  has the details.
- One edit in a field with many different characters costs more than before: any of them may stand in the place of
  the wrong one. Measured on 349,000 Chinese words, one edit takes 0.4 to 1.5 ms where it took 0.2 to 0.3 ms, and
  two edits on six characters or more take 18 ms where they took 2.6 ms. For the English words of a mixed dictionary of
  439,000 words, two edits take the same time as before, and one edit takes 0.17 ms where it took 0.14 ms.
- A long term needs a small automaton. Before, one of more than 20 letters with two edits needed 1 KB for each state.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-31 | Amended | Two swapped neighbouring letters are one edit. | `a9edc3db3` |
| 2026-12-30 | Accepted | Original decision recorded. | `689387120` |
