---
adr: ADR-S007
title: "Long-running operations registry"
date: 2026-12-06
last-updated: 2026-12-06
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
3. **Scheduling.** Operations wait in one ordered queue. Each operation carries scheduling keys for the physical targets it touches: an index's registration, resolved through any alias when the operation starts, or the reserved name for a restore. At most `MaximumConcurrentOperations` run at once; an operation starts only when none of its keys is held by a running operation or claimed by an earlier queued one, so work on one target runs in arrival order and work on other targets is not blocked behind it. A worker is taken only by runnable work.
4. **Admission.** At most `MaximumQueuedOperations` wait in total and `MaximumQueuedOperationsPerIndex` per target. A start over either limit is refused with retryable `operation_queue_full` and is not recorded. An operation keeps the index registration it resolved when started; if that registration is deleted or replaced before the work runs, it fails with `operation_target_changed`.
5. **Shutdown.** Shutdown records queued operations as interrupted, cancels running ones and waits for them within the shutdown timeout. If one is still running at the timeout, shutdown reports a timeout and leaves indexes open, and a later shutdown waits again.
6. **Cancellation.** Cancellation is cooperative. A queued operation is cancelled before it starts. A running one stops at its next safe point; work it already published, such as documents a reindex copied, stays. An offline step, such as a codec migration's rewrite, is not interrupted.
7. **Offline steps.** Work that needs the directory to itself (an executing codec migration, and writing a restored backup) uses the index handle's offline step: pending writes are committed, operations are drained, the runtime is disposed, the action runs and the runtime is reopened even when the action fails. A dry-run migration only reads, so the index stays online.
8. **Backups.** Backups live under a server-owned backup root (`{DataRoot}/backups` by default) and are addressed by validated names, never by caller-supplied paths. A backup folder holds the engine backup and a `server-backup.json` descriptor with the index registration, so a restore recreates the schema, topology and settings the data was written with. A backup is written to a staging folder and published by renaming it. An incremental backup names a parent backup of the same index; restore resolves the chain.
9. **Restore** creates a new index; it never overwrites an existing one. It reserves the name, creates the registration and storage unpublished, writes the backup through the offline step, and publishes the index only on success. Until then the name resolves to nothing and cannot be created again. If the restore fails, only the storage it created is deleted and the reservation is released.
10. **Reindex and aliases.** A reindex with `swapAlias` moves the alias only when every document was copied. When any document is rejected, the operation fails with `reindex_incomplete`, keeps the alias where it was, and still reports its partial result.
11. **Watch.** `Watch` streams the current status, then every change, and ends after the terminal state. Every state change is delivered; progress within a state may be coalesced for a slow reader. Watching holds no index resources, and REST clients poll `GET /v1/operations/{id}` instead.
12. **Access.** Starting and cancelling use `ManageOperations` (Administrator). Reading, listing, watching and listing backups use `ReadOperations` (Operator), because records name their actor.

## Rationale

Persisting only state changes keeps the write rate independent of progress reporting while still making restart reports accurate. Keys rather than names make an alias and its index one target, and claimed keys stop a later operation overtaking an earlier one that is waiting for the same target. Bounded queues turn overload into a retryable refusal instead of unbounded memory and an unbounded `operations.json`. Shutdown that times out keeps storage open because closing it under running work could corrupt or lose that work. One operation per target avoids two operations racing on one directory, such as a backup copying while a migration rewrites, without a global lock. Server-named backups keep the API from becoming a general file-system writer. Restoring into a new index makes the outcome reviewable before an alias swap and keeps a failed restore from damaging live data. Watch reads transitions from the operation itself rather than from per-watcher queues, so a slow or abandoned watcher cannot lose a state change or hold memory.

## Consequences

Delete-by-query stays synchronous and bounded by `MaximumDeleteByQueryDocuments`; bulk import uses `Ingest`. An operation interrupted by a crash must be checked and started again; there is no automatic resume. A long reindex resumes its scan from the last cursor when the scan reaches its maximum duration, so documents written during the copy may or may not be included. Offline steps block searches and writes on that index while they run.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-06 | Proposed | Original decision proposed with the operations registry. | Uncommitted |
| 2026-12-06 | Amended | Ordered queue with scheduling keys, queue admission limits, retained targets, shutdown timeout semantics, reserved restore publication and reindex alias safety. | [9fe24c7cd](https://github.com/jordansrowles/LeanCorpus/commit/9fe24c7cd662bfc32b3122297771b03caa9065ef) |
