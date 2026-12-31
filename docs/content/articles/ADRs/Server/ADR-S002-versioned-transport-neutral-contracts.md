---
adr: ADR-S002
title: "Versioned transport-neutral contracts"
date: 2026-08-07
last-updated: 2026-12-31
status: Accepted
version-added: vNext
summary: "Defines stable server DTOs separately from engine, ASP.NET and gRPC implementation types."
areas: [server, transport, contracts, compatibility]
relates-to: [ADR038, ADR-S009]
---

# ADR-S002: Versioned transport-neutral contracts

## Context

The server must offer REST, gRPC and Studio-facing operations without leaking LeanCorpus engine query types or framework types into its public boundary.

## Decision

Telemetry series and spans carry optional meterVersion and sourceVersion in v1. These describe producer scopes independently of transport versions.

Public DTOs model index administration, documents, all planned query shapes, search pagination, facets, distributed result metadata, bounded inspection and Enterprise administration. REST remains versioned under `/v1`; a source-controlled OpenAPI 3.1 document and protobuf source declare transport bindings. The endpoint catalogue classifies each route by edition, access and required ports.

`System.Text.Json` source generation is the only JSON metadata mechanism. The public query hierarchy is transport-owned and does not expose core query classes.

Every failure has a code from one catalogue, `ApiFailureCatalog`, with its category, title, retry advice and audience. A transport derives its status from the category and never from the spelling of a code, and an unknown code is a server failure. REST answers a failure with an RFC 9457 problem document that adds the code, whether a retry may succeed, the request identifier and any structured details. A code keeps its meaning for good; new codes may be added within a version, so a client acts on the status when it meets one it does not know. Messages never contain the cause of a failure inside the server: the host logs it under the request identifier.

## Consequences

Hosts adapt the same contracts to REST and gRPC. Contract evolution is additive within a version, and incompatible changes require a new API version. Core and host implementation remain free to evolve behind the interfaces.

## Proposed amendment (2026-12-04)

gRPC becomes the application transport and REST `/v1` narrows to management, scripts and tooling, with unary parity kept through the endpoint catalogue. The protobuf binding becomes fully typed: queries are a `oneof` mirroring the transport-owned query hierarchy, schemas and settings are messages, and documents, inspection data and cursors are UTF-8 JSON bytes instead of `google.protobuf.Struct`. Failures become gRPC status codes with trailers. Streaming RPCs (`Scan`, `Ingest`) are gRPC-only. Their semantics, the client package and the error mapping are in [ADR-S009](ADR-S009-grpc-client-api-and-streaming-semantics.md). Because the Server is unreleased, version one changes in place; the additive-within-a-version rule applies from the first release.

The capability work that followed (structured query DSL, aggregations, analysis, typed inspection, document operations, long-running operations, aliases, suggestions, rank evaluation and search diagnostics) extends the same `/v1` REST surface, the same `lean-corpus-server.v1.proto` file and the same package versions; no second API version was introduced. Each new REST route is in the endpoint catalogue and the Community OpenAPI document and has a gRPC equivalent; the streaming calls remain gRPC-only.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-08-07 | Accepted | Original decision accepted. | `fb02e9398` |
| 2026-12-04 | Amended | Proposed, pending acceptance: gRPC is the application transport with a typed protobuf binding and streaming RPCs; REST narrows to management and tooling. | Uncommitted |
| 2026-12-06 | Amended | Recorded that the capability expansion evolved version one in place. | Uncommitted |
| 2026-12-31 | Amended | Added the failure catalogue, category-derived statuses and problem documents over REST. | [#170](https://github.com/jordansrowles/LeanCorpus/issues/170) |
