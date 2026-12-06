using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;
using Rowles.LeanCorpus.Server.Core.Runtime;

namespace Rowles.LeanCorpus.Server.Core.Services;

public sealed partial class LocalServerCore
{
    #region Search diagnostics

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SlowQueryLogResponse>> GetSlowQueriesAsync(CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadDiagnostics, null, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<SlowQueryLogResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<SlowQueryLogResponse>(start.Context, failure);
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, _diagnostics.SlowQueries());
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SearchAnalyticsResponse>> GetSearchAnalyticsAsync(string indexName, CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadDiagnostics, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<SearchAnalyticsResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<SearchAnalyticsResponse>(start.Context, failure);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<SearchAnalyticsResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, _diagnostics.Analytics(entry!.Registration.Name));
    }

    #endregion
}
