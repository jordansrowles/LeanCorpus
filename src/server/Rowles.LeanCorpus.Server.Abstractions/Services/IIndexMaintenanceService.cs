using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

namespace Rowles.LeanCorpus.Server.Abstractions.Services;

/// <summary>Explicit, synchronous index maintenance operations.</summary>
/// <remarks>Long-running maintenance moves to the server-owned operation registry (ADR-S007) when it exists.</remarks>
public interface IIndexMaintenanceService
{
    /// <summary>Commits pending writes and refreshes visibility.</summary>
    ValueTask<ServiceResult<IndexMaintenanceResponse>> CommitAsync(string indexName, CancellationToken cancellationToken = default);

    /// <summary>Force-merges the index down to at most <paramref name="maxSegments"/> segments.</summary>
    ValueTask<ServiceResult<IndexMaintenanceResponse>> ForceMergeAsync(string indexName, int maxSegments, CancellationToken cancellationToken = default);
}
