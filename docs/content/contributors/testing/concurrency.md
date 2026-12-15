# Concurrency and sync points

```bash
./devops test core --filter 'FullyQualifiedName~DeterministicScheduleTests'
```

Use a sync point to prove an ordering. For example, pause a merge before publication and check that a commit can complete while the merge remains paused. A sleep cannot establish that the merge reached the point you intended.

## Pause one occurrence

This example uses the `Point` enum in `Index/Unit/DeterministicScheduleTests.cs`. The schedule belongs to one owner. A hit on another owner cannot release this wait.

```csharp
await using var schedule = new DeterministicSchedule<Point>(this, TimeSpan.FromSeconds(10));
schedule.Pause(new(Point.Pause));
var worker = schedule.HitAsync(this, Point.Pause).AsTask();
schedule.Track(worker);
try
{
    await schedule.WaitAsync(new(Point.Pause), TestContext.Current.CancellationToken);
    Assert.False(worker.IsCompleted);
}
finally
{
    schedule.Resume(new(Point.Pause));
}
await worker;
```

For a real operation, register the adapter on the writer being exercised and let the worker reach the point through its normal code path. Use `Hit` in a synchronous callback and `HitAsync` in an asynchronous one. Distinguish repeated hits by occurrence and overlapping work by operation ID. A thread ID can change across an await.

## Avoid deadlocks

Check which locks the paused worker holds and which locks the releasing operation needs. Choose an unlocked rendezvous when they overlap. Keep one deadline for the whole schedule. On failure, release the waiter, drain tracked work and dispose the registration so observer failures surface.

Publication checkpoints record progress. Inject a failure at the [I/O operation](storage.md) that should fail. A throwing observer can interrupt cleanup and test a different path.

[Choose another test](index.md)
