# Persistence and security

The configured data root contains:

~~~text
<data-root>/
  registry.json
  indices/
    <opaque physical GUID>/
      LeanCorpus engine files
  system/
    security.json
    keys/
    audit/
      audit.jsonl
      audit-<timestamp>.jsonl
~~~

registry.json is version-one JSON containing logical names, opaque physical IDs, schema, schema hash, topology and mutable settings. Registry writes use a temporary file and atomic replacement. Startup validates names, IDs, schema hashes, topology and the expected physical directories before opening an index. Temporary install directories are recovered or removed according to their publication state. A new index becomes visible only after `registry.json` records it. If saving the registry fails, creation is rolled back and its storage removed; in the rare case where the atomic replacement landed but reported an error, the next start stops with "missing its storage directory" for that index. Remove its entry from `registry.json` (with the server stopped) and start again.

Committed engine files and registrations are reopened after a clean stop and restart. A logical name never becomes an implicit directory name, and an unknown name does not create storage.

The reference host is secure by default. `system/security.json` holds users, API keys (secret hashes only) and their roles. Users are ASP.NET Core Identity users: Identity hashes passwords, applies lockout and issues the security stamp that ends sessions. It is written atomically and, on Unix, readable only by the owner; `system`, `system/keys` (Data Protection keys for sign-in cookies) and `system/audit` are owner-only directories. Back up `system/` with the indexes, and treat it as a secret. The Data Protection keys are stored unencrypted at rest, protected only by those file permissions; that is acceptable for a loopback host. When hosting for other machines, protect the key ring with an encryptor in the host (for example `ProtectKeysWithCertificate`), or keep the data root on an encrypted volume.

A Studio sign-in also works on the REST API from the same address. It cannot make changes that a page on another address asks for, including another port on the same host or a sibling domain: those get `403` with `forbidden`. Programs should use an API key, which has no such limit.

Each user and key holds one role, and each role includes the ones above it. REST, gRPC and Studio apply the same table because all three call the server core:

| Role | Allows |
| --- | --- |
| Viewer | Listing indexes, reading index metadata, search, scan and inspection |
| Operator | Document writes, refresh, commit and a synchronous force merge (`POST /v1/indices/{name}/forcemerge`); listing, reading and watching long-running operations and backups; reading telemetry readings and status |
| Administrator | Everything else: index creation, deletion and schema changes, aliases, starting and cancelling long-running operations (including the tracked force merge), users, API keys, audit and diagnostics, switching telemetry on and off and reading recent spans |

The synchronous force merge holds the request until it finishes and runs within an Operator's ordinary maintenance rights. A tracked force merge is a background operation, so it follows the operation rules: Administrators start and cancel it, and Operators follow it. Studio offers each role only the controls it can use.

The audit log is append-only JSON Lines under `system/audit`, rotated by size (`MaximumAuditFileBytes`, `MaximumAuditFiles`) and kept for `AuditRetention`, 90 days by default; zero keeps records until their file rotates out. Each record carries time, actor, role, transport, operation, index, outcome, failure code and correlation id. Sign-in, user and key changes, writes, maintenance and index administration are always recorded; reads only when `LeanCorpus:Security:AuditReads` is true. A refused API key is recorded with the reason in the record's detail: a revoked or expired key is named by its identifier when its secret matched, so a retired credential still in use is visible; anything else is recorded as unknown. A name typed into the sign-in form is recorded only when a user of that name exists, because people also type passwords there; otherwise the record says that the user name is unknown. Failures of callers who are not signed in are not sampled, so a noisy client can cause many records. They go to files of their own (`unauthenticated*.jsonl`, with `MaximumUnauthenticatedAuditFiles` older files, 2 by default), so they cannot push the records of signed-in users out of `audit*.jsonl`. Secrets never appear in the audit log. Delivery is best-effort: records are written in the background and can be lost if the audit disk fails for long enough or the process stops; see [Audit log delivery](08-operational-limits.md#audit-log-delivery). Sign-in attempts are rate limited per client address; see [Sign-in rate limiting](08-operational-limits.md#sign-in-rate-limiting).

Only the server's own account can read the `system` directory: on Unix it has owner-only permissions, and on Windows only the server's account, the system account and administrators have access, with nothing inherited from the data root. The files are not encrypted, and neither are the indexes, which hold the documents themselves. To protect data against a lost disk or a copied volume, put the whole data root on an encrypted disk.

Keep the default loopback listeners for local use. A non-loopback plain HTTP listener fails at start-up unless `LeanCorpus:Security:AllowInsecureHttp=true` acknowledges a trusted network or a TLS-terminating proxy.

Index deletion and schema or settings changes need a confirmation token, a guard against accidental changes rather than an access control: an authorised request without one is refused with `confirmation_required`, whose details carry the token to send with the repeated request. Request bodies, documents, bulk operations, queries, inspection output and retained idempotency entries are bounded by ServerCoreOptions.
