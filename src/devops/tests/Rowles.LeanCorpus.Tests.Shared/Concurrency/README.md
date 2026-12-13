# Writing deterministic concurrency tests

Issue #171 introduces a shared scheduling controller. This guide describes the
planned contract for tests migrating from individual callbacks.

## Choose a safe rendezvous

Identify the owner, operation and occurrence. Two writers can share a configuration
and an asynchronous operation can resume on another thread. Neither the configuration
nor a thread identifier uniquely identifies the work.

Record the locks held at each point and the resources already transferred to the
worker. Reject a wait if the releasing operation needs a lock held by the waiter.
Allow faults only where the caller can still perform all required clean-up.

## Prove that a merge allows commit to progress

1. Arrange enough segments for a background merge and register on that writer.
2. Pause the first matching merge at an unlocked point before publication.
3. Start a commit and require it to complete while the merge is still paused.
4. Release the merge, drain the worker and verify the committed data on reopen.

Use a bounded deadline for the whole test. A timeout must report the expected
occurrence, recent hits and outstanding workers. In a finally block, detach the
registration, release every waiter and collect worker failures even if an
assertion failed. A sleep cannot establish ordering.

Keep the controller independent of Engine types. Source-link it into the owning
test project and keep the adapter beside the tests that understand the operation.

## Server scheduling on 5.0

Bind the adapter to the runtime that owns the refresh, receipt, reservation or
save. Await asynchronous rendezvous and run continuations asynchronously. Exercise
two independent runtimes and verify that pausing one leaves the other free to
progress. Cancel a paused operation and check that disposal drains its callbacks.

Keep the one-shot persistence failure slot separate. A notification that a save
is about to begin cannot replace the failure returned by persistence itself.
