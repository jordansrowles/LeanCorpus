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

## Replay a saved case

Every replay is one versioned JSON envelope (`ChaosReplay.cs`). It records the
case identifier, the kind, the original input identity (length and SHA-256),
byte mutations, segment ends, the target format version, the frozen I/O plan
and the command sequence, as each kind needs. Parsing enforces execution
limits on bytes, steps, commands, command length and I/O rules, rejects
rooted, parent or drive-qualified relative paths, and fails on a stale input,
format, version or region instead of replaying something else.

Save the `Chaos replay` (or `Frame replay`) attachment from the failing test as
JSON and pass its absolute path. The file is read only by the test for its kind.

| Kind | Test |
| --- | --- |
| `Codec` | `CodecChaosTests.ReplayCodecCase` |
| `Frame` | `CodecChaosTests.ReplayCataloguedFrame` |
| `Storage` | `StorageMatrixTests.ReplayStorageCase` |
| `Recovery` | `RecoveryCommandTests.ReplayRecoveryCase` |

```sh
CHAOS_REPLAY_FILE="$PWD/case.json" ./devops test core --framework net10.0 --filter 'FullyQualifiedName~StorageMatrixTests.ReplayStorageCase'
```

Each test rebuilds its fixture in an owned directory under the chaos area.
Without the variable it replays a saved minimal case, so the route is always
exercised. Recovery commands are plain text: `Add()`, `Commit()`,
`Arm(PartialMarker|FailedRename|PartialData, prefix)`, `Clear()`, `Restart()`,
`PowerLoss(Normal|Aggressive)`, `Corrupt()` and `Delete()`.

The storage profiles use a non-negative seed to choose a concrete budget,
delay, offset or enumeration permutation before execution. Use `--diagnostics`
to include ordinary operations in the fault trace and the writer's Store
checkpoints in failure evidence. Evidence is attached only when a test fails.

## Model power loss

`DurabilityOracle` observes data and namespace barriers independently of the
writer. `Normal` keeps the namespace and loses unsynced data. `Aggressive` also
reverts names to the last directory barrier. A child process journals outside
the observed root, and the parent reconciles owned copies after killing it.

## Preserve a failure

Record a stable case identifier, concrete mutation or I/O plan, occurrence,
segment layout and command sequence. Shrink both the commands and their embedded
plans (`ChaosShrinker` moves offsets towards field boundaries and halves
lengths, payloads, budgets and command arguments). Attach the minimal replay and bounded trace to the failing test through
the existing evidence route. Keep a direct regression alongside the property.

## Check format coverage on 5.0

Enumerate the file descriptors in `CodecCatalog.Default.Files` on this branch.
For each new postings or size-reduction format, generate valid input with the
production writer and verify the clean round trip before applying mutations.
Include existing compatibility fixtures for older readable versions. Apply frame
mutations only to regions present in that version.

Require a registered case or an asserted exemption with a reason for every
descriptor. A new descriptor without either must fail the completeness check.
