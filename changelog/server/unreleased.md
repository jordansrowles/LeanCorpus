# Community Server 1.0.0-preview.1: unreleased

### Works with

- **LeanCorpus Engine Support:** 5.0, in development
- **Client Support:** packages and Studio of the same version
- **.NET Support:** .NET 10 and .NET 11

### Package versions

The Community Server and Studio packages remain unreleased. The Orchard search provider is published separately and has its own [release notes](<../orchard/1.0.0-preview.2 - 2026-12-20.md>).

- `Rowles.LeanCorpus.Server.Abstractions`: `1.0.0-preview.1`
- `Rowles.LeanCorpus.Server.Core`: `1.0.0-preview.1`
- `Rowles.LeanCorpus.Server.AspNetCore`: `1.0.0-preview.1`
- `Rowles.LeanCorpus.Server.Grpc`: `1.0.0-preview.1`
- `Rowles.LeanCorpus.Server.Local`: `1.0.0-preview.1`
- `Rowles.LeanCorpus.Studio`: `1.0.0-preview.1`

### Working towards

- LeanCorpus Community Server / CE (`Rowles.LeanCorpus.Server.Abstractions`, `.Core`, `.AspNetCore`, `.Grpc` and `.Local`): `1.0.0`
- LeanCorpus Server Studio (`Rowles.LeanCorpus.Studio`): `1.0.0`

## Added

- Community Server 1.0.0-preview.1 as a transport-neutral, local single-node HTTP and gRPC server over the LeanCorpus engine. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- Explicit logical-index registration with opaque physical storage IDs, persisted schema and restart recovery. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- Local bulk indexing with independent Memory or LocalFsync durability, refresh control, idempotency replay and version-one write/read tokens. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- Deterministic score and field sorting with validated search-after cursors and an `_id` tie-break. ([1e8e4646b](https://github.com/jordansrowles/LeanCorpus/commit/1e8e4646bf4e00f6cfdb969b0704578c46c5ad73))
- Health and readiness state for local commit, installation and runtime failures. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- Atomic committed snapshot installation with cancellation, corruption and stale-generation checks. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- Reusable Server.Core, ASP.NET Core and typed gRPC adapters, plus the embeddable Community Studio at `/studio`. ([1e8e4646b](https://github.com/jordansrowles/LeanCorpus/commit/1e8e4646bf4e00f6cfdb969b0704578c46c5ad73))

## Changed

- `IndexRuntime` no longer enables the deprecated `TrackSequenceNumbers` writer option; write tokens keep their own sequence. Updates through the engine no longer flush a segment per call (#166). ([dffef1190](https://github.com/jordansrowles/LeanCorpus/commit/dffef1190ddf390d9ad607488d05fd2095816c9f))
- Target .NET 10 and .NET 11 throughout the Community Server and Orchard host dependency graphs and register both frameworks for tests, strict package archive checks and published-package consumer validation. `devops server start -Framework` selects the reference-host runtime; .NET 10 offers Brotli/gzip response compression and .NET 11 retains zstd. ([0b84efc64](https://github.com/jordansrowles/LeanCorpus/commit/0b84efc646cdd86380915765f11c7511c19e6437))
- Query-string translation now uses the analyser configured for each explicitly selected text field. ([f03538876](https://github.com/jordansrowles/LeanCorpus/commit/f035388760fa914e334139962cc288debbf72f76))
- Server projects now use the platform default runtime execution features rather than forcing Runtime Async. ([baa02a9fe](https://github.com/jordansrowles/LeanCorpus/commit/baa02a9fe652024ade2bf5f5639a84371ab60c33))
- Server package and telemetry product versions now identify 1.0.0-preview.1. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- REST JSON uses the same named durability, consistency, token and query-kind contract values documented by OpenAPI and protobuf. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- Unsupported Community capabilities return stable typed failures, including durability_not_supported, consistency_unavailable, inspection_not_supported and explain_not_supported. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- Community OpenAPI lists only Community routes and records the supported Terms facet subset and cursor/query shapes. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))

## Fixed

- Admit health and readiness registry inspections through the shutdown drain so physical close cannot race an in-flight inspection. ([3010ee76a](https://github.com/jordansrowles/LeanCorpus/commit/3010ee76a41affa55a026dd96da0624a925d4063))
- Publish local durability receipts in physical commit order, keep waiter state monotonic, and record observer failures separately from physical commit failures. ([7e5bf521d](https://github.com/jordansrowles/LeanCorpus/commit/7e5bf521d48da2df20a5bc7af1ec816022d4e9ce))
- Publish durable receipts and complete waiters when an unexpected post-commit refresh fault delays visibility; retain degraded refresh health until a successful retry. ([a26eb3c3f](https://github.com/jordansrowles/LeanCorpus/commit/a26eb3c3f985bee2a303cb187f20d90a927fa30d))
- Carry an admitted physical-operation lease through Server and Orchard commit/refresh stages, and reject cross-root Orchard ownership of an active tenant path. ([7e5bf521d](https://github.com/jordansrowles/LeanCorpus/commit/7e5bf521d48da2df20a5bc7af1ec816022d4e9ce))
- Reopen a caller-disposed Server handle only after its successful close; remove a newly created index directory when initial handle construction fails and cleanup succeeds. ([7e5bf521d](https://github.com/jordansrowles/LeanCorpus/commit/7e5bf521d48da2df20a5bc7af1ec816022d4e9ce))
- Retain and quarantine a failed-create directory when cleanup cannot complete, and preserve both registry persistence and physical rollback failures. ([940334da5](https://github.com/jordansrowles/LeanCorpus/commit/940334da5e5132e4a2d8378e21e8eedc1771ca95))
- Keep snapshot file streams and active backups pinned through physical shutdown, and reject new snapshot reads after their parent lease is disposed. ([0b84efc64](https://github.com/jordansrowles/LeanCorpus/commit/0b84efc646cdd86380915765f11c7511c19e6437))
- Release previously opened indexes when Server registry startup fails, report active snapshot leases, propagate engine fault/refresh health, and resolve fatal durability waiters without claiming failed refreshes are visible. ([0b84efc64](https://github.com/jordansrowles/LeanCorpus/commit/0b84efc646cdd86380915765f11c7511c19e6437))
- Close admission on a disposed physical store, attempt cleanup for every index when one close fails, and preserve the shared close failure for repeated callers. ([0b84efc64](https://github.com/jordansrowles/LeanCorpus/commit/0b84efc646cdd86380915765f11c7511c19e6437))
- Retain Server physical ownership and report a timeout when admitted requests have not drained; allow disposal to finish after those requests complete. ([0b84efc64](https://github.com/jordansrowles/LeanCorpus/commit/0b84efc646cdd86380915765f11c7511c19e6437))
- Drain Server search leases, commit snapshots and executing commit timers before physical close, reject queued work after shutdown begins, and fail durability waiters when their coordinator closes. ([0b84efc64](https://github.com/jordansrowles/LeanCorpus/commit/0b84efc646cdd86380915765f11c7511c19e6437))
- Use one bulk `AddDocuments` call for verified append-only writes to non-empty Server Core indexes, avoiding per-document segment creation. ([f03538876](https://github.com/jordansrowles/LeanCorpus/commit/f035388760fa914e334139962cc288debbf72f76))
- Batch Server Core replacements by applying ID deletions once before ordered additions, and preserve pinned snapshots with deletion-generation statistics sidecars. ([f03538876](https://github.com/jordansrowles/LeanCorpus/commit/f035388760fa914e334139962cc288debbf72f76))
- A vector with an item that is not a number, or text with half of a surrogate pair, refuses only its own document. Before, the whole batch failed. ([42873055e](https://github.com/jordansrowles/LeanCorpus/commit/42873055e81fcfd39c19a522c869152f589984e9))
- A `searchAfter` value of the wrong JSON type is refused as `invalid_search_after`. Before, the search failed with an internal error. ([42873055e](https://github.com/jordansrowles/LeanCorpus/commit/42873055e81fcfd39c19a522c869152f589984e9))

## Security

- Apply schema and query complexity limits to query-string requests before executable query construction. ([f03538876](https://github.com/jordansrowles/LeanCorpus/commit/f035388760fa914e334139962cc288debbf72f76))
- Destructive index deletion requires a server-side confirmation token. ([1e8e4646b](https://github.com/jordansrowles/LeanCorpus/commit/1e8e4646bf4e00f6cfdb969b0704578c46c5ad73))
- The reference host binds to loopback by default; `-External` is an explicit trusted-network listener without authentication or TLS. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- Request bodies, documents, bulk operations, queries, inspection output and retained idempotency entries remain bounded by configuration. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- Limit wildcard and regexp patterns to 4,096 characters and each clause to 1,024 distinct matching terms by default; expose separate configuration limits and return `query_too_complex` without partial results when expansion exceeds its budget. ([af6aacfa7](https://github.com/jordansrowles/LeanCorpus/commit/af6aacfa7d1128e0f8876ab1c6d1511cb62f7c25))

## Compatibility

- Community Server product version: 1.0.0-preview.1 and currently unreleased; preview APIs may change before publication. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- Server.Core consumes LeanCorpus 4.0.0, including commit metadata, cancellable snapshot transfer and typed search-after values. ([f03538876](https://github.com/jordansrowles/LeanCorpus/commit/f035388760fa914e334139962cc288debbf72f76))
- Server and Orchard packages target .NET 10 and .NET 11; building their preview C# source requires the .NET 11 SDK. ([0b84efc64](https://github.com/jordansrowles/LeanCorpus/commit/0b84efc646cdd86380915765f11c7511c19e6437))
- REST API: v1. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- gRPC API: v1. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- OpenAPI and protobuf contract artefacts are version one. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- Registry format: 1. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- Community topology is single-node with one shard and zero replicas. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
- Community does not provide clustering, replication, quorum durability, licensing, account management or external-service integration. ([75c5f7c5b](https://github.com/jordansrowles/LeanCorpus/commit/75c5f7c5bc37e7bc0b465da9159b5134d3062acf), [5cf080e11](https://github.com/jordansrowles/LeanCorpus/commit/5cf080e113150057b253654c65c8bce3ad5ac883))
