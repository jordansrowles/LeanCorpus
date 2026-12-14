# Designing reproducible chaos cases

Issue #126 introduces deterministic codec and storage faults. These are the
acceptance criteria for contributors adding cases.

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

## Replay a failed frame

Save the `Frame replay` attachment from `EveryCataloguedFrameRejectsCorruption`
as JSON. Give the test an absolute path so that changing the process working
directory does not change the input.

```sh
CHAOS_FRAME_REPLAY_FILE="$PWD/frame.json" ./devops test core --framework net10.0 --filter 'FullyQualifiedName~CodecChaosTests.ReplayCataloguedFrame'
```

The test rebuilds the fixture in its own directory. It checks the format ID,
version, body size, region and exact mutation against the current catalogue
before trying the damaged frame. An obsolete case fails explicitly. Without
the variable, the test checks a valid replay and a stale region.

The storage profiles use a non-negative seed to choose a concrete budget,
delay, offset or enumeration permutation before execution. Use `--diagnostics`
to include ordinary operations in the fault trace. Failed marker moves attach
the trace and, in diagnostic runs, the writer's Store checkpoints.

## Preserve a failure

Record a stable case identifier, concrete mutation or I/O plan, occurrence,
segment layout and command sequence. Shrink both the commands and their embedded
plans. Attach the minimal replay and bounded trace to the failing test through
the existing evidence route. Keep a direct regression alongside the property.

## Check format coverage on 5.0

Enumerate the file descriptors in `CodecCatalog.Default.Files` on this branch.
For each new postings or size-reduction format, generate valid input with the
production writer and verify the clean round trip before applying mutations.
Include existing compatibility fixtures for older readable versions. Apply frame
mutations only to regions present in that version.

Require a registered case or an asserted exemption with a reason for every
descriptor. A new descriptor without either must fail the completeness check.
