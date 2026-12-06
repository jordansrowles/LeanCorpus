---
adr: ADR-S007
title: "Long-running operations registry"
date: 2026-12-06
status: Proposed
version-added: vNext
summary: "Runs force merge, backup, restore, codec migration and reindex as server-tracked operations with persisted state, bounded concurrency, one operation per target, cancellation at safe points and a Watch stream, and reports operations a restart interrupted as failed."
areas: [server, operations, backup, streaming]
depends-on: [ADR-S002, ADR-S009]
relates-to: [ADR022, ADR041, ADR-S008]
---

# ADR-S007: Long-running operations registry

- **Date:** 2026-12-06
- **Status:** Proposed

## Context

Force merge, backup, restore, codec migration and reindex can run for longer than a request deadline. As unary calls they tie up a connection, cannot be cancelled cleanly and leave no record when the client disconnects or the server restarts. The engine already provides the building blocks: `IndexBackup` takes and restores parent-linked backups ([ADR022](../ADR022-parent-linked-incremental-backups.md)) and retries when a merge removes a file mid-copy, and `IndexCodecMigrator` plans read-only but rewrites only while it holds the directory's write lock. Studio and API clients need one way to start this work, follow its progress and learn its outcome.

## Decision

The Server owns an operation registry. Every start call validates its request, records the operation as `Queued` and returns its status at once; the work runs in the background.

1. **Record.** Each operation has an identifier, a type (`ForceMerge`, `Backup`, `Restore`, `CodecMigration`, `Reindex`), a target, the starting caller as actor, a state (`Queued`, `Running`, `Cancelling`, `Succeeded`, `Failed`, `Cancelled`), timestamps, the latest progress, a type-specific JSON result and a failure.
2. **Persistence and restart truthfulness.** Every state change is written atomically to `operations.json` in the data root; progress is kept in memory only. On start, an operation that is not terminal is recorded as `Failed` with `operation_interrupted`, so a restart never reports work as running or silently drops it. The registry keeps a bounded number of operations, dropping the oldest finished ones first.
3. **Scheduling.** At most `MaximumConcurrentOperations` run at once, and operations on one target run one at a time in arrival order. Shutdown cancels running operations and waits for them, within the shutdown timeout, before indexes close.
4. **Cancellation.** Cancellation is cooperative. A queued operation is cancelled before it starts. A running one stops at its next safe point; work it already published, such as documents a reindex copied, stays. An offline step, such as a codec migration's rewrite, is not interrupted.
5. **Offline steps.** Work that needs the directory to itself (an executing codec migration, and writing a restored backup) uses the index handle's offline step: pending writes are committed, operations are drained, the runtime is disposed, the action runs and the runtime is reopened even when the action fails. A dry-run migration only reads, so the index stays online.
6. **Backups.** Backups live under a server-owned backup root (`{DataRoot}/backups` by default) and are addressed by validated names, never by caller-supplied paths. A backup folder holds the engine backup and a `server-backup.json` descriptor with the index registration, so a restore recreates the schema, topology and settings the data was written with. A backup is written to a staging folder and published by renaming it. An incremental backup names a parent backup of the same index; restore resolves the chain.
7. **Restore** creates a new index; it never overwrites an existing one. If the restore fails, the new index is deleted so the name can be reused.
8. **Watch.** `Watch` streams the current status, then every change, and ends after the terminal state. Every state change is delivered; progress within a state may be coalesced for a slow reader. Watching holds no index resources, and REST clients poll `GET /v1/operations/{id}` instead.
9. **Access.** Starting and cancelling use `ManageOperations` (Administrator). Reading, listing, watching and listing backups use `ReadOperations` (Operator), because records name their actor.

## Rationale

Persisting only state changes keeps the write rate independent of progress reporting while still making restart reports accurate. One operation per target avoids two operations racing on one directory, such as a backup copying while a migration rewrites, without a global lock. Server-named backups keep the API from becoming a general file-system writer. Restoring into a new index makes the outcome reviewable before an alias swap and keeps a failed restore from damaging live data. Watch reads transitions from the operation itself rather than from per-watcher queues, so a slow or abandoned watcher cannot lose a state change or hold memory.

## Consequences

Delete-by-query stays synchronous and bounded by `MaximumDeleteByQueryDocuments`; bulk import uses `Ingest`. An operation interrupted by a crash must be checked and started again; there is no automatic resume. A long reindex resumes its scan from the last cursor when the scan reaches its maximum duration, so documents written during the copy may or may not be included. Offline steps block searches and writes on that index while they run.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-06 | Proposed | Original decision proposed with the operations registry. | Uncommitted |
