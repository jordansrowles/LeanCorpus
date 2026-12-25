---
adr: ADR-S003
title: "Community security defaults and private identity"
date: 2026-08-07
last-updated: 2026-12-04
status: Accepted
version-added: vNext
summary: "Keeps secrets, cryptographic material and commercial identity ownership outside public server contracts."
areas: [server, security, identity, architecture]
relates-to: [ADR-S008]
---

# ADR-S003: Community security defaults and private identity

## Context

Local Community Server must be simple to host, while Enterprise identity, cluster PKI and licence validation need independent security and recovery decisions.

## Decision

Authentication is represented by a framework-neutral provider. The Community default returns an anonymous caller so the host can supply its own policy. Public contracts contain no private keys, certificates, customer identity, node secrets or cryptographic implementation types. Licence validation accepts an opaque envelope only.

Cluster identity, PKI lifecycle, signing algorithm selection, secure secret storage and entitlement verification are private-module decisions. Enterprise endpoints require authorisation and entitlement ports.

## Consequences

The Community API remains hostable without a bundled identity system. Private security changes do not alter the public DTO boundary, and insecure secret handling cannot become an accidental public contract.

## Proposed amendment (2026-12-04)

The anonymous provider remains the default for hosts that embed Server Core and supply their own identity. The shipped `Server.Local` host is different: it is secure by default with Server-owned local users, API keys, fixed roles, a setup token, an exposure guard and an audit log, as decided in [ADR-S008](ADR-S008-server-owned-security-for-server-local.md). That identity is a host package behind the existing ports, not part of the public contracts, so the boundary in this decision is unchanged.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-08-07 | Accepted | Original decision accepted. | `fb02e9398` |
| 2026-12-04 | Amended | Proposed, pending acceptance: Server.Local ships Server-owned security by default; embedded hosts keep the anonymous default. | Uncommitted |
