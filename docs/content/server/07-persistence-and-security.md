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

registry.json is version-one JSON containing logical names, opaque physical IDs, schema, schema hash, topology and mutable settings. Registry writes use a temporary file and atomic replacement. Startup validates names, IDs, schema hashes, topology and the expected physical directories before opening an index. Temporary install directories are recovered or removed according to their publication state.

Committed engine files and registrations are reopened after a clean stop and restart. A logical name never becomes an implicit directory name, and an unknown name does not create storage.

The reference host is secure by default. `system/security.json` holds users, API keys (secret hashes only) and their roles. Users are ASP.NET Core Identity users: Identity hashes passwords, applies lockout and issues the security stamp that ends sessions. It is written atomically and, on Unix, readable only by the owner; `system`, `system/keys` (Data Protection keys for sign-in cookies) and `system/audit` are owner-only directories. Back up `system/` with the indexes, and treat it as a secret.

The audit log is append-only JSON Lines under `system/audit`, rotated by size (`MaximumAuditFileBytes`, `MaximumAuditFiles`). Each record carries time, actor, role, transport, operation, index, outcome, failure code and correlation id. Sign-in, user and key changes, writes, maintenance and index administration are always recorded; reads only when `LeanCorpus:Security:AuditReads` is true. Secrets never appear in the audit log. Delivery is best-effort: records are written in the background and can be lost if the audit disk fails for long enough or the process stops; see [Audit log delivery](08-operational-limits.md#audit-log-delivery). Sign-in attempts are rate limited per client address; see [Sign-in rate limiting](08-operational-limits.md#sign-in-rate-limiting).

Keep the default loopback listeners for local use. A non-loopback plain HTTP listener fails at start-up unless `LeanCorpus:Security:AllowInsecureHttp=true` acknowledges a trusted network or a TLS-terminating proxy.

Destructive index deletion requires a server-side confirmation token. Request bodies, documents, bulk operations, queries, inspection output and retained idempotency entries are bounded by ServerCoreOptions.
