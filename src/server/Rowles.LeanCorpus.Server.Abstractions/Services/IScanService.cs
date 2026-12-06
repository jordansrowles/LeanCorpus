using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

namespace Rowles.LeanCorpus.Server.Abstractions.Services;

/// <summary>Streams every match of a query from one point-in-time snapshot (ADR-S009).</summary>
public interface IScanService
{
    /// <summary>
    /// Authorises the caller, takes a snapshot and returns a cursor over it. The snapshot is held until the cursor is
    /// disposed or the server's maximum scan duration elapses, so callers must dispose the cursor promptly.
    /// </summary>
    ValueTask<ServiceResult<IScanCursor>> OpenScanAsync(string indexName, ScanRequest request, CancellationToken cancellationToken = default);
}
