# Designing reproducible chaos cases

Keep engine-independent replay, mutation, shrinking, tracing and evidence code here.
Core and Native AOT smoke tests compile these sources directly. Keep the sources
free of engine, xUnit, FsCheck and test platform dependencies.

Shared CodecKit probes live alongside this directory in `CodecKit/`. They consume
the codec contracts and accept a caller-supplied context and reader prefix.
Core-specific adapters live in `Tests.Core/Foundation/Chaos/`. Use the indexing
fixtures, recovery probe, storage plans and evidence adapters from there.
Subsystem test directories own the scenarios and assertions.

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

Every replay is one versioned JSON envelope (`Replay/ChaosReplayEnvelope.cs`). It records the
case identifier, the kind, the original input identity (length and SHA-256),
byte mutations, segment ends, the target format version, the frozen I/O plan
and the command sequence, as each kind needs. Parsing enforces execution
limits on bytes, steps, commands, command length and I/O rules, rejects
rooted, parent or drive-qualified relative paths, and fails on a stale input,
format, version or region instead of replaying something else.

Save the `Chaos replay` (or `Frame replay`) attachment from the failing test as
JSON and pass the file to the managed test command. It chooses the consumer
by kind and supplies an absolute path. A missing or mismatched file fails the run.

| Kind | Test |
| --- | --- |
| `Codec` | `CodecChaosTests.ReplayCodecCase` |
| `Frame` | `CodecChaosTests.ReplayCataloguedFrame` |
| `Storage` | `StorageMatrixTests.ReplayStorageCase` |
| `Recovery` | `RecoveryCommandTests.ReplayRecoveryCase` |

```sh
./devops test core --replay ./case.json --framework net10.0
```

Each test rebuilds its fixture in an owned directory under the chaos area.
Without a replay request the tests exercise saved regression cases.
The runner uses `CHAOS_REPLAY_FILE` internally. Setting it manually requires
selecting exactly the corresponding consumer. Recovery commands are plain text: `Add()`, `Commit()`,
`Arm(PartialMarker|FailedRename|PartialData, prefix)`, `Clear()`, `Restart()`,
`PowerLoss(Normal|Aggressive)`, `Corrupt()` and `Delete()`.

Storage cases record either a profile exercise or the ordered commit protocol.
Profile execution uses the complete recorded budget and rule list. The commit
matrix accepts one fault per case. It rejects extra rules, budgets and unknown
command sequences.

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
