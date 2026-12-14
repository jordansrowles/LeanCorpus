---
adr: ADR062
title: "Deterministic chaos tests use owned directories and writer checkpoints"
date: 2026-12-13
last-updated: 2026-12-14
status: Proposed
version-added: v4.2.0
summary: "Inject file faults at the Store boundary and observe publication through a writer-owned test registration."
areas: [store, index, durability, testing]
---

# ADR062: Deterministic chaos tests use owned directories and writer checkpoints

## Context

Flush and merge workers can predate the calling execution context. An ambient
test callback cannot reliably select their file operations. A publication
observer that throws after rename can leave the writer behind the visible index.

## Decision

Use an internal registry keyed by canonical, fixture-owned directories under
the ADR046 chaos area. Prefer the longest matching directory, reject equal
registrations and refuse traversal through links. With no registrations, a
volatile read bypasses path processing and stream decoration.

Resolve a stream observer when the file opens. A decorated write may persist a
prefix and fail. Preserve the underlying tracked close, durable flush and native
handle. Mapping creation retains its dedicated fault slot. Place transient faults
inside the existing retry loops so the platform continues to own retry policy.

A writer may register one observer of ADR055 checkpoints. The observer may
record a hit, arm a file rule or wait with a deadline. It must never propagate
an exception to the writer. Report observer faults separately to the test.
Only a disposable child process may be terminated at a checkpoint.

A file observer sees an operation before it runs and again once it completes,
including directory moves and deletes. A completed operation is never retried:
if the completion callback throws, the funnel reports the failure to the
observer and returns the operation's result.

Durability is modelled in two modes. Normal loses unsynced data and keeps the
namespace; Aggressive also reverts names to the last directory barrier. A child
journals its observations outside the observed root so the parent can reconcile
owned copies after terminating it. Replays share one versioned envelope for
codec, frame, storage, recovery and related command cases, validated against
execution limits and selected through `CHAOS_REPLAY_FILE`.

## Consequences

Retain the existing public API, file formats and durability ordering. Check the
unregistered and unmatched paths against ordinary operations. Treat a killed
process as evidence about process failure. Model lost writes separately, using
observations of flush, file sync and directory sync independent of the writer's
dirty file tracker. Retain failing replay plans through the ADR030 test route.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-13 | Proposed | Define scoped storage faults and publication observations. | #126 |
| 2026-12-14 | Proposed | Report observer completion failures without retry, intercept directory operations, and define power-loss modes and the replay envelope. | #126 |
