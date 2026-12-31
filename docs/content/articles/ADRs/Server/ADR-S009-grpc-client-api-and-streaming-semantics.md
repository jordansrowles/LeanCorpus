---
adr: ADR-S009
title: "gRPC client API and streaming semantics"
date: 2026-12-04
last-updated: 2026-12-31
status: Proposed
version-added: vNext
summary: "Makes gRPC the application API with typed messages, JSON-bytes documents, gRPC status failures, a separate client package and bounded point-in-time Scan and ordered Ingest streams."
areas: [server, transport, grpc, contracts, streaming]
depends-on: [ADR-S002]
relates-to: [ADR-S005, ADR-S008, ADR041]
---

# ADR-S009: gRPC client API and streaming semantics

## Context

The version-one protobuf contract carried queries, schemas and documents as `google.protobuf.Struct`. A Struct number is a double, so Int64 values above 2^53 lost precision, and the conversion cost a JSON round trip. Failures were returned as fields in successful responses, the client and server stubs shipped in one ASP.NET Core package, and there was no way to export a large result set or stream writes.

## Decision

Applications call the Server over gRPC. REST `/v1` stays for management, scripts and tooling, with unary parity.

**Messages.** Queries are a `Query` oneof mirroring the transport-owned query hierarchy. Schemas, settings, durability and consistency are typed messages and enums. Documents, inspection data, sort values and search-after cursors are UTF-8 JSON bytes, so values keep their JSON form and Int64 values stay exact.

**Failures.** A failed call ends with a non-OK status mapped from the category of the contract failure code in the catalogue ([ADR-S002](ADR-S002-versioned-transport-neutral-contracts.md)) (for example NotFound, PermissionDenied, InvalidArgument, FailedPrecondition, Unavailable, Unimplemented). Trailers carry `leancorpus-failure-code`, `leancorpus-retryable` and `leancorpus-request-id`, and `leancorpus-confirmation-token` with `confirmation_required`. An unexpected exception ends the call as `internal_error`, with its cause in the server log only. Per-item outcomes (bulk items, ingest batches) stay in messages.

**Packages.** The contract is generated once, in `LeanCorpus.Server.Client`: messages, client stubs and service base classes, API key credentials, query builders and stream helpers, with no ASP.NET Core dependency and Native AOT compatible. `LeanCorpus.Server.Grpc` references it and contains only the service implementations. Other languages generate from the published `.proto`.

**Scan** (server streaming) returns every match in a stable order: the requested sort fields, then `_id`, defaulting to `_id` ascending. Score ordering is rejected.

1. One searcher lease is held for the stream's lifetime, so every batch reads the same point-in-time snapshot.
2. The lease is released on completion, cancellation, disconnect or when `MaximumScanDuration` (default 10 minutes) elapses, including while the server waits for a slow client to accept a write, and when the server closes, once a batch being read is finished. At most `MaximumConcurrentScans` (default 16) are open; more fail with ResourceExhausted.
3. The server awaits each write, so HTTP/2 flow control slows the scan instead of buffering it.
4. Each batch carries a cursor. Resuming with it reads a fresh snapshot; a scan is not point-in-time across reconnects. An expired scan ends with `scan_expired`, which the client helper resumes.

**Ingest** (bidirectional streaming) takes batches with a batch id and optional idempotency key. The server applies them in arrival order and acknowledges each after its requested durability, reading the next batch only after acknowledging the previous one. The client helper bounds batches in flight. A rejected batch is reported in its acknowledgement and the stream continues; authentication and authorisation failures end the stream. Resending a batch with its idempotency key after a dropped stream does not apply it twice.

## Consequences

The contract changes in place while the Server is unreleased; after release, incompatible changes need a new package version under [ADR-S002](ADR-S002-versioned-transport-neutral-contracts.md). Long scans pin segment files until released, which the duration and concurrency limits bound. Browsers need their own back end, because CE ships no gRPC-Web.

The same rules cover the later streams. `Watch` streams a long-running operation's status until it finishes ([ADR-S007](ADR-S007-long-running-operations-registry.md)); REST polls the operation instead. `StreamTerms` and `StreamPostings` page typed inspection in bounded batches, each with a cursor. `Count` and `MultiGet` are unary and have REST equivalents.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-04 | Proposed | Original decision proposed with the Server and Studio CE workstream. | Uncommitted |
| 2026-12-06 | Proposed | Recorded `Watch`, streamed inspection, `Count` and `MultiGet` as implemented. | Uncommitted |
| 2026-12-31 | Proposed | Statuses follow the failure category; added the confirmation token trailer and the answer to unexpected exceptions. | [#170](https://github.com/jordansrowles/LeanCorpus/issues/170) |
