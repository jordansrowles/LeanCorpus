namespace Rowles.LeanCorpus.Index;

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
