using System.Diagnostics;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

namespace Rowles.LeanCorpus.Server.AdminUI.DependencyInjection;

public sealed partial class LeanCorpusIndexAdminServices
{
    #region Maintenance

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IndexMaintenanceResponse>> CommitAsync(string indexName, CancellationToken cancellationToken = default)
    {
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireWritableAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<IndexMaintenanceResponse>(failure);
        Stopwatch elapsed = Stopwatch.StartNew();
        int before = SegmentCount(index!);
        index!.Commit(refresh: true);
        return Success(Maintenance(index, indexName, "commit", before, elapsed));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IndexMaintenanceResponse>> ForceMergeAsync(string indexName, int maxSegments, CancellationToken cancellationToken = default)
    {
        if (maxSegments < 1)
            return Failed<IndexMaintenanceResponse>(new ApiFailure(ApiFailureCodes.InvalidRequest, "The maximum segment count must be at least 1."));
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireWritableAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<IndexMaintenanceResponse>(failure);
        Stopwatch elapsed = Stopwatch.StartNew();
        int before = SegmentCount(index!);
        using (LeanCorpusIndexOperation operation = index!.EnterOperation())
        {
            operation.Writer.ForceMerge(maxSegments);
            operation.Commit(refresh: true);
        }
        return Success(Maintenance(index, indexName, "forcemerge", before, elapsed));
    }

    private static IndexMaintenanceResponse Maintenance(LeanCorpusIndexReference index, string indexName, string operation, int before, Stopwatch elapsed)
    {
        using SearcherLease lease = index.AcquireSearcher();
        int after = lease.Searcher.GetIndexSize().SegmentCount;
        return new IndexMaintenanceResponse(indexName, operation, lease.CommitGeneration, before, after, Math.Max(0, before - after), elapsed.Elapsed.TotalMilliseconds);
    }

    private static int SegmentCount(LeanCorpusIndexReference index)
    {
        using SearcherLease lease = index.AcquireSearcher();
        return lease.Searcher.GetIndexSize().SegmentCount;
    }

    #endregion
}
