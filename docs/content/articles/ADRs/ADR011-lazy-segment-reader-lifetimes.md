---
adr: ADR011
title: "Lazy segment readers use bounded leases and process-wide file lifetimes"
date: 2026-07-21
last-updated: 2026-12-26
status: Accepted
version-added: 2.1.0
summary: "Use bounded lazy segment readers with shared file lifetimes."
areas: [search, store, indexing, concurrency]
---

# ADR011: Lazy segment readers use bounded leases and process-wide file lifetimes

- **Date:** 2026-07-21
- **Status:** Accepted

## Context

`IndexSearcher` previously constructed a complete `SegmentReader` for every
committed segment. Opening 2,700 unmerged Linux-kernel segments took 77.888
seconds and left a 2,905 MB process working set before the first query. The
reader opened term dictionaries, postings, stored fields, norms, field lengths,
deletions, DocValues, and numeric indexes during construction.

Deferring those components creates a file-lifetime problem. A writer may commit
a merge and request deletion of the old files while an older searcher still
needs to open one of them. The existing mapped-input counts belonged to one
`MMapDirectory`, so a writer and searcher using separate directory instances did
not share deletion state.

## Decision

`SegmentReader` is a metadata facade. Direct instances create their heavy state
on first use and retain it privately. An `IndexSearcher` gives all of its facades
one thread-safe LRU cache, bounded by
`IndexSearcherConfig.MaxCachedSegmentReaders`, which defaults to 256, and
`IndexSearcherConfig.MaxCachedSegmentReaderBytes`, which defaults to 256 MiB.
The byte limit weighs each cached state by what it holds in memory, grouped by
reader component and exposed through `IndexSearcher.SegmentReaderCacheMetrics`:
remembered term lookups, norms and lengths, stored-field block metadata and cached
decompressed blocks, term-vector offsets, DocValues tables and presence,
materialised arrays, and held vector and graph arrays. These figures estimate
retained reader resources; they do not represent process working set or RSS.

Files read through a mapping are reported and not weighed. `MappedFileBytes`
covers term dictionaries, postings, stored fields, term vectors, DocValues, BKD
and shape files.
`MappedVectorBytes` covers Float32 vector values and vector-graph level zero
([ADR052](ADR052-float32-vector-graph.md)). Evicting a state frees no mapped
memory the page cache would not keep, but the next query reloads its held
arrays. Weighing mapped files therefore made every query evict and reopen
readers once an index outgrew the limit. `MaxCachedSegmentReaders` still bounds
the number of mapped states.

In a browser a mapping is a copy in WebAssembly memory, so the files behind
`MappedFileBytes` are weighed in their component there.

Cache hits return value-type leases. An entry with an active lease cannot be
evicted. Concurrent operations and cursors may temporarily take the cache over
either bound. Releasing the last lease refreshes the resource estimate and
trims inactive entries by both count and estimated bytes. There is no
segment-count rule that makes warmed heavy states permanently resident. The
metadata facade remains available while its heavy state is evicted and can be
loaded again. Loading occurs outside the cache lock, and concurrent first
access runs one factory. Evicted values are disposed after leaving the cache
lock.

A searcher that `SearcherManager` opens to replace another one takes over the
states that the other has loaded, for each segment whose files are the same: the
checksum of its metadata and the size and last write time of its files have not
changed. A state counts the caches that hold it, and the last one to dispose it
closes its files. Each searcher keeps its own snapshot lease, released after its
cache, so no holder outlives the lease on the files. A state in which a file
could not be opened is not taken over, so a refresh tries that file again.

Deletions belong to a commit ([ADR036](ADR036-commit-scoped-segment-state.md)) and
not to a segment, so the reader facade loads and keeps them, not the shared
state. They stay loaded until the reader closes, and the reported sizes of a
searcher include them. They are not part of the weighed cache limit.

Every top-level segment query holds a lease for the complete operation. A
returned `PostingsEnum` transfers its lease to the cursor's existing shared
disposal guard. This keeps copied cursors, mapped postings, vector readers, and
HNSW vector sources valid until their operation ends.

Each vector field owns one lazy holder for its vector reader, quantised reader,
and HNSW graph. First access to a field is synchronised by that holder, so
initialising one field does not block another field. Successful readers and
graphs are published once and reused; a missing graph is cached, while failed
opens or graph reads remain retryable. Segment state disposes each field's
graph before its vector reader after active operation leases have drained.

Committed segment files are protected by one searcher snapshot lease acquired
from a single directory inventory. A process-wide registry, keyed by canonical
directory and concrete file path, coordinates snapshots, mapped inputs, and
deletion across separate `MMapDirectory` instances. Deletion remains pending
until the final lease is released. Failed snapshot or mapped-input acquisition
does not retain a count.

Opening a searcher still validates the commit, migration markers, segment
metadata, and required logical file presence. Direct `SegmentReader`
construction and explicit segment-list searchers use the same structural check
as committed-index recovery, including metadata-declared vector and HNSW files
for both loose and compound segments. Individual codec headers and corruption
checks occur when their component is first loaded, except exact field-length
sidecars, whose bounded structural validation completes before returning a
facade without retaining decoded value arrays. Writer compatibility checks
remain eager so a writer cannot append to an index that needs migration.
Persisted `IndexStats` load normally. When they are absent, the segment scan is
deferred until `Stats` or scoring first needs it.

DocValues are genuinely on demand again. Snapshot leases replace the eager
workaround that was introduced to avoid a merge deletion race.

## Consequences

- Searcher construction scales with compact segment metadata rather than FSTs,
  postings mappings, norms, stored fields, and DocValues.
- `MaxCachedSegmentReaders` remains a secondary entry-count limit. The byte
  budget evicts heavier states first by LRU order, while the public metrics show
  retained estimates by component. A component remains owned by its state and
  is disposed with that state after active leases end.
- Term dictionaries are read from the mapped file, after their checksum was
  verified on opening. Large dictionaries therefore do not use up the limit.
- Resource estimates use logical compound-member lengths, so accounting does
  not charge every reader for the whole `.cfs` file. Array estimates include
  loaded materialisations; they are conservative guidance for retained cache
  resources, not an exact managed-heap or mapped-page measurement.
- Vector and HNSW first-touch state is isolated per field; one field's cold
  reader or graph load does not serialise other fields. All resources remain
  owned by the segment state and follow its lease-protected disposal lifetime.
- Smaller budgets can increase reader reload and DocValues materialisation
  work. A configured entry count no longer pins all warmed readers when it is
  greater than the active segment count.
- Old searchers remain valid while another directory instance merges and cleans
  up their segments. Obsolete files are removed after all snapshots and mappings
  close.
- After a refresh, the first search loads new segments only. A state shared by
  two searchers is counted by both.
- This decision does not add merge controls.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-07-21 | Accepted | Original decision accepted. | `14c971ccf` |
| 2026-10-03 | Amended | Added a byte-weighted segment-reader cache bound and exposed retained-resource estimates. | `f03538876` |
| 2026-10-08 | Clarified | Required bounded structural validation of field-length sidecars before publishing a reader facade. | `af6aacfa7`, `53b537956` |
| 2026-11-24 | Amended | Float32 vector values and vector-graph level zero are reported as `MappedVectorBytes` and no longer weighed against the byte limit; their held arrays are weighed exactly. Measured under the default 256 MiB on a 553 MB segment: no evictions, graph p95 0.93 ms against 11.0 ms, allocation about 15 KB against 3.6 MB per query. | PR #132 |
| 2026-12-19 | Amended | Postings, stored fields, term vectors, DocValues, BKD and shape files are reported as `MappedFileBytes` and no longer weighed outside a browser; term dictionaries are weighed once, not twice. Measured under the default 256 MiB on a 693 MB index with 20 segments: no evictions against 4.0 per query, common-term queries 3.8 ms against 13.9 ms, allocation 8 KB against 5.1 MB per query. | `4.2/reader-cache-limit` |
| 2026-12-26 | Amended | A refreshed searcher takes over the loaded states of unchanged segments, and deletions moved from the state to the reader. Measured on 400,000 documents in 40 to 70 segments: first search after a refresh 7 ms against 58 ms, allocation for refresh and first search 5.8 MB against 79.6 MB. | 4.4.0 |
| 2026-12-26 | Amended | Term dictionaries are read from the mapped file. Measured with 400,000 documents in 40 segments: opening and one search allocate 8 MB against 60 MB, and with dictionaries larger than the limit a search takes 0.2 ms against 26 ms, with no evictions. Lookups and pattern searches are up to 4% slower. | `ac6339812` |
