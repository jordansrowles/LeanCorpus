# Designing reproducible chaos cases

Issue #126 introduces deterministic codec and storage faults. These are the
planned acceptance criteria for contributors adding cases.

## Capture the baseline

Before migrating a test, record its existing assertion and the fault it exercises.
Run the following from the repository root on the same host and revision.

```sh
./devops test core --category Chaos --framework net10.0
./devops test core --category Chaos --framework net10.0 --count 3
```

Record each duration, failure and run identifier. Retain the original test until
the replacement demonstrates equivalent coverage.

## Separate the trigger, fault and assertion

For a failed publication, first commit generation N. Observe
`CommitMarkerTemporaryPersisted` and arm the next matching marker move in the
owned directory. Inject the failure at the move. Never throw from a checkpoint.
After terminating the child, reopen in a fresh process and verify that generation
N remains readable. Classify any rejection of the attempted generation separately.

For a partial write, verify the actual prefix on disk before recovery. For a
failed codec decode, compare the reader position before and after the call,
independently of the exception classification.

## Preserve a failure

Record a stable case identifier, concrete mutation or I/O plan, occurrence,
segment layout and command sequence. Shrink both the commands and their embedded
plans. Attach the minimal replay and bounded trace to the failing test through
the existing evidence route. Keep a direct regression alongside the property.
