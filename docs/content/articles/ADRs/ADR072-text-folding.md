---
adr: ADR072
title: "Text folding with pinned Unicode data and versioned presets"
date: 2026-12-30
last-updated: 2026-12-30
status: Accepted
version-added: v4.5.0
summary: "TextFoldingFilter turns letters into the plain letters people type, with presets for general use and for German, Spanish, Swedish, Finnish, Danish and Norwegian. The rules come from pinned Unicode data, and each preset has a version. It replaces AccentFoldingFilter."
areas: [analysis, compatibility]
relates-to: [ADR021, ADR050, ADR051]
---

# ADR072: Text folding with pinned Unicode data and versioned presets

- **Date:** 2026-12-30
- **Status:** Accepted

## Context

`AccentFoldingFilter` removes every non-spacing mark in every script. That has
three problems:

- It makes different words equal where a mark belongs to the letter: Hindi `कुल`
  (total) and `कल` (yesterday), Thai `ผิด` (wrong) and `ผัด` (fry), Japanese `ガス`
  (gas) and `カス` (dregs).
- It leaves equal words different: Greek words that end in `ς`, `ø`, `ł`, `ß` and
  `æ`, joined letters such as `ﬁ`, and full-width letters.
- It uses the Unicode data of .NET or of the operating system, so an index and a
  search on different systems can disagree.

An application also has no public way to fold a text outside an analyser.

## Decision

1. **`TextFoldingFilter` with a `TextFolding`.** `TextFolding` holds the rules and
   cannot change. `Fold` applies them to any text, so an application can prepare a
   query or a comparison in the same way.
2. **The general rules.** Remove marks from Latin, Greek and Cyrillic letters, the
   vowel marks of Arabic and Hebrew, and the Arabic stretching character. Write `ß`,
   `æ`, `ø`, `ł`, `đ` and similar letters as plain letters, `ς` as `σ`, joined and
   shaped letters as separate normal ones, and full-width and half-width letters as
   normal ones. Leave the marks of all other scripts, `й`, symbols, fractions,
   raised digits and phonetic letters. Capitals stay capitals.
3. **Presets.** `General`, `German`, `Spanish`, `SwedishAndFinnish` and
   `DanishAndNorwegian`. The language presets keep the letters that make another
   word there. German also writes `ae`, `oe` and `ue` as one letter, by the rules of
   Snowball. `Keep` makes a folding that leaves more letters alone.
4. **`AccentsOnly`** gives exactly the terms of `AccentFoldingFilter`, for an index
   that was built with it. `AccentFoldingFilter` is obsolete from 4.5 and is removed
   in 5.0.
5. **Pinned data.** The tables are made from the files of Unicode 17.0.0, which are
   in the test fixtures. A test makes them again and compares. Composition and
   decomposition are our own code, and must pass the normalisation test of Unicode.
6. **Versions.** Each preset has an identity such as `rowles-folding/general/1.0.0`.
   A test holds a fingerprint of its result for every character. A changed result
   needs a new version under the same name, as with analysers (ADR050).

## Rationale

Folding differs by language, but one table per language would be mostly the same
table. A general folding with a few letters kept covers most languages, and is what
Lucene and PostgreSQL do with their one table.

The tables could hold the final result for each preset. Making it on first use from
one set of data keeps the package small, lets `Keep` work in the same way, and
leaves one algorithm to test. A folding that is in use needs about 110 KB of memory, and all of them share about 140 KB.

There is no detection of the language. A query is too short for it, and the index
and the query must be folded in the same way.

The result for every character was compared with the tables of Lucene
(`ASCIIFoldingFilter`) and PostgreSQL (`unaccent`). They differ in symbols, numbers
and phonetic letters, which we leave alone, and in two letters that Lucene has wrong
(`ẛ` and `ǧ`).

## Consequences

- No built-in analyser changes, so no index has to be rebuilt.
- An analyser built by hand has no identity. The index does not notice when the
  version of its folding changes. `AnalysisIdentity.Assign` can record it.
- Changing from `AccentFoldingFilter` to `General` needs a rebuild of the field.
  `AccentsOnly` does not.
- The German folding is not stable when it is applied twice: `Boee` gives `Boe`, and
  then `Bo`. The analyser folds a word once.
- Both packages that hold the analysis code (ADR021) carry the Unicode licence and
  about 37 KB of tables.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-30 | Accepted | Original decision accepted. | `#218` |
