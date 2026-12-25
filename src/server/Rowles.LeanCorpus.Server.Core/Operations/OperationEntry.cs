using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

namespace Rowles.LeanCorpus.Server.Core.Operations;

/// <summary>One tracked operation: its latest state, the state changes so far and a signal for watchers.</summary>
internal sealed class OperationEntry(OperationStatus status)
{
    private readonly object _sync = new();
    private readonly List<OperationStatus> _transitions = [status];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _version;

    internal OperationStatus Status { get; private set; } = status;

    internal CancellationTokenSource Cancellation { get; } = new();

    internal Task? Execution { get; set; }

    /// <summary>Applies <paramref name="change"/>; a null result leaves the state alone. Returns whether it changed.</summary>
    internal bool TryUpdate(Func<OperationStatus, OperationStatus?> change)
    {
        TaskCompletionSource signal;
        lock (_sync)
        {
            OperationStatus? next = change(Status);
            if (next is null || Status.IsTerminal)
                return false;
            if (next.State != Status.State)
                _transitions.Add(next);
            Status = next;
            _version++;
            signal = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        signal.TrySetResult();
        return true;
    }

    internal void Report(OperationProgress progress) => TryUpdate(status => status with { Progress = progress });

    internal async IAsyncEnumerable<OperationStatus> WatchAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        int seenTransitions = 0;
        long seenVersion = -1;
        while (true)
        {
            OperationStatus[] missed;
            OperationStatus current;
            long version;
            Task changed;
            lock (_sync)
            {
                // Every state change is replayed; progress within a state is coalesced to the latest report.
                missed = _transitions.Skip(seenTransitions).ToArray();
                seenTransitions = _transitions.Count;
                current = Status;
                version = _version;
                changed = _changed.Task;
            }
            foreach (OperationStatus transition in missed)
            {
                if (transition.State != current.State)
                    yield return transition;
            }
            if (version != seenVersion)
            {
                seenVersion = version;
                yield return current;
            }
            if (current.IsTerminal)
                yield break;
            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
