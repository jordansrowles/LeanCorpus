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
