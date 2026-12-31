---
adr: ADR-S010
title: "Runtime telemetry collection"
date: 2026-12-07
last-updated: 2026-12-10
status: Proposed
version-added: vNext
summary: "Lets an administrator switch in-process telemetry collection on and off while the server runs, with no restart or index reopen, keeping bounded in-memory history and span summaries; off by default and separate from any export."
areas: [server, diagnostics, telemetry, security]
depends-on: [ADR-S002, ADR-S008]
relates-to: [ADR-S006, ADR-S007]
---

# ADR-S010: Runtime telemetry collection

## Context

The engine publishes metrics through the `Rowles.LeanCorpus` meter and spans through the `Rowles.LeanCorpus` and `Rowles.LeanCorpus.FileSystem` activity sources. Its per-index readings go through the `IMetricsCollector` a writer or searcher receives when it opens. The Server publishes its own `Rowles.LeanCorpus.Server` and `Rowles.LeanCorpus.Server.Security` meters. Until now nothing in the Server listened, and Server indexes had no collector, so an operator had no view of latency, commits or merges without attaching external tools. Collection costs something on hot paths, so it should only run when someone wants it, and turning it on must not need a restart or an index reopen.

## Decision

Sessions snapshot exact optional meter names at open. Security registers its process-wide meter through composition. The public search histogram has no index label. Only active sessions record duration_by_index under existing history limits. Request spans use leancorpus.server.request followed by a stable lower-case operation token. History retains the physical scope version even where it remaps the private meter name.

**Off by default.** A new server collects nothing. An administrator switches collection on and off at run time over REST (`POST /v1/diagnostics/telemetry:enable` and `:disable`), gRPC (`DiagnosticsService.SetTelemetry`) or Studio.

**No reopen.** Every index the Server opens receives one shared switchable collector, installed beside any collector the engine profile configured, never instead of it. While off, it forwards to the no-op collector, so each engine call is one volatile read. Switching on points it at a meter collector; switching off points it back. That collector records on a private meter, created by the Server's own `IMeterFactory` under a name outside the `Rowles.LeanCorpus` prefix, and the session reports its series under `Rowles.LeanCorpus`. The listener ignores the engine collector's instruments on the shared `Rowles.LeanCorpus` meter, so a host that configured its own `MeterMetricsCollector` and exports that meter sees each engine reading once, and so does Studio. Writer and searcher configurations keep the same collector across commits and refreshes, so indexes never reopen.

**Listeners only while on.** Switching on attaches a `MeterListener` to the LeanCorpus meters and an `ActivityListener` to the LeanCorpus activity sources. Instruments created before then are picked up, because the listener reports existing instruments when it starts. Switching off disposes both. Health, readiness, statistics, inspection, the slow-query log and search analytics stay always on and are not part of the switch.

**Bounded history.** Readings are aggregated per series into fixed intervals (`TelemetryInterval`, default 10 s) and kept for `TelemetryRetention` (default 1 h). A series is an instrument plus a fixed set of tag names (`index`, `operation`, `outcome`, `result`, `kind`, `phase`, `reason`, `route`, `code`, `type`, `state`, `origin`, `target`, `durable`, `directory`); other tags are ignored. Each instrument has at most 64 series, after which further tag combinations share one `other` series. At most `MaximumTelemetrySeries` series exist (default 512); readings for more are counted as dropped. Counters keep the interval sum, up-down counters the running total, observable instruments the last value, and histograms the count, sum, range and approximate percentiles from fixed exponential buckets. Memory is constant per series and reported as a budget. Recording does not lock or allocate; only creating a series, closing an interval and reading take a lock.

**Span summaries only.** The most recent `MaximumTelemetryTraces` spans (default 2,000) are kept as summaries: source, name, timing, status, error type, index name and identifiers. Other span tags, which may hold query text or document values, are never read. The Server starts one span per request, except health probes and telemetry reads, and only while something listens. The request span starts outside the async part of the request, so engine spans the request causes are its children, and an engine span's summary takes its index name from the nearest ancestor that has one. Storage spans (`Rowles.LeanCorpus.FileSystem`) are collected only when the host sets `TelemetryStorageSpans`, because reader refresh produces them continuously. Each collected source has its own ring with an equal share of `MaximumTelemetryTraces`, so a busy source cannot evict request spans. The listener's sampling decision never lowers another listener's, so a host's own tracing keeps working.

**Persistence and host control.** The switch is stored in `telemetry.json` in the data root, written atomically, separate from the registry so the registry format does not change. A restart restores it before any index opens; history is never back-filled. The file is a preference, so one that cannot be read or understood does not stop the server: collection starts off, the host logs a warning, the status reports it in `StateWarning`, and the next switch rewrites the file. A host can forbid collection with `AllowTelemetry = false`: the switch then reports that the host does not allow it, refuses to switch on, and ignores a recorded on state.

**Access.** Reading the switch and the readings needs the Operator role (`ReadTelemetry`); switching needs Administrator (`EnableTelemetry`, `DisableTelemetry`), and both are audited. Span summaries need Administrator (`ReadDiagnostics`): an Operator can already list indexes and read series tagged by index, but span names and trace and span identifiers show the engine's internal call structure and correlate individual requests, which is diagnostic detail beyond the Operator role. Successful reads are not audited unless the host audits reads, since Studio polls them. A read while off returns a normal response with `Enabled = false`, not a failure.

## Consequences

Operators get latency, request, commit, merge and audit views in Studio without external tools, at no cost while off. Meters and activity sources are process-wide, so a process hosting more than one server collects the readings of all of them. The engine reports search latency only from some search overloads; the Server's search histogram covers successful searches across indexes. Only the session projection retains index names. Exporting data out of the process (OTLP) remains a separate, later decision; it can attach its own providers to the same sources independently of this switch.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-07 | Proposed | Original decision proposed with runtime telemetry. | Uncommitted |
| 2026-12-10 | Amended | Engine readings are collected on a private session meter, so a host meter collector is never counted twice. | Implementation review |
| 2026-12-10 | Amended | An unreadable `telemetry.json` starts the server with collection off and a warning, instead of stopping it. | Implementation review |
| 2026-12-10 | Amended | Request spans parent engine spans; storage spans are opt-in; each source keeps its own share of span summaries. | Implementation review |
