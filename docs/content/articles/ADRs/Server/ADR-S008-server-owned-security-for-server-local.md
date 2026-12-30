---
adr: ADR-S008
title: "Server-owned security for Server.Local"
date: 2026-12-04
last-updated: 2026-12-30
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

`LeanCorpus.Server.Security` supplies identity for `Server.Local`. It plugs into the [ADR-S001](ADR-S001-public-server-boundary-and-interception-ports.md) authentication and authorisation ports, so Core enforces it for gRPC, REST and Studio alike.

| Area | Decision |
| --- | --- |
| Exposure | Loopback by default. A non-loopback plain HTTP listener fails start-up unless `LeanCorpus:Security:AllowInsecureHttp=true` is set for a TLS-terminating proxy. |
| Anonymous access | Health and readiness only. Every other call needs a credential, on loopback too. |
| Bootstrap | With no users, a single-use setup token is logged at start-up (one-hour lifetime, stored only as a hash). Containers may instead name a bootstrap administrator and a password file. |
| Users | ASP.NET Core Identity users (`UserManager`, `SignInManager`) over a JSON `IUserStore`. Identity hashes and verifies passwords, applies the length-based password policy and lockout, and owns the security stamp; `SecurityStampValidator` checks it on every request, so a role or password change ends existing sessions at once. Administrator password resets use Identity's reset token. The store applies optimistic concurrency, and refuses any change that would leave no Administrator. |
| API keys | `lcs_<id>_<secret>`: a random id and 256-bit secret, stored as a SHA-256 hash, compared in fixed time, shown once. Each key has one role, optional expiry and can be revoked. Sent as `Authorization: ApiKey <key>` on REST and `authorization` metadata on gRPC. No Basic authentication. |
| Roles | Viewer (read and search), Operator (writes, refresh, commit, force merge), Administrator (index lifecycle, settings, security, audit). Fixed in CE; operations not listed require Administrator. |
| Sessions | Identity's application cookie for Studio: HttpOnly, SameSite Strict, sliding lifetime, antiforgery on every form. On REST a session cannot make changes that another origin asks for, not even another port or a sibling domain, which `SameSite` allows; API keys are not affected. Data Protection keys are kept under the data root. |
| Storage | `system/security.json` under the data root, written atomically, flushed with its directory so that a power cut cannot bring back a revoked key, with owner-only permissions on Unix; `system`, `system/keys` and `system/audit` are owner-only directories. On Windows those directories inherit nothing from the data root and allow only the server's account, the system account and administrators. No database. The Server does not encrypt these files: the indexes beside them hold the documents themselves, so the disk is the place for encryption. |
| Audit | Append-only JSONL under `system/audit` with size rotation and an age limit (`AuditRetention`, 90 days by default). Callers who are not signed in have files of their own, with their own limit, so they cannot push out the records of signed-in users. A typed user name is recorded only when the user exists, because people also type passwords there. Records sign-in, security changes, writes and administration with actor, role, transport, correlation id and outcome; reads only when `AuditReads` is set. Secrets never reach the audit log or the store. |

### Interactive Studio sessions

Studio pages run as Blazor Interactive Server circuits, which outlive the request that signed the user in. Three rules keep a circuit no stronger than a request:

- **Revalidation.** A revalidating authentication state provider checks every 30 seconds that the user still exists and that the security stamp is unchanged, and ends the circuit's signed-in state when it is not. Before every action the Admin UI gate checks the same thing again, so a role or password change refuses the next click with `session_expired` rather than waiting for the interval.
- **Caller scope.** Each action runs inside an `InvocationCallerScope` that carries the verified principal, the correlation id and transport `studio`. The authentication port reads the scope before the HTTP context, so Core authorises the circuit's user, never the user of whichever request happens to be current. A client cannot set the scope; only the server-side gate enters it.
- **Account forms stay plain HTTP.** Setup, sign-in and sign-out are static server-rendered forms with antiforgery tokens, so Identity sets and clears its cookie on ordinary responses. Sign-in returns only to Studio addresses and applies the same rate limit and lockout as before.

### Content-Security-Policy

Every Studio response sends:

~~~text
default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:;
font-src 'self'; connect-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'self'; object-src 'none'
~~~

with `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer` and `Cache-Control: no-cache, no-store` with `Pragma: no-cache`. Scripts must come from the host; there is no `unsafe-inline` or `unsafe-eval` for script, and no nonce, because Studio has no inline script for one to cover. `connect-src 'self'` covers the circuit's same-origin WebSocket. Styles allow `'unsafe-inline'`: Fluent UI Blazor's web components inject `<style>` elements and render `style` attributes at run time, which a nonce or hash cannot cover. This was measured under the enforced policy in Chromium and Firefox. Inline styles cannot run script, and every value Studio renders is text, never markup, so the exception does not weaken script protection; it does mean that injected markup could restyle a page, which the text-only rendering rule prevents. A browser test fails on any policy violation, console error or request to another origin.

Account handling is ASP.NET Core Identity rather than Server code, because Identity's password, lockout and session logic is standardised and hardened far beyond what the Server could build. Identity Core is used without Entity Framework: the Server supplies only a user store over `system/security.json`, the fixed role as a claim, and first-run setup. Identity has no API keys, so the key scheme is the Server's own, built from ASP.NET Core authentication handlers, `RandomNumberGenerator`, SHA-256 and fixed-time comparison. Cookies, Data Protection and antiforgery are ASP.NET Core's.

## Consequences

A default `Server.Local` start is safe to leave running and fails closed when exposed. Embedded Server Core keeps the ADR-S003 anonymous default. Enterprise RBAC and OIDC replace the role model through the same ports without forking the host. The JSON store suits CE scale (tens of users and keys), not a directory service. The API key handler is not proven under Native AOT, so a headless AOT host remains a separate qualification.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-04 | Proposed | Original decision proposed with the Server and Studio CE workstream. | Uncommitted |
| 2026-12-05 | Amended | Local users moved from Server-written account logic onto ASP.NET Core Identity (`UserManager`, `SignInManager`, `SecurityStampValidator`) over a JSON user store; still Proposed. | Uncommitted |
| 2026-12-06 | Amended | Added interactive circuit revalidation, the caller scope and the Studio Content-Security-Policy, including the inline style exception that Fluent UI Blazor needs; still Proposed. | `c1dfad54e` |
| 2026-12-10 | Amended | Studio loads scripts only from the host, with no nonce, and sends the cache headers antiforgery expects. | `5608ad5a9`, `6b0b0eb34` |
| 2026-12-27 | Amended | Sessions refuse REST changes that come from another origin, and state files are flushed with their directory. | `29f1c09c2`, `c3926a3c5` |
| 2026-12-30 | Amended | The audit log keeps unknown user names out, separates callers who are not signed in and has an age limit; Windows directories are private to the server. | `a00ed43ee` |
