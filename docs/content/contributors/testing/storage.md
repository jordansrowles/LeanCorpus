# Storage faults and crash recovery

```bash
./devops test core --filter 'FullyQualifiedName~StorageFaultTests'
```

Use a fresh directory for each case. The storage adapter in `Tests.Core/Foundation/Chaos/Storage/` observes operations made through the engine's filesystem helpers under the registered root. A direct call to `File.WriteAllBytes` bypasses the adapter.

## Inject a partial write

In `Store/Chaos/StorageFaultTests.cs`, `Root()` creates a directory owned by the test. This rule writes two bytes of the first matching payload before raising an I/O error.

```csharp
string root = Root();
using var plan = new StorageFaultPlan(root,
    new StorageRule(FileOperation.Write, StorageEffect.PartialWrite, ".pending", Bytes: 2));
string path = Path.Combine(root, "marker.pending");
try
{
    using (var output = FileOpenRetry.CreateTrackedIndexFile(path))
        Assert.Throws<IOException>(() => output.Write([1, 2, 3, 4]));

    Assert.Equal(1, plan.HitCount(0));
    Assert.Null(plan.ObservationFailure);
    Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path));
}
finally
{
    DirtyFileTracker.Forget(path);
}
```

Check the hit count, the observer and the file separately. An unrelated I/O error could satisfy the exception assertion alone. Dispose the plan before checking ordinary behaviour on the same path.

## Choose the failure

Use `Occurrence` to select a repeated operation, `RelativePath` to narrow the match and `After` to wait for a writer checkpoint. For a publication failure, commit once, prepare the next generation, then fail the move to its final marker. Reopen and verify the previously committed IDs.

`StorageMatrixTests` exercises one fault per commit case. For a combination of rules, choose a profile and retain its frozen plan. The profiles are `WindowsContention`, `Antivirus`, `LowDisk`, `SlowStorage`, `Durability` and `Hostile`. A simulated sharing fault cannot establish actual Windows sharing behaviour. Verify that separately on Windows.

## Crash recovery

```bash
./devops test core --filter 'FullyQualifiedName~PublicationCrashTests'
```

The child process journals observed writes and barriers outside the index directory. After termination, the parent creates independent copies. The durability oracle uses the journal to model what survives.

| Copy | What the test opens |
| --- | --- |
| Process crash | The files left by the terminated child. |
| Normal power loss | The observed namespace with unsynced data lost. |
| Aggressive power loss | Unsynced data lost and names reverted to the last directory barrier. |

Compare the recovered generation and exact document IDs with the permitted outcome at the selected checkpoint. A successful reopen alone cannot detect a lost commit. Keep the journal and the [replay evidence](chaos.md) with the failure.

[Choose another test](index.md) · [ADR062](../../articles/ADRs/ADR062-deterministic-chaos-seams.md)
