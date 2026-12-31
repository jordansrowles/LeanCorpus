namespace Rowles.LeanCorpus.Server.Core.Operations;

/// <summary>The budgets an <see cref="OperationRegistry"/> enforces.</summary>
/// <param name="MaximumConcurrent">How many operations run at once.</param>
/// <param name="MaximumQueued">How many accepted operations may wait for a worker or a target, across all targets.</param>
/// <param name="MaximumQueuedPerTarget">How many accepted operations may wait for one target.</param>
/// <param name="MaximumRetained">How many operations the registry keeps; only finished ones are dropped.</param>
internal sealed record OperationLimits(int MaximumConcurrent, int MaximumQueued, int MaximumQueuedPerTarget, int MaximumRetained);
