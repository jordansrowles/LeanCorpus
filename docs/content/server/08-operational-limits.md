# Operational limits and preview limitations

`ServerCoreOptions` bounds bulk-operation count, document bytes, result count,
query-string input characters, parser tokens and syntax nodes, query depth and
clauses, wildcard and regular-expression pattern length, phrase token-graph
edges, traversal steps, paths and compiled output, fuzzy edit distance, phrase
slop, inspection output, idempotency retention, commit intervals and refresh
intervals. Structured and query-string clauses share the request clause and
depth budget. The reference host also applies a maximum HTTP request body size.
Limits apply after request decompression.

Community Server 1.0.0-preview.1 is deliberately single-node: one shard, no replicas, local consistency and local persistence. Memory and LocalFsync are the supported write durability requests. Replica, Quorum and Replicated are explicit unsupported capabilities and return typed failures.

Search features have their own limits: aggregations and buckets, highlight fields, the rescore window, suggestions, rank-evaluation queries, open search sessions and their keep-alive, multi-get and delete-by-query sizes, and analyse text and tokens. Long-running operations are limited by `MaximumConcurrentOperations`, `MaximumQueuedOperations`, `MaximumQueuedOperationsPerIndex` and `MaximumRetainedOperations`; see [Operation queue](#operation-queue). Cluster administration and vector-graph inspection are typed unsupported operations.

Health is degraded after a physical commit, observer notification or installation failure while the last committed generation remains readable, and unhealthy when an installation rollback leaves the local runtime unusable. Observer failures are diagnostic state separate from physical commit failures and do not undo a durable receipt. Readiness stays true for the former state and becomes false for the latter or while the server is draining.

Each local index has one physical runtime owner. A request admitted before shutdown
keeps its runtime lease through its required commit and refresh; shutdown rejects
new work and waits for admitted operations before releasing the writer and mapped
files. If a caller disposes a cached handle directly, a later store open waits for
that instance's terminal close and creates a replacement. A failed close remains
owned by the store and blocks a second writer from opening beside it.

Successful writes return a versioned local write token. A search can request ReadYourWrites with that token, which waits for the token's local commit and refreshes the readable generation. Primary maps to Community's sole local copy. Refresh remains an independent visibility choice.

The reference host enables request decompression and response compression. On .NET 10 it offers Brotli and gzip response compression; on .NET 11 it offers zstd where negotiated. Compression does not bypass body, bulk or document limits.

Every interval and wait is positive and at most 24 days: `CommitInterval`, `RefreshInterval`, `MaximumConsistencyWait`, `ShutdownTimeout`, `MaximumScanDuration` and `TelemetryInterval`. In configuration a number alone means days, so write `00:00:05` for five seconds.

A structured phrase has at most `MaximumPhraseTokens` terms, as a phrase in a query string does.

## Wildcard and regular-expression admission

| Setting | Default | Meaning |
| --- | ---: | --- |
| `MaximumWildcardPatternChars` | 4,096 | UTF-16 characters admitted in a wildcard pattern or a structured prefix |
| `MaximumRegexpPatternChars` | 4,096 | UTF-16 characters admitted in a regular-expression pattern |
| `MaximumRegexpComplexity` | 4,096 | Existing regular-expression parser/complexity admission limit |
| `MaximumWildcardExpansions` | 1,024 | Distinct matching dictionary terms admitted for one wildcard or prefix clause |
| `MaximumRegexpExpansions` | 1,024 | Distinct matching dictionary terms admitted for one regular-expression clause |

All pattern and expansion settings must be positive. Both structured queries and
query strings retain the configured expansion limit in their compiled Core query.
Wildcard prefix optimisations, nested Boolean/constant-score queries and span
wrappers preserve that limit. Core admission counts distinct matching terms
across the searcher's immutable segment dictionaries, aborting at the first
excess admission without scanning the remaining matches. The check happens
before scoring or streaming any result. A failure returns `query_too_complex`
with no partial response. Cancellation and search deadlines remain independent.

Successful bounded queries perform an admission traversal before the existing
scoring traversal. Direct Core constructors without an explicit limit keep
trusted unbounded execution. Explicit limits are available on `WildcardQuery`,
`PrefixQuery` and `RegexpQuery`; Core reports `QueryExpansionLimitException`.
The reference host reads these settings under the `LeanCorpus:` configuration
prefix.

## Operation queue

| Setting | Default | Meaning |
| --- | ---: | --- |
| `MaximumConcurrentOperations` | 2 | Operations running at once across the server |
| `MaximumQueuedOperations` | 64 | Operations waiting to run across the server |
| `MaximumQueuedOperationsPerIndex` | 8 | Operations waiting on one index |
| `MaximumRetainedOperations` | 500 | Operation records kept in `operations.json` |

A start call over either queue limit is refused with `operation_queue_full`
(HTTP 429, gRPC `ResourceExhausted`), marked retryable, and nothing is
recorded. A start that cannot be written to `operations.json`, for example
because the disk is full, is refused with retryable `operation_store_unavailable`
(HTTP 503, gRPC `Unavailable`) and the operation never runs. Finished operations
count only towards the retention limit.

## Sign-in rate limiting

Studio sign-in is limited per client address and in total, before any password
is checked, so one address cannot try many user names or tie up password
hashing. These settings live under `LeanCorpus:Security`.

| Setting | Default | Meaning |
| --- | ---: | --- |
| `SignInAttemptsPerWindow` | 10 | Attempts one client address may make per window, across all user names |
| `SignInWindow` | 1 minute | The fixed window for the per-address limit |
| `MaximumConcurrentSignIns` | 4 | Sign-ins checked at once across the server |
| `MaximumFailedSignIns` | 5 | Failures before Identity locks a user out |
| `LockoutDuration` | 5 minutes | How long a locked-out user stays locked |

A refused attempt returns HTTP 429 with `Retry-After` and is audited as
`rate_limited`. A wrong password and a locked account show the same message, so
the page does not reveal which user names exist; the audit log records
`invalid_credentials` or `locked_out`. An administrator can end a lockout from
the Users page (Unlock) or by setting a new password. Anyone who can reach the
sign-in page can lock an account, the last administrator included, for
`LockoutDuration`; if no other administrator is available, wait for it to pass.
Keep the default loopback listeners, or limit who can reach the sign-in page,
when that matters. Behind a reverse proxy, configure forwarded headers so the
client address is the caller's, not the proxy's.

## Audit log delivery

Audit records are queued in memory and written by a background writer, so
requests never wait on the audit disk. When a write fails, the writer keeps the
records, retries with a backoff of up to five seconds, and keeps at most
`MaximumPendingAuditRecords` (100,000) records pending; beyond that it drops the
oldest records of callers who are not signed in first, then the oldest of the
rest. Records still pending when the server stops are lost. Losses are counted
by the `leancorpus.server.audit.lost` metric, write failures by
`leancorpus.server.audit.write_failures`, and the Studio audit page shows a
warning while records are pending or have been lost. A host that does not run
hosted services, or a record published after the writer has stopped, is written
inline; if that write fails the record is lost and counted, and the request is
unaffected. A batch that fails part-way is cut back before its retry; if that
also fails, the retry can repeat lines, so delivery is at least once. The audit
log is therefore best-effort evidence, not a transactional record of every
request.

A running server removes records older than `AuditRetention` at start-up and
every hour. Writing a trimmed file again needs free space for the part that is
kept, at most `MaximumAuditFileBytes`. If a file cannot be changed, the server
logs a warning and tries again a minute later.

## Admin UI over code-registered indexes

`LeanCorpus.Server.AdminUI.DI` parses query strings with the same depth, clause,
graph-path and phrase limits as structured queries, and charges the parsed
clauses to the request's `MaximumQueryClauses` budget. A query string over a
limit is refused with `query_too_complex`.

## Not in 1.0.0-preview.1

These are known gaps for the preview, not planned behaviour:

- **Per-index engine settings.** Every index uses the server's engine settings,
  from `LeanCorpus:Defaults` or `ServerCoreOptions.EngineProfile`. Index
  settings cover the refresh and commit intervals, the default field and the
  query clause limit only.
- **Telemetry export.** The server can collect its own readings in memory
  ([Telemetry](10-telemetry.md)) but configures no exporter; a host adds
  OpenTelemetry and an OTLP exporter itself.
- **Closing and opening indexes.** There is no close or open API. An index is
  open while it is registered; delete it to release it.
- **Qualification evidence.** `LeanCorpus.Server.Client` is marked AOT-compatible and
  built with the trimming and AOT analysers, but no publish-and-run Native AOT
  gate covers it yet. Studio's browser suite runs on Linux only.
