# Operations, backups and aliases

## Long-running operations

Force merge, backup, restore, codec migration and reindex run as operations. A start call validates the request, records the operation as `Queued` and returns its status at once; the work runs in the background ([ADR-S007](../articles/ADRs/Server/ADR-S007-long-running-operations-registry.md)).

| Operation | REST | gRPC |
| --- | --- | --- |
| Force merge | `POST /v1/indices/{name}/operations:force-merge` | `OperationService.StartForceMerge` |
| Backup | `POST /v1/indices/{name}/operations:backup` | `StartBackup` |
| Codec migration | `POST /v1/indices/{name}/operations:codec-migration` | `StartCodecMigration` |
| Restore | `POST /v1/backups/{backupName}:restore` | `StartRestore` |
| Reindex | `POST /v1/operations:reindex` | `StartReindex` |

An operation moves through `Queued`, `Running` and, when cancelled, `Cancelling`, and ends `Succeeded`, `Failed` or `Cancelled`. Its status carries the caller who started it, timestamps, the latest progress and, on success, a type-specific result such as the backup summary or the number of documents a reindex copied.

- Follow an operation with gRPC `Watch`, which streams its current status, then every change, and ends after the final state. Over REST, poll `GET /v1/operations/{id}`. `GET /v1/operations` lists recent operations, newest first.
- `POST /v1/operations/{id}:cancel` cancels a queued operation before it starts and stops a running one at its next safe point. Work already published stays; for example, documents a reindex copied remain in the destination.
- At most `MaximumConcurrentOperations` (2 by default) run at once, and operations on one index run one at a time in arrival order.
- Every state change is written to `operations.json` in the data root, which keeps the last `MaximumRetainedOperations` operations. After a restart, an operation that had not finished is reported as `Failed` with `operation_interrupted`; check its target and start it again.

Starting and cancelling operations needs the Administrator role. Reading and watching them needs the Operator role.

## Backups and restore

Backups are named and kept under the backup root, `{DataRoot}/backups` unless `BackupRoot` is set. A backup holds the engine files and the index's registration, so a restore recreates the schema, topology and settings the data was written with. Name a `parentBackupName` to take an incremental backup that copies only files the parent does not have; the parent must be a backup of the same index.

~~~json
{ "backupName": "nightly-2026-12-06", "parentBackupName": "weekly-2026-11-30" }
~~~

`GET /v1/backups` lists backups. Restore always creates a new index from the backup and never overwrites an existing one; if the restore fails, the new index is removed. Point an alias at the restored index once you have checked it.

## Codec migration

A codec migration with `"dryRun": true`, the default, reports what would change and any issues without touching the index. With `"dryRun": false` the index is taken offline for the rewrite: pending writes are committed, searches and writes on that index wait, and the index reopens when the migration ends, whether or not it succeeded.

## Reindex

Reindex copies the documents matching an optional query from one index to another in batches of `batchSize`. Documents the destination's schema rejects are counted, and the first few are reported with their reasons. The copy reads one snapshot and resumes from its last cursor if the snapshot expires, so documents written during a long copy may or may not be included. Set `swapAlias` to point an alias at the destination when the copy succeeds.

~~~json
{ "sourceIndex": "products-v1", "destinationIndex": "products-v2", "batchSize": 500, "swapAlias": "products" }
~~~

## Aliases

An alias is a second name for an index. It resolves wherever documents are searched, read or written, so applications can use a stable name while the index behind it changes. Index administration, such as deleting an index or changing its schema or settings, takes the index's own name.

`POST /v1/aliases` applies a list of `Add` and `Remove` actions atomically: every action applies, in order, or none does. Removing an alias from one index and adding it to another in one request swaps it with no moment where it resolves to neither:

~~~json
{
  "actions": [
    { "kind": "Remove", "alias": "products", "indexName": "products-v1" },
    { "kind": "Add", "alias": "products", "indexName": "products-v2" }
  ]
}
~~~

An alias cannot share a name with an index or point at another alias. Deleting an index removes its aliases. `GET /v1/aliases` lists them. Aliases are kept in the registry file.

## Search diagnostics

Searches that take at least `SlowQueryThreshold` (one second by default) are kept in an in-memory log of the last `MaximumSlowQueries`, with the index, caller, duration, hit count or failure code, and the query. `GET /v1/diagnostics/slow-queries` returns them, newest first. Set the threshold to `null` to turn the log off.

`GET /v1/indices/{name}/analytics` reports the index's completed, zero-hit and failed searches since the server started, mean, median, 95th percentile and maximum latency, and its ten most frequent zero-hit queries. Both views contain query text, so they need the Administrator role, and neither is persisted.

The `Rowles.LeanCorpus.Server` meter also counts search failures by code (`leancorpus.server.search.failures`), zero-hit and slow searches, and finished operations by type and final state (`leancorpus.server.operations.completed`).
