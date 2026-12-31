using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using Rowles.LeanCorpus.Server.Core.QueryTranslation;
using Rowles.LeanCorpus.Server.Core.Runtime;

namespace Rowles.LeanCorpus.Server.Core.Execution;

public sealed partial class LocalIndexExecutor
{
    /// <summary>
    /// Opens a point-in-time scan: a physical runtime pin and one searcher lease are held until the cursor is disposed
    /// or its time runs out, and every batch pages with search-after over that same snapshot.
    /// </summary>
    /// <remarks>
    /// The index's exclusive operation gate is held only while the pin and lease are taken. A cursor can stay open for
    /// the whole scan duration, for example while a gRPC stream waits on HTTP/2 back-pressure, and holding the gate
    /// for that time would block every search and write on the index.
    /// </remarks>
    internal async ValueTask<LocalScanCursor> OpenScanAsync(LocalIndexHandle index, ScanRequest request, Action<LocalScanCursor> onClosed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(request);
        if (request.BatchSize < 1 || request.BatchSize > _options.MaximumScanBatchSize)
            throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.InvalidScanRequest, "The requested batch size is outside the configured limit."));
        IndexRuntime runtime = index.Runtime;
        if (IsRankOnly(request.Query))
            throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.UnsupportedQuery, "Hybrid and more-like-this queries return a ranked list and cannot be scanned."));
        if (!ServerQueryTranslator.TryTranslate(request.Query, runtime.Schema, _options, index.Descriptor.Settings.DefaultField, index.Descriptor.Settings.MaximumQueryClauses, out Query? query, out ApiFailure? queryFailure))
            throw new LocalExecutionException(queryFailure!);
        List<SortField> sorts;
        try
        {
            sorts = BuildSorts(request.Sort is { Count: > 0 } ? request.Sort : [new SortDefinition("_id", SortDirection.Ascending)], runtime.Schema);
        }
        catch (ArgumentException exception)
        {
            throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.InvalidSort, exception.Message));
        }
        if (sorts.Any(static sort => sort.Type == SortFieldType.Score))
            throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.InvalidSort, "Scans cannot sort by score; use stored fields and _id."));
        SearchAfterValue[]? after = null;
        if (request.SearchAfter is { Count: > 0 } && !TryDecodeSearchAfter(request.SearchAfter, sorts, out after))
            throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.InvalidSearchAfter, "Search-after is not a valid cursor for the requested sort order."));

        IDisposable pin;
        SearcherLease lease;
        using (await index.EnterOperationAsync(cancellationToken).ConfigureAwait(false))
        {
            IndexRuntime admitted = index.Runtime;
            pin = admitted.EnterPhysicalOperation();
            try
            {
                lease = admitted.Searchers.AcquireLease();
            }
            catch
            {
                pin.Dispose();
                throw;
            }
        }

        try
        {
            return new LocalScanCursor(lease, pin, query!, sorts, after, request, _options.MaximumScanDuration, onClosed);
        }
        catch
        {
            // Counting can fail, for example on an expansion limit or a read failure. A leaked lease would pin its
            // generation and stop the physical runtime from closing.
            try { lease.Dispose(); }
            finally { pin.Dispose(); }
            throw;
        }
    }

    /// <summary>
    /// A scan over one held snapshot. It ends when its caller disposes it, when its time runs out, or when the server
    /// closes, whichever is first, so a scan nobody closes cannot hold its snapshot or its place.
    /// </summary>
    internal sealed class LocalScanCursor : IScanCursor
    {
        private const string OutOfTime = "The scan exceeded the maximum scan duration. Resume with the last cursor.";
        private const string Stopping = "The scan ended because the server is stopping. Resume with the last cursor once it is back.";

        // Held while a batch is read, so the snapshot is never released under a read.
        private readonly Lock _gate = new();
        private readonly SearcherLease _lease;
        private readonly IDisposable _pin;
        private readonly Query _query;
        private readonly List<SortField> _sorts;
        private readonly ScanRequest _request;
        private readonly Action<LocalScanCursor> _onClosed;
        private readonly Timer _expiry;
        private SearchAfterValue[]? _after;
        private bool _exhausted;
        private bool _disposed;
        private bool _released;
        private string? _ended;

        internal LocalScanCursor(SearcherLease lease, IDisposable pin, Query query, List<SortField> sorts, SearchAfterValue[]? after, ScanRequest request, TimeSpan duration, Action<LocalScanCursor> onClosed)
        {
            _lease = lease;
            _pin = pin;
            _query = query;
            _sorts = sorts;
            _after = after;
            _request = request;
            _onClosed = onClosed;
            // Count once on the held snapshot; every batch reads the same searcher.
            TotalHits = lease.Searcher.Count(query);
            CommitGeneration = lease.CommitGeneration;
            ExpiresUtc = DateTimeOffset.UtcNow + duration;
            _expiry = new Timer(static state => ((LocalScanCursor)state!).End(OutOfTime), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _expiry.Change(duration, Timeout.InfiniteTimeSpan);
        }

        public long TotalHits { get; }

        public long CommitGeneration { get; }

        public DateTimeOffset ExpiresUtc { get; }

        /// <summary>Gets whether the snapshot has been released.</summary>
        internal bool IsReleased
        {
            get
            {
                lock (_gate)
                    return _released;
            }
        }

        public ValueTask<ScanBatch?> ReadNextAsync(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                if (_exhausted)
                    return ValueTask.FromResult<ScanBatch?>(null);
                if (_ended is not null || DateTimeOffset.UtcNow > ExpiresUtc)
                    throw new ScanExpiredException(_ended ?? OutOfTime);
                return ValueTask.FromResult(ReadNext());
            }
        }

        private ScanBatch? ReadNext()
        {
            TopDocs page = _after is null
                ? _lease.Searcher.Search(_query, _request.BatchSize, _sorts, SearchOptions.Default)
                : _lease.Searcher.SearchAfter(_after, _query, _request.BatchSize, _sorts);
            if (page.ScoreDocs.Length == 0)
            {
                _exhausted = true;
                return null;
            }
            ScoreDoc last = page.ScoreDocs[^1];
            SearchHit[] hits = page.ScoreDocs.Select(score => ToSearchHit(_lease, score, _request.IncludeDocuments, _sorts, highlight: null)).ToArray();
            _after = _lease.Searcher.CaptureSortValues(last, _sorts);
            if (page.ScoreDocs.Length < _request.BatchSize)
                _exhausted = true;
            return new ScanBatch(hits, CreateSearchAfter(_lease, last, _sorts));
        }

        /// <summary>Ends the scan because the server is closing, once a batch that is being read is finished.</summary>
        /// <returns><see langword="false"/> when the batch took longer than <paramref name="timeout"/>.</returns>
        internal bool TryStop(TimeSpan timeout)
        {
            if (!_gate.TryEnter(timeout))
                return false;
            try
            {
                _ended ??= Stopping;
                Release();
                return true;
            }
            finally
            {
                _gate.Exit();
            }
        }

        private void End(string reason)
        {
            lock (_gate)
            {
                _ended ??= reason;
                Release();
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                _disposed = true;
                Release();
            }
            return ValueTask.CompletedTask;
        }

        private void Release()
        {
            if (_released)
                return;
            _released = true;
            _expiry.Dispose();
            try
            {
                _lease.Dispose();
            }
            finally
            {
                try { _pin.Dispose(); }
                finally { _onClosed(this); }
            }
        }
    }
}
