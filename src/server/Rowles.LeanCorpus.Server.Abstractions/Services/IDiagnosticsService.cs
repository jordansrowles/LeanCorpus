using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

namespace Rowles.LeanCorpus.Server.Abstractions.Services;

/// <summary>Reads in-memory search diagnostics. Both views hold query text, so they need administrative access.</summary>
public interface IDiagnosticsService
{
    /// <summary>Returns the most recent searches that exceeded the slow-query threshold.</summary>
    ValueTask<ServiceResult<SlowQueryLogResponse>> GetSlowQueriesAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns search counts, latency and frequent zero-hit queries for an index.</summary>
    ValueTask<ServiceResult<SearchAnalyticsResponse>> GetSearchAnalyticsAsync(string indexName, CancellationToken cancellationToken = default);
}
