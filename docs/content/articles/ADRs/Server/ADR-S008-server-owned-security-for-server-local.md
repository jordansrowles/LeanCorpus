---
adr: ADR-S008
title: "Server-owned security for Server.Local"
date: 2026-12-04
last-updated: 2026-12-05
status: Proposed
version-added: vNext
summary: "Makes the shipped Server.Local host secure by default with local users, hashed API keys, three fixed roles, a single-use setup token, an exposure guard and a JSONL audit log; local users are ASP.NET Core Identity users."
areas: [server, security, identity, audit]
depends-on: [ADR-S001, ADR-S003]
relates-to: [ADR-S006, ADR-S009]
---

# ADR-S008: Server-owned security for Server.Local

## Context

[ADR-S003](ADR-S003-community-security-defaults-and-private-identity.md) left identity to the host, with an anonymous default. That is right for embedded Server Core, but the shipped `Server.Local` host is the host: run as shipped, it accepted any caller and only warned when bound to a non-loopback address.

## Decision

`Rowles.LeanCorpus.Server.Security` supplies identity for `Server.Local`. It plugs into the [ADR-S001](ADR-S001-public-server-boundary-and-interception-ports.md) authentication and authorisation ports, so Core enforces it for gRPC, REST and Studio alike.

| Area | Decision |
| --- | --- |
| Exposure | Loopback by default. A non-loopback plain HTTP listener fails start-up unless `LeanCorpus:Security:AllowInsecureHttp=true` is set for a TLS-terminating proxy. |
| Anonymous access | Health and readiness only. Every other call needs a credential, on loopback too. |
| Bootstrap | With no users, a single-use setup token is logged at start-up (one-hour lifetime, stored only as a hash). Containers may instead name a bootstrap administrator and a password file. |
| Users | ASP.NET Core Identity users (`UserManager`, `SignInManager`) over a JSON `IUserStore`. Identity hashes and verifies passwords, applies the length-based password policy and lockout, and owns the security stamp; `SecurityStampValidator` checks it on every request, so a role or password change ends existing sessions at once. Administrator password resets use Identity's reset token. The store applies optimistic concurrency, and refuses any change that would leave no Administrator. |
| API keys | `lcs_<id>_<secret>`: a random id and 256-bit secret, stored as a SHA-256 hash, compared in fixed time, shown once. Each key has one role, optional expiry and can be revoked. Sent as `Authorization: ApiKey <key>` on REST and `authorization` metadata on gRPC. No Basic authentication. |
| Roles | Viewer (read and search), Operator (writes, refresh, commit, force merge), Administrator (index lifecycle, settings, security, audit). Fixed in CE; operations not listed require Administrator. |
| Sessions | Identity's application cookie for Studio: HttpOnly, SameSite Strict, sliding lifetime, antiforgery on every form. Data Protection keys are kept under the data root. |
| Storage | `system/security.json` under the data root, written atomically with owner-only permissions on Unix; `system`, `system/keys` and `system/audit` are owner-only directories. No database. |
| Audit | Append-only JSONL under `system/audit` with size rotation. Records sign-in, security changes, writes and administration with actor, role, transport, correlation id and outcome; reads only when `AuditReads` is set. Secrets never reach the audit log or the store. |

Account handling is ASP.NET Core Identity rather than Server code, because Identity's password, lockout and session logic is standardised and hardened far beyond what the Server could build. Identity Core is used without Entity Framework: the Server supplies only a user store over `system/security.json`, the fixed role as a claim, and first-run setup. Identity has no API keys, so the key scheme is the Server's own, built from ASP.NET Core authentication handlers, `RandomNumberGenerator`, SHA-256 and fixed-time comparison. Cookies, Data Protection and antiforgery are ASP.NET Core's.

## Consequences

A default `Server.Local` start is safe to leave running and fails closed when exposed. Embedded Server Core keeps the ADR-S003 anonymous default. Enterprise RBAC and OIDC replace the role model through the same ports without forking the host. The JSON store suits CE scale (tens of users and keys), not a directory service. The API key handler is not proven under Native AOT, so a headless AOT host remains a separate qualification.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-04 | Proposed | Original decision proposed with the Server and Studio CE workstream. | Uncommitted |
| 2026-12-05 | Amended | Local users moved from Server-written account logic onto ASP.NET Core Identity (`UserManager`, `SignInManager`, `SecurityStampValidator`) over a JSON user store; still Proposed. | Uncommitted |
