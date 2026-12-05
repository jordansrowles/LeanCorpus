namespace Rowles.LeanCorpus.Index;

/// <summary>Lifecycle state of a <see cref="LeanCorpusIndexHandle"/>.</summary>
public enum LeanCorpusIndexState
{
    /// <summary>The handle is opening its resources.</summary>
    Opening,

    /// <summary>The handle admits operations and searches.</summary>
    Open,

    /// <summary>Close has started: new operations are refused while admitted work drains.</summary>
    Quiescing,

    /// <summary>Admitted work has drained and the writer and directory are being released.</summary>
    Closing,

    /// <summary>Every resource was released. The directory can be opened again.</summary>
    Closed,

    /// <summary>Close failed. Resources may still be owned; see <see cref="LeanCorpusIndexDiagnostics.LastCloseFailure"/>.</summary>
    Faulted,
}

/// <summary>Health of a <see cref="LeanCorpusIndexHandle"/>.</summary>
public enum LeanCorpusIndexHealth
{
    /// <summary>The last commit and refresh succeeded.</summary>
    Healthy,

    /// <summary>A commit or refresh failed; earlier committed state stays searchable.</summary>
    Degraded,

    /// <summary>The writer or the handle failed and the index must be reopened.</summary>
    Faulted,
}

/// <summary>The most recent failure recorded by a <see cref="LeanCorpusIndexHandle"/>.</summary>
/// <param name="Component">The component that failed, for example <c>commit</c>, <c>refresh</c>, <c>writer</c> or <c>close</c>.</param>
/// <param name="Exception">The failure.</param>
/// <param name="OccurredAt">When the failure was recorded.</param>
public sealed record LeanCorpusIndexFailure(string Component, Exception Exception, DateTimeOffset OccurredAt);

/// <summary>A point-in-time view of a <see cref="LeanCorpusIndexHandle"/>'s lifecycle and health.</summary>
/// <param name="RuntimeId">Identifies this handle's physical runtime; a reopened index has a new identifier.</param>
/// <param name="State">The lifecycle state.</param>
/// <param name="Health">The health.</param>
/// <param name="WritesAllowed">Whether write operations are admitted.</param>
/// <param name="SearchesAllowed">Whether searches are admitted.</param>
/// <param name="ReopenRequired">Whether the handle failed and the index must be closed and opened again.</param>
/// <param name="ActiveOperations">Operations currently admitted.</param>
/// <param name="ActiveSearcherLeases">Searcher leases currently held.</param>
/// <param name="CurrentGeneration">The commit generation the current searcher reads.</param>
/// <param name="ConsecutiveRefreshFailures">Refresh attempts that have failed since the last successful refresh.</param>
/// <param name="LastRefreshFailure">The last refresh failure, if the most recent refresh failed.</param>
/// <param name="LastFailure">The most recent failure of any component.</param>
/// <param name="LastCloseFailure">The close failure, when <see cref="State"/> is <see cref="LeanCorpusIndexState.Faulted"/>.</param>
public sealed record LeanCorpusIndexDiagnostics(
    Guid RuntimeId,
    LeanCorpusIndexState State,
    LeanCorpusIndexHealth Health,
    bool WritesAllowed,
    bool SearchesAllowed,
    bool ReopenRequired,
    int ActiveOperations,
    int ActiveSearcherLeases,
    int CurrentGeneration,
    long ConsecutiveRefreshFailures,
    Exception? LastRefreshFailure,
    LeanCorpusIndexFailure? LastFailure,
    Exception? LastCloseFailure);
