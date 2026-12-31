using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

namespace Rowles.LeanCorpus.Server.Abstractions.Services;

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
