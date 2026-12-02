---
adr: ADR058
title: "Postings framing, term metadata and implicit per-field structures are reduced in the 5.0 index format"
date: 2026-12-02
status: Proposed
version-added: v5.0.0
summary: "A 5.0 index format removes per-document position-count prefixes, compacts per-term metadata and makes implicit keyword and numeric side structures opt-in, closing most of the 25% size gap to Lucene.NET and Tantivy measured in #145; 4.x indexes keep their format and need ADR025 migration before 5.0 writes to them."
areas: [codecs, compatibility, storage]
depends-on: [ADR025]
relates-to: [ADR036, ADR057]
---

# ADR058: Postings framing, term metadata and implicit per-field structures are reduced in the 5.0 index format

- **Date:** 2026-12-02
- **Status:** Proposed

## Context

Issue #139 compared index size on the TantivyDotNet harness corpus (300,000 Wikipedia abstracts,
`ForceMerge(4)`), and #145 broke it down by component. Live bytes only:

| Component | LeanCorpus 4.0.2 | Lucene.NET 4.8 | Tantivy |
| --- | ---: | ---: | ---: |
| Stored fields | 106.3 MiB | 113.3 MiB | 113.9 MiB |
| Document IDs, frequencies, skip data | 36.8 MiB | 26.2 MiB | 32.1 MiB |
| Positions | 49.8 MiB | 31.1 MiB | 32.7 MiB |
| Term dictionary and per-term metadata | 29.7 MiB | 13.9 MiB | 11.9 MiB |
| Norms, doc values, numeric and point structures | 13.2 MiB | 0.9 MiB | 1.0 MiB |
| **Total** | **238.2 MiB** | **185.4 MiB** | **191.5 MiB** |

Users saw a larger gap, 305 MiB, because 4.0.2 left merged-away segments on disk after
`ForceMerge`. 4.1 fixes that (ADR057), and size benchmarks report live bytes.

Three causes account for most of the remaining 47 to 53 MiB:

1. **Position-count prefixes.** Each document posting in the positions stream carries its own
   position count (16.8 MiB), although the term frequency already determines it for fields with
   positions.
2. **Per-term metadata.** Each term record stores about 23 bytes of offsets and statistics in the
   postings file (22.1 MiB), on top of the 7.6 MiB dictionary. Lucene.NET and Tantivy keep 12 to
   14 MiB for dictionary and metadata together.
3. **Implicit side structures.** A `StringField` writes binary, sorted and sorted-set doc values
   whether or not anything sorts or facets on it (about 7.5 MiB for `id`), and an `Int64Field` writes
   a numeric index, doc values, sorted doc values and BKD points (about 6.8 MiB for `links`).

Stored fields are already the smallest of the three engines; their options are covered by the
stored-field compression benchmark plan (`.notes/5.0 Planning/LeanCorpus_5.0_Stored_Field_Compression_Benchmark_Plan_2026-11-24.md`).

Any change to these structures changes the index format. Under ADR025 a format change needs a new
writer generation, and older indexes need migration before mutation, so this belongs to 5.0, not 4.1.

## Decision (proposed)

1. **Postings V5.** For fields with positions, the positions stream drops the per-document count
   prefix and derives it from the term frequency. Fields without frequencies keep an explicit count.
2. **Compact term metadata.** Per-term file pointers are delta-encoded within dictionary blocks, and
   statistics that are implied (document frequency 1, total term frequency equal to document
   frequency) are flagged rather than stored.
3. **Opt-in side structures.** Keyword and numeric fields write only the structures their declared
   uses need: exact match and range by default, with doc values for sorting, faceting or grouping
   requested through field options. Existing APIs that sort on such a field without declaring it
   fail with a clear message at index time rather than at query time.
4. **Migration.** 5.0 reads 4.x indexes read-only and migrates them before the first mutation, as
   ADR025 requires. `IndexCodecMigrator` gains the 4.x to 5.0 path.
5. **Acceptance.** On the harness corpus, live size within 5% of Lucene.NET, with no regression
   in `query`, `phrase`, `merge` or `flush` beyond noise.

## Rationale

Items 1 and 2 remove 30 to 35 MiB without changing what an index can answer. Item 3 is a semantic
change in defaults, so it waits for a major version, where the API can also require the declaration.
Doing all three in one format generation keeps the migration count at one.

## Consequences

- 5.0 indexes cannot be read by 4.x.
- Applications that sort or facet on keyword or numeric fields declare it in 5.0.
- The 5.0 work is tracked in #146.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-02 | Proposed | Original proposal recorded. | #145, #146 |
