using Rowles.LeanCorpus.Server.AdminUI.Hosting;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.AdminUI.Features.Maintenance;

/// <summary>Refreshes, commits and merges an index for the signed-in user.</summary>
public sealed class MaintenanceActions(LeanCorpusAdminAccess access, IIndexService indices, IIndexMaintenanceService maintenance)
{
    /// <summary>Makes committed changes visible to searches.</summary>
    public ValueTask<ServiceResult<RefreshIndexResponse>> RefreshAsync(string name, CancellationToken cancellationToken = default) =>
        access.RunAsync(AdminPermission.Operate, token => indices.RefreshAsync(new RefreshIndexRequest(name), token), cancellationToken);

    /// <summary>Commits pending writes durably.</summary>
    public ValueTask<ServiceResult<IndexMaintenanceResponse>> CommitAsync(string name, CancellationToken cancellationToken = default) =>
        access.RunAsync(AdminPermission.Operate, token => maintenance.CommitAsync(name, token), cancellationToken);

    /// <summary>Merges the index down to at most the given number of segments, waiting for the merge.</summary>
    public ValueTask<ServiceResult<IndexMaintenanceResponse>> ForceMergeAsync(string name, int maximumSegments, CancellationToken cancellationToken = default) =>
        maximumSegments < 1
            ? ValueTask.FromResult(AdminResults.Invalid<IndexMaintenanceResponse>(ApiFailureCodes.InvalidRequest, "Merge to at least one segment."))
            : access.RunAsync(AdminPermission.Operate, token => maintenance.ForceMergeAsync(name, maximumSegments, token), cancellationToken);
}
