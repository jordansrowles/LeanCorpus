using System.Diagnostics;
using Rowles.LeanCorpus.Diagnostics;

namespace Rowles.LeanCorpus.Index.Indexer;

public sealed partial class IndexWriter
{
    // The deletes made before the cut, until they are applied. Null when there is no unfinished cut.
    private PendingDeleteQueue? _deletesBeforeCut;

    /// <summary>
    /// Runs <paramref name="complete"/> under the write lock once every change made before this call is in the writer's
    /// segments (ADR061). The write lock is not held while the buffered documents are written, which can take seconds, so
    /// updates and deletes go on. They belong to the next commit or refresh: an update holds the write lock, so it is
    /// wholly before the cut or wholly after it. The caller holds <see cref="CommitLock"/>.
    /// </summary>
    /// <param name="context">The diagnostics of the commit, or <see langword="null"/> when there is none.</param>
    /// <param name="complete">What to do with the segments.</param>
    internal T AtCut<T>(CommitDiagnosticsContext? context, Func<T> complete)
    {
        Debug.Assert(_commitLock.IsHeldByCurrentThread, "AtCut requires the caller to hold the commit lock.");
        context?.BeginPhase(CommitPhase.Flush);
        BeginCut();
        try
        {
            _flushCoordinator.WaitForHeld();
            lock (_writeLock)
            {
                DwptManager.WaitForPendingFlushes(this);
                // The writer may have failed while this waited, with only part of a change left in it.
                ThrowIfIndexingFailedWithCause();
                context?.EndPhase(CommitPhase.Flush);
                CommitManager.ApplyPendingDeletes(this, context);
                return complete();
            }
        }
        finally
        {
            AbandonCut();
        }
    }

    /// <summary>
    /// Hands over everything buffered to be written and sets the queued deletes aside. Until
    /// <see cref="ApplyAllPendingDeletes"/> has applied them, no later document is published, because the delete that
    /// belongs to it is not applied either.
    /// </summary>
    private void BeginCut()
    {
        lock (_writeLock)
        {
            ThrowIfFlushFailed();
            DwptManager.FlushDwptPool(this);
            _flushCoordinator.HoldLater();
            _deletesBeforeCut = _deleteQueue;
            _deleteQueue = new PendingDeleteQueue();
        }
    }

    /// <summary>
    /// Throws what made the writer fail, if it did. Waits for the flushes first and removes them, so that their memory is
    /// free and <see cref="Dispose"/> does not report the same failure again.
    /// </summary>
    internal void ThrowIfFlushFailed()
    {
        if (HasIndexingFailed && _flushCoordinator.HasPendingFlush)
        {
            lock (_writeLock)
                DwptManager.WaitForPendingFlushes(this);
        }

        ThrowIfIndexingFailedWithCause();
    }

    /// <summary>
    /// Gives up a cut whose deletes were not applied, so that the next one includes everything. Does nothing otherwise.
    /// </summary>
    private void AbandonCut()
    {
        lock (_writeLock)
        {
            if (_deletesBeforeCut is not { } deletes)
                return;
            deletes.Append(_deleteQueue);
            _deleteQueue = deletes;
            _deletesBeforeCut = null;
            _flushCoordinator.ReleaseLater();
        }
    }
}
