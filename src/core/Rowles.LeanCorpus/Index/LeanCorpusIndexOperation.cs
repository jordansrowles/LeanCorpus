using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Index;

/// <summary>
/// An admitted operation on a <see cref="LeanCorpusIndexHandle"/>. While it is held, the handle cannot finish closing,
/// so the writer and searchers it gives out stay valid. Dispose it promptly.
/// </summary>
public sealed class LeanCorpusIndexOperation : IDisposable
{
    private readonly PhysicalIndexRuntime _runtime;

    internal LeanCorpusIndexOperation(PhysicalIndexRuntime runtime, PhysicalIndexRuntime.OperationLease lease)
    {
        _runtime = runtime;
        Lease = lease;
    }

    internal PhysicalIndexRuntime.OperationLease Lease { get; }

    /// <summary>
    /// Gets the index writer. Use it only while this operation is held; the handle may release it once the operation
    /// is disposed.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The operation was disposed.</exception>
    /// <exception cref="InvalidOperationException">The handle is read-only.</exception>
    public IndexWriter Writer
    {
        get
        {
            Lease.EnsureOwner(_runtime);
            return _runtime.Writer;
        }
    }

    /// <summary>Commits pending writes.</summary>
    /// <param name="refresh">Whether to refresh searchers after the commit.</param>
    /// <exception cref="InvalidOperationException">The handle is read-only or the writer has failed.</exception>
    public void Commit(bool refresh = false) => _runtime.CommitUnderOperation(Lease, refresh);

    /// <summary>Refreshes searchers to the latest commit.</summary>
    /// <returns><see langword="true"/> when a newer commit became visible.</returns>
    public bool Refresh() => _runtime.RefreshUnderOperation(Lease);

    /// <summary>
    /// Acquires a searcher over the latest refreshed commit. This works while the handle is quiescing, so admitted
    /// work can finish its reads. Dispose the lease to release it.
    /// </summary>
    public SearcherLease AcquireSearcher()
    {
        PhysicalIndexRuntime.PhysicalSearcherLease lease = _runtime.AcquireSearcherUnderOperation(Lease);
        return new SearcherLease(lease.Searcher, lease.CommitGeneration, lease.ContentToken, lease.Dispose);
    }

    /// <summary>Ends the operation.</summary>
    public void Dispose() => Lease.Dispose();
}
