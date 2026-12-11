---
adr: ADR058
title: "Postings framing, term metadata and implicit per-field structures are reduced in the 5.0 index format"
date: 2026-12-02
status: Accepted
last-updated: 2026-12-11
version-added: v5.0.0
summary: "Postings version 5 drops derivable position counts, stores per-term metadata in a variable-length record with inline singletons and compact skip data, and cuts .pos by 39%; 4.x indexes stay searchable and are migrated exactly before 5.0 writes to them. Default Deflate stored-field compression stays at the Fastest level. Opt-in side structures move to a separate field-usage decision."
areas: [codecs, compatibility, storage]
depends-on: [ADR025]
relates-to: [ADR036, ADR057, ADR060]
---

# ADR058: Postings framing, term metadata and implicit per-field structures are reduced in the 5.0 index format

- **Date:** 2026-12-02
- **Status:** Accepted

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

## Decision

1. **Postings version 5.** One encoder, `PostingsTermEncoder`, writes every term at flush, merge
   and migration. Positions omit the per-document count when every document's count equals its
   stored frequency (1 for a term without frequencies). Otherwise the term sets an explicit-count
   flag and keeps the count, so a term whose documents differ in whether they carry positions stays
   exact.
2. **Compact term metadata.** The term record that the `.dic` FST points at is variable-length:
   a flags byte, then the document frequency and the stream lengths as VarInt and VarInt64, with
   the body located by subtraction. A term with one document is stored inline in the record with
   no doc stream. Documents-only terms store no frequencies, the tail block carries no count, and
   skip data exists only for terms with a full block, as delta-encoded VarInt entries that keep the
   Block-Max WAND impact bytes. The FST is unchanged. Versions 1 to 4 stay readable.
3. **Side structures.** Not changed by this decision. Removing the implicit doc values of keyword
   and numeric fields changes what an index can answer, and the existing options are not a sound
   long-term API for it. A persisted, schema-driven field-usage model replaces this item and is
   recorded in ADR060.
4. **Migration.** 5.0 opens 4.x indexes for search. `IndexWriter` refuses them until
   `IndexCodecMigrator` has rewritten each segment's postings from version 4 to 5, carrying each
   term's recorded options exactly. Migration is staged and resumable as ADR025 requires.
5. **Stored fields.** The default policy stays Deflate at `CompressionLevel.Fastest`. On real
   stored-field blocks from three DataForge datasets, the Optimal level raises the size ratio from
   2.67 to 3.80 at the same decode speed, but compresses at about a third of the speed (76 MB/s
   against 245 MB/s). In the flush and merge benchmarks at 10,000 documents that made flushes 20 to
   50% slower and merges 20 to 34% slower, which is too high a write cost for a default. Users who
   want smaller stored fields choose the `Zstandard` policy (ratio 3.65 at 141 MB/s) or `Brotli`
   (3.30); the trade-offs are documented with the compression policies. Zstandard as the default
   was rejected because the default must decode on every framework the package supports, and the
   base class library Zstandard encoder exists only on .NET 11. Merges now write stored fields with
   the writer's policy and block size; before 5.0 they always wrote Deflate.

## Results

On the #139 harness corpus (215,778 Wikipedia abstracts, `ForceMerge(4)`, live bytes, net11.0):

| Component | 4.1 | 5.0 postings v5 |
| --- | ---: | ---: |
| `.pos` | 109.18 MiB | 66.24 MiB |
| `.dic` | 7.83 MiB | 7.67 MiB |
| **Total** | **238.69 MiB** | **195.60 MiB** |

The total is 5.5% above Lucene.NET (185.4 MiB) and 2.1% above Tantivy (191.5 MiB). The implicit
side structures account for about 9.3 MiB of the remainder.

Migration of a frozen 4.1.0 index (loose and compound) preserves every term's documents,
frequencies, positions and payloads, and pinned term, phrase, Boolean, prefix, fuzzy and range
queries return bit-identical scores before and after. Interrupted migrations leave the source
unchanged and resume or abandon cleanly.

## Rationale

Items 1 and 2 remove 43 MiB without changing what an index can answer, so they need only the
format generation and migration that ADR025 already provides. Item 3 changes which queries an
index can serve, so it waits for a design that records field usage in the index and fails with a
clear error, rather than defaults that fail at query time.

## Consequences

- 5.0 indexes cannot be read by 4.x.
- A 4.x index must be migrated before a 5.0 writer opens it.
- `IndexOutput.WriteVarInt64` and `IndexInput.ReadVarInt64` are public.
- Stored fields keep their 4.x size and write speed under the default policy.
- The 5.0 work is tracked in #146.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-02 | Proposed | Original proposal recorded. | #145, #146 |
| 2026-12-10 | Accepted | Accepted as built: postings version 5 and migration; side structures moved to a field-usage decision; default Deflate codec moves to the Optimal level after the stored-field benchmarks. | #146 |
| 2026-12-11 | Amended | Default Deflate codec kept at the Fastest level: the Optimal level's flush and merge cost outweighed its size gain; the trade-off is documented. | #146 |
