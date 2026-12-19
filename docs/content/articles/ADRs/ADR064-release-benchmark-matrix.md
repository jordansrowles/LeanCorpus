---
adr: ADR064
title: "Release benchmark matrix"
date: 2026-12-18
status: Accepted
version-added: v4.2.0
summary: "One harness is compiled against each published package and run once per version on one host, with Lucene.NET first and last as the drift control."
areas: [performance, testing, devops]
relates-to: [ADR030, ADR045, ADR055]
---

# ADR064: Release benchmark matrix

- **Date:** 2026-12-18
- **Status:** Accepted

## Context

LeanCorpus has no measurements that compare its releases. The existing suites
reference the source tree, so they only measure the version they live in, and
results from different months used different hosts, corpora and fixtures.

## Decision

1. **Published packages only.** `Rowles.LeanCorpus.ReleaseBenchmarks` takes an
   exact NuGet version as a build property. `Rowles.Text.ReleaseBenchmarks`
   does the same for the standalone analysis package. These two projects are
   the only ones allowed to override a centrally managed package version. Each
   version has its own lock file.
2. **One source.** Every version compiles the same scenarios against the public
   API. The only conditional code covers 1.x, where `IAnalyser` returns a list
   and force merge is absent. A scenario a version cannot run is reported as
   `not-supported`, never as zero.
3. **Defaults as shipped.** Each version runs with its own default
   configuration. A changed default is part of what a release delivers.
4. **One process per cell.** Each version and scenario pair runs in a fresh
   process. BenchmarkDotNet provides warm-up, iterations and statistics. The
   matrix runs once on a dedicated host and is not averaged over several runs.
5. **Drift control.** Lucene.NET runs first and last. Any measurement that moves
   by more than 5% between the two passes is listed in the results, and the
   affected scenarios are rerun before publication.
6. **Verified work.** Writers must return every sampled document with its
   stored fields. Queries must return results. The top ten stored IDs are
   recorded, so a changed answer is visible beside the changed timing.
7. **Resume by identity.** An interrupted run reuses finished cells only when
   the harness commit, corpus hash and query hash are the same.

## Rationale

Compiling one source against each package keeps the workload identical, which
separate adapters or old checkouts would not. Defaults are what users get after
an upgrade. Repeating the whole matrix would multiply days of host time and
still not detect slow host drift, which the two control passes do directly.

## Consequences

- Only compare results that share a harness commit, corpus, query set and host.
- Adding a release means one entry in `release-matrix.json` and one lock file.
- The update scenario changes 200 documents. Several releases spend between 0.1
  and 0.6 seconds on each update whatever the index size, so a workload
  proportional to the corpus would not finish.
- LeanCorpus before 3.1.1 can drop stored fields when another library leaves
  set flags in the shared array pool. The harness clears those arrays before
  each timed ingest for every engine, so the defect does not decide the result.
- Results describe one corpus, one host and one embedding process. They are not
  a general ranking of search engines.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-18 | Accepted | Original decision recorded. | `./devops benchmark release` |
