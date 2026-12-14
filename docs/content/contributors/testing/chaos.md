# Chaos and replay

```bash
./devops test core --area Store --category Chaos --framework net10.0
```

Use the chaos category when a generated input, operation history or hostile condition exposes the risk. Start with a known good fixture. Choose one change, prove it occurred and check a result that would distinguish a real defect from the injected failure.

## Replay one failure

1. Find the failing run under `artifacts/test/runs/<id>/`. Inspect the target's TRX and attachments. For a replay-enabled test, save the original JSON attachment as `case.json`.
2. Use the checkout that produced the case. Keep the fixture and format version unchanged.
3. Run the command below without additional selectors. DevOps selects the consumer from the saved kind.

```bash
./devops test core --replay ./case.json --framework net10.0
```

| Kind | What to inspect |
| --- | --- |
| Codec | Original bytes, prefix, mutation steps and sequence boundaries. |
| Frame | Catalogue entry, format version and named region. |
| Storage | Frozen I/O rules, budget and ordered commands. |
| Recovery | Command history, armed fault and power-loss mode. |

A stale fixture or unsupported command sequence fails validation. Recover the matching source revision before trying to reduce the case. For a fresh diagnostic run, add `--diagnostics` to the original focused test command to include ordinary operations and Store checkpoints.

## Turn a failure into a regression

When the test supplies a reduced case, replay it separately. Check the same assertion failed for the same reason. A shorter sequence that fails at setup does not explain a publication bug. Keep a deterministic regression alongside the generator.

Shared mutation, replay, trace and shrinking code lives in `Rowles.LeanCorpus.Tests.Shared/Chaos/`. Keep engine objects and xUnit assertions in the owning test suite. Core adapters under `Foundation/Chaos/` provide the fixture, indexing, recovery, storage and evidence helpers. Give each replay and shrink attempt a fresh root.

[Choose another test](index.md) · [Generated tests](generated.md) · [Storage faults](storage.md)
