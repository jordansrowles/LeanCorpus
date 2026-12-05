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

/// <summary>An open scan over one snapshot.</summary>
public interface IScanCursor : IAsyncDisposable
{
    /// <summary>Total matches in the snapshot.</summary>
    long TotalHits { get; }

    /// <summary>Commit generation of the snapshot.</summary>
    long CommitGeneration { get; }

    /// <summary>When the snapshot is released whether or not the scan has finished. Transports bound their writes by it too.</summary>
    DateTimeOffset ExpiresUtc { get; }

    /// <summary>Reads the next batch, or <see langword="null"/> once every match has been returned.</summary>
    /// <exception cref="ScanExpiredException">The maximum scan duration elapsed; resume with the last cursor.</exception>
    ValueTask<ScanBatch?> ReadNextAsync(CancellationToken cancellationToken = default);
}

/// <summary>Raised when a scan outlives the server's maximum scan duration.</summary>
public sealed class ScanExpiredException(string message) : Exception(message);
