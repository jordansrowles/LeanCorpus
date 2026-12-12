# Telemetry

The server can collect its own metrics and span summaries in memory while it runs. Collection is off by default, and an administrator switches it on and off without restarting the server or reopening indexes ([ADR-S010](../articles/ADRs/Server/ADR-S010-runtime-telemetry-collection.md)).

Telemetry is separate from the always-on views: health, readiness, index statistics, inspection, the slow-query log and search analytics work whether or not it is on.

## Switching collection on and off

| Action | REST | gRPC | Role |
| --- | --- | --- | --- |
| Read the switch | `GET /v1/diagnostics/telemetry` | `DiagnosticsService.GetTelemetryStatus` | Operator |
| Switch on | `POST /v1/diagnostics/telemetry:enable` | `SetTelemetry` with `enabled: true` | Administrator |
| Switch off | `POST /v1/diagnostics/telemetry:disable` | `SetTelemetry` with `enabled: false` | Administrator |
| Read the readings | `GET /v1/diagnostics/telemetry/series` | `GetTelemetrySeries` | Operator |
| Read recent spans | `GET /v1/diagnostics/telemetry/traces` | `GetTelemetryTraces` | Administrator |

In Studio, the Telemetry page (`/studio/telemetry`) shows the switch to Operators and Administrators, and the Enable and Disable buttons to Administrators. While collection is on, the page shows request latency by operation, search latency by index, every collected series and, for Administrators, the most recent spans. It refreshes every 10 seconds while open.

Switching is audited as `EnableTelemetry` or `DisableTelemetry`. Reads are polled, so a successful read is audited only when the host audits reads. Reading while collection is off returns a normal response with `enabled: false` and no readings.

The choice is stored in `telemetry.json` in the data root and restored when the server starts, before any index opens. The readings themselves are never persisted: switching off, or restarting, clears them.

The file is a preference, not index data. If it cannot be read, holds invalid JSON or has an unknown format version, the server still starts, with telemetry off. The host logs a warning, and the status carries it in `stateWarning` until an administrator next switches telemetry on or off, which rewrites the file. `stateWarning` is omitted when there is nothing to report.

~~~json
{
  "enabled": true,
  "allowedByHost": true,
  "collectingSinceUtc": "2026-12-07T09:30:00+00:00",
  "intervalMilliseconds": 10000,
  "retentionMilliseconds": 3600000,
  "series": 23,
  "maximumSeries": 512,
  "droppedReadings": 0,
  "traces": 140,
  "memoryBudgetBytes": 11300864
}
~~~

## What is collected

Server Core listens to engine and Server meters while collection is on. Security registers its own meter through `AddLeanCorpusServerSecurity`. Direct hosts add exact optional names to `ServerCoreOptions.AdditionalTelemetryMeterNames` before opening the server. Registration never enables collection. The limit is 16 names of up to 255 characters each.

Request spans use `leancorpus.server.request.<operation>`, for example `leancorpus.server.request.list_indexes`. REST and gRPC series carry the producer's meter version and span summaries carry the source version. In JSON the optional fields are `meterVersion` and `sourceVersion`. Studio displays these alongside the scope name.

The active session records `leancorpus.server.search.duration_by_index` for Studio under the usual retention and series limits. This projection stays local to that Server instance. Public meters are process-wide and omit index names.

The following scopes provide the readings.

| Source | Examples |
| --- | --- |
| `Rowles.LeanCorpus` | commit, flush and merge durations, cache hits, vector search |
| `Rowles.LeanCorpus.FileSystem` | file syncs, mappings, persistence |
| `Rowles.LeanCorpus.Server` | `leancorpus.server.request.duration` by operation, `leancorpus.server.search.duration` across indexes, request, bulk and failure counts |
| `Rowles.LeanCorpus.Server.Security` | audit records lost or not written |

Spans come from `Rowles.LeanCorpus.Server` and `Rowles.LeanCorpus`. The server starts one span per request, except health and readiness probes and telemetry reads, and the engine spans a request causes, such as a commit or a search, are its children in the same trace. A span is kept only as a summary: source, name, start, duration, status, error type, index name and trace identifiers. An engine span takes its index name from the request span above it. Other span tags, which may contain query text or document values, are never read.

Storage spans from `Rowles.LeanCorpus.FileSystem` (file opens, mappings and reads) are kept only when the host sets `TelemetryStorageSpans`. Reader refresh opens the latest commit's files on every poll, so on an idle server with a few indexes they arrive at hundreds per second. Storage metrics are collected either way. Each collected source keeps its own share of `MaximumTelemetryTraces`, so a busy source cannot push request spans out.

Studio lists the newest request first with the spans it caused indented under it.

### What the request and search instruments count

| Instrument | Counts |
| --- | --- |
| `leancorpus.server.requests` | Every request the server receives, tagged by `operation`, including refused and failed ones |
| `leancorpus.server.request.duration` | The time from receiving a request to its response, tagged by `operation` |
| `leancorpus.server.search.duration` | Successful searches across indexes, including sorted, faceted, highlighted and paged searches |
| `leancorpus.search.count`, `leancorpus.search.duration` | Engine searches through the plain top-N entry point only. Searches with sorting, cursors, search options or ranking use other engine entry points and are not counted here, so these usually read lower than the server instruments |

Use `leancorpus.server.search.duration` for search latency through the server, and `leancorpus.server.requests` with `operation=Search` for how many searches arrived.

For streamed responses, the request duration and span cover setting the stream up, not reading it: a scan (`OpenScan`, and REST and gRPC `Scan`) and an operation watch (`Watch`) end their measurement once the stream is open. A gRPC `Ingest` stream records one `Bulk` request per batch.

## Readings

Readings are grouped into series: one instrument with one combination of kept tag values. The kept tags are `index`, `operation`, `outcome`, `result`, `kind`, `phase`, `reason`, `route`, `code`, `type`, `state`, `origin`, `target`, `durable` and `directory`; other tags are ignored. An instrument has at most 64 series; further tag combinations are counted together in a series whose tag values are `other`.

Each series keeps one point per interval:

| Instrument | Point value |
| --- | --- |
| Counter | The sum for the interval |
| Up-down counter | The running total |
| Observable gauge or counter | The last observed value |
| Histogram | The sum, with count, minimum, maximum and approximate 50th, 95th and 99th percentiles |

Percentiles come from fixed exponential buckets, four per doubling, so they are within about 19% of the true value.

`GET /v1/diagnostics/telemetry/series` accepts `instrument`, an instrument name prefix such as `leancorpus.server`, and `since`, an ISO 8601 time; points before it are left out.

## Limits and memory

| Setting | Default | Meaning |
| --- | ---: | --- |
| `AllowTelemetry` | `true` | When `false`, collection cannot be switched on and a stored on state is ignored |
| `TelemetryInterval` | 10 seconds | Length of one interval; at least 1 second |
| `TelemetryRetention` | 1 hour | History kept; at least one interval and at most 8,640 intervals |
| `MaximumTelemetrySeries` | 512 | Series across all instruments; readings for more are counted as dropped |
| `MaximumTelemetryTraces` | 2,000 | Span summaries kept, newest first, split evenly between the collected sources |
| `TelemetryStorageSpans` | `false` | When `true`, spans from `Rowles.LeanCorpus.FileSystem` are kept as well |

Memory is fixed per series, so the status reports a budget for the series limit: about 11 MiB at the defaults. Recording a reading does not lock or allocate.

## Cost

While off, each engine call to the index collector is one volatile read and no listener is attached, so instruments are not measured. While on, a reading is a few interlocked operations. A local check on a 4-core Linux host through the Server Core pipeline (net10.0, telemetry off and on interleaved over eight rounds) measured a median change of under 1% for term searches and about 5% for small bulk writes, within that host's run-to-run noise. It is an indicative measurement, not a benchmark result.

## Scope

Meters and activity sources are process-wide. A process that hosts more than one server collects the readings of all of them on any server where telemetry is on.

Exporting readings from the process (OTLP) is not part of this switch. A host can add OpenTelemetry with its own exporter for the same meters and activity sources. The Server-level meters (`Rowles.LeanCorpus.Server` and `Rowles.LeanCorpus.Server.Security`) and the engine's maintenance instruments publish whether the switch is on or off. Per-index engine readings, such as commit, merge and flush durations, reach the `Rowles.LeanCorpus` meter only through a collector the host configures in the engine profile, for example `MeterMetricsCollector`; set one to export them independently of the switch. In-process collection records its own copy of those readings on a private meter that no exporter sees, so switching it on never doubles what the host exports.
