---
adr: ADR055
title: "Store and commit telemetry is one explicit, bounded contract"
date: 2026-12-01
last-updated: 2026-12-31
status: Accepted
version-added: v4.1.0
summary: "Commit phases, durability fan-out, compound packing, publication and the reopen durability baseline are observed through writer-owned diagnostics, a permanent checkpoint vocabulary and low-cardinality instruments on the existing meter."
areas: [store, index, diagnostics, durability]
extends: [ADR029]
relates-to: [ADR024, ADR027, ADR054]
---

# ADR055: Store and commit telemetry is one explicit, bounded contract

- **Date:** 2026-12-01
- **Status:** Accepted

## Context

The durability spikes behind Discussion #95 and the #61 Store work showed that wall-clock commit
times compare badly across machines, while structural effects compare well. Compound files, for
example, reduce the number of files a durable commit flushes by roughly the same proportion on
every host, even when total commit time does not improve. Answering those questions needed
branch-only instrumentation each time: total commit time, a sync-time aggregate and process-wide
`FileSystemDiagnostics` counters could not say how much of a commit was packing, data-file
persistence, publication or the one-time baseline after a reopen.

Later work also needs a shared vocabulary. Chaos testing (#126) must block, fault or interrupt the
Store at the same semantic boundaries that diagnostics describe, rather than at failpoints of its
own.

## Decision

Use `LeanCorpusTelemetry` for meter, operational and investigation subscriptions. Scopes now report the producer informational version without build metadata. Remove metric filters on `index.legacy_segment_count`. The segment count and inspection span remain available. The versioned inventory in `.config/devops/telemetry-contract.json` owns the published tables.

### Writer-owned commit diagnostics

Every commit-publishing operation (`Commit`, `PrepareCommit`, publishing a prepared commit,
`Compact` and `ForceMerge`) runs with one explicit diagnostics context owned by the holder
of the commit lock. Code that does the work receives it directly. `AsyncLocal` is not used, so evidence is not
lost when work moves between threads.

The context records, in protocol order, the phases `Flush`, `ApplyDeletes`, `Merge`,
`MetadataPreparation`, `DurabilitySelection`, `DataFilePersistence`,
`PrePublicationDirectoryPersistence`, `MarkerWrite`, `MarkerPersistence`, `Publication`,
`PostPublicationDirectoryPersistence` and `Cleanup`. A phase the operation does not perform is
`NotApplicable`, never a zero. A failure closes the open phase as `Failed`, marks the phases the
operation would still have performed as `NotReached`, and keeps everything that completed.

`IndexWriter.LastCommitDiagnostics` exposes the result as a public, immutable record. It reports:

- durability candidates (files and bytes selected) separately from persistence requests (made,
  succeeded, missing, bytes and time), so object fan-out and byte volume can be compared;
- the pre- and post-publication directory barrier results, including `Unsupported` and
  `SkippedUnsupported` on volumes that cannot persist directories;
- compound packing completed during the operation separately from packing completed by background
  flushes and merges since the previous operation, from an explicit per-writer accumulator;
- the reopen durability baseline (ADR029): the generation opened, whether a baseline was required,
  the inherited files examined and registered, and whether this operation persisted it;
- process-wide retry deltas, documented as an upper bound because other indexes can contribute.

An operation that ends without writing a commit marker, such as a compaction with nothing to merge,
does not replace the previous diagnostics.

### Permanent checkpoint vocabulary

A public `StoreCheckpoint` enumeration names the Store's semantic boundaries:
`SegmentFilesComplete`, `CompoundTemporaryClosed`, `CompoundPublished`,
`CompoundLooseMembersDeleted`, `DurabilityCandidatesSelected`, `DataFilesPersisted`,
`CommitMarkerTemporaryWritten`, `CommitMarkerTemporaryPersisted`, `BeforeCommitPublication`,
`AfterCommitPublication`, `AfterPublicationDirectoryPersist` and `CommitReturned`. Reaching a
checkpoint performs no filesystem work, carries no file identity and never changes ordering.
Checkpoints are reported to an explicit, internal sink, not as one tracing span each; the
enumeration is public because the Store trace reports it. A prepared commit's
pending-marker rename is timed as `Publication` but does not reach the publication checkpoints,
because readers cannot observe it.

The vocabulary is permanent. A new value needs evidence that it is a stable product boundary.
Chaos tooling consumes these checkpoints through internal test seams and does not redefine them.

### Store snapshots and the bounded trace

`MMapDirectory.CaptureDiagnostics` returns a point-in-time `StoreDiagnosticSnapshot`: inputs opened
through the directory, the mappings and shared slices they hold, operation leases, file leases,
pending deletes, tracked files, the directory persistence capability this process has observed
(`Unknown`, `Supported` or `Unsupported`, without probing) and process retry totals. With
`IncludeFiles`, each physical file is listed with its leases, pending-delete state, mapping owners,
shared slices and mapped bytes, so a compound container's member slices appear under its single
mapping. Paths appear only with `IncludePaths`. `IndexWriter.CaptureStoreDiagnostics` adds the last
commit, the reopen baseline and the trace.

A snapshot is observational. The directory's tracked inputs and the lifetime registry are each
copied under their own lock with field reads only; grouping and formatting happen after the locks
are released, and no filesystem work happens during capture.

`IndexWriterConfig.StoreTraceLevel` selects how much the writer keeps. `Summary`, the default, keeps
only the last commit and passes no sink, so flushes, packs and merges do no extra work.
`Checkpoints` keeps a 512-entry ring of checkpoints from commits, flushes, packs and merges, with the
number dropped. `Verbose` adds one event per data file a durable commit persists, with its name, size
and time. The ring is bounded; there is no unbounded event history.

### Low-cardinality instruments

Store and commit instruments live on the existing `Rowles.LeanCorpus` meter. No second meter is
introduced. Tags take bounded values only: phase and operation names, `target` (`file`,
`directory`), `result` (`success`, `failure`, `unsupported`, `skipped_unsupported`), `origin`
(`flush`, `merge`, `migration`) and `durable`. Paths, file names, segment IDs, generations,
exception messages and machine identity never become tags; they belong in diagnostics and evidence.
Recording points are coarse (one phase, one physical persistence request, one compound pack) and
instruments do no work without an enabled listener.

Below the commit, the Store reports logical inputs by kind (`mapped` or `shared_slice`), physical
mappings and mapped bytes, mapping creation time, disposals that waited for operations to drain,
file leases, deletes by result and deferrals, retries by operation, and buffered outputs with their
bytes, buffer flushes and preallocation. Cost rules decide how each is measured:

- Nothing is recorded per primitive read or write. Bytes read are not counted at all, because reads
  are pointer reads from a mapping; the mapped footprint is reported instead.
- The file lifetime registry lock is timed only when an acquisition actually waits (`TryEnter`
  first). Hold time costs two timestamps per acquisition, so it is recorded only during
  `FileSystemDiagnostics.BeginDetailedMeasurement()`, as are read-session and lease-acquisition counts.
- Current lease, pending-delete and tracked-file totals are observable gauges, computed only when a
  listener collects. The registry list is copied under its lock and each directory is read under its
  own, so collection never holds both and never touches the filesystem.
- Output sizes need one length query per close and are read only when a listener wants them.

Every instrument on the meter is listed with its kind, unit, tags, level, recording point and cost in
the observability instrument inventory. An architecture test fails when an instrument is added
without an entry, when an entry names a missing instrument, or when one name is registered with two
kinds or units.

Metric names and descriptions do not claim more than the protocol establishes. A completed durable
commit means LeanCorpus's durable commit path finished, not that the data survives every physical
power loss.

### Activities, signal levels and sampling

LeanCorpus has two activity sources. `Rowles.LeanCorpus` is operational: one span per search, flush,
merge, commit, recovery or maintenance operation, safe to export alongside the meter.
`Rowles.LeanCorpus.FileSystem`, which the Store measurement work introduced, is for investigation
only: one span per physical file or directory operation, mapping and retry. It stays a separate
source so that subscribing to normal tracing never brings that volume with it, but it follows the same
conventions rather than forming a second telemetry layer.

Span names are `leancorpus.<area>.<operation>` with `search`, `index` or `store` as the area; the
search span itself is `leancorpus.search`. Every investigation span starts with `leancorpus.store.`. Tag keys and event names carry a namespace
(`search`, `index`, `store`, `packed_bkd`, `filesystem`, `operation`, or OpenTelemetry's
`exception`), and `operation.succeeded` is the shared outcome tag for maintenance operations. Unlike
metric tags, span tags may identify segments, generations, files and paths, because a span records one
operation. Spans are started only through named constants, every span is listed in the observability
activity inventory, and an architecture test enforces the naming rules and the inventory.

The operational signals are the meter and the `Rowles.LeanCorpus` source. Detailed measurement, the
`Checkpoints` and `Verbose` Store trace levels, Store snapshots, the investigation source and
benchmark Store evidence are investigation tools.

LeanCorpus never samples by itself. Spans are created only when a listener's sampler asks for them,
so the application's tracer configuration decides and child spans follow their parent. Metrics are
never sampled; their cost is controlled by instrument level. The Store trace and snapshots are
bounded, not sampled: the trace is a fixed ring that counts what it drops.

### Overhead and benchmark evidence

The explicit `store-telemetry` benchmark suite measures each new recording point with no listener,
with a metrics listener and with detailed measurement, so the disabled-path cost can be compared
across commits and the observation cost against it.

Filesystem results mean little without the machine that produced them. Every managed benchmark run
writes a versioned `environment.json` beside `run.json`: source state, target framework and SDK, operating
system, processors and memory, the filesystem and volume holding the benchmark data, virtualisation
and runner metadata. A value that cannot be determined is written as `unknown`, never omitted.
Observations nest as environment instance, launch, workload cell and observation:
`environmentInstanceId` names one machine allocation (an explicit
`LEANCORPUS_ENVIRONMENT_INSTANCE_ID`, otherwise a hash of the Linux machine and boot IDs, otherwise
the launch itself), so repeated launches on one allocation are not treated as independent samples.

Benchmarks that commit may also write Store evidence records: per workload cell, the commit
diagnostics, a lifecycle label derived from them (`fresh`, `reopened-first`, `reopened-steady`,
`reopened`) and filesystem counter deltas. They are written outside the measured region and
schema-checked by DevOps, which fails the run on a malformed record. The lifecycle label belongs to
the benchmark; Core reports only the facts it is derived from. The explicit `storage` suite selects
the existing Store benchmarks together.

## Rationale

- An explicit context is the only correlation that survives detached flushes and thread changes;
  one small allocation per commit is negligible next to the commit itself.
- Separating selection from execution, and objects from bytes, is what made the spike findings
  reproducible. Folding them into one sync time would lose exactly that signal.
- Explicit `NotApplicable` and `NotReached` states stop a missing phase from reading as a fast one.
- Attributing packing through a writer accumulator avoids a fragile global observer and states
  plainly when packing cost was paid outside the measured commit.
- Reusing the existing meter keeps one OpenTelemetry source for applications to subscribe to.

## Consequences

- `IndexWriter` gains `LastCommitDiagnostics` and the `Rowles.LeanCorpus.Diagnostics` namespace
  gains `CommitDiagnostics` and its supporting public types.
- `DirectoryFsync.Sync` returns the platform result so callers with explicit diagnostics can record
  unsupported directory persistence instead of hiding it.
- The commit activity gains `index.commit.durable`, `index.commit.compound`, `store.kind`,
  `index.commit.succeeded` and, on failure, `index.commit.failed_phase` tags.
- `MMapDirectory` gains `CaptureDiagnostics`, `IndexWriter` gains `CaptureStoreDiagnostics`, and
  `IndexWriterConfig` gains `StoreTraceLevel`.
- Outputs created through `CreateOutput` and inputs opened as independent slices outside the
  directory are not tracked by the directory, so a snapshot does not list them; the process-wide
  instruments still count them.
- `FileSystemDiagnosticsSnapshot` gains `ReadSessionCount` and `LifetimeLeaseAcquisitionCount`.
- Existing maintenance instruments are now documented. One, `leancorpus.index.position_contract.legacy_segments`,
  predates the policy and tags its own segment count; it is left unchanged for compatibility.
- Durable commits now read each candidate's length during selection rather than after its flush;
  the set of files flushed and the bytes reported are unchanged.
- Benchmark runs gain `environment.json` and, where a benchmark writes them, `store-evidence/*.ndjson`
  records. These are evidence formats with their own schema versions, not index formats.
- The investigation source's spans are renamed to `leancorpus.store.*`, with `store.*` tags and the
  persistence metric's `result` values. Operational tags `query.type`, `runtime.id` and
  `close.duration_ms` become `search.query_type`, `index.runtime.id` and
  `index.runtime.close_duration_ms`, and the filesystem failure and swallowed-exception events use
  `filesystem.retry_count`, `filesystem.elapsed_ms` and `operation.context`. Merges now emit the
  documented `leancorpus.index.merge` span and record the merge instruments, and the unused
  `add_document` and `analyse` span names are removed.
- No index format, codec or commit metadata changes; no migration is required.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-01 | Accepted | Original decision accepted. | `5.0/store-telemetry` |
| 2026-12-31 | Clarified | The commit lock and not the write lock is held from start to end, so the `Flush` phase includes waiting without the write lock (ADR061). | 4.5.0 |
