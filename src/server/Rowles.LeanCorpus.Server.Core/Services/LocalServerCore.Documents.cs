using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Runtime;

namespace Rowles.LeanCorpus.Server.Core.Services;

public sealed partial class LocalServerCore
{
    #region Document reads

    /// <inheritdoc />
    public async ValueTask<ServiceResult<DocumentResponse>> GetAsync(string indexName, string documentId, CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitDocumentReadAsync(start, indexName, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<DocumentResponse>(start.Context, refused.Failure);
        if (string.IsNullOrWhiteSpace(documentId))
            return Failure<DocumentResponse>(start.Context, new ApiFailure(ApiFailureCodes.InvalidDocumentId, "A document ID is required."));
        MultiGetResponse read = await LocalExecutor.GetDocumentsAsync(Entry(indexName).Handle, [documentId], cancellationToken).ConfigureAwait(false);
        DocumentResponse document = read.Documents[0];
        return document.Found
            ? Success(start.Context, document)
            : Failure<DocumentResponse>(start.Context, new ApiFailure(ApiFailureCodes.DocumentNotFound, "The document does not exist."));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<MultiGetResponse>> MultiGetAsync(string indexName, MultiGetRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitDocumentReadAsync(start, indexName, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<MultiGetResponse>(start.Context, refused.Failure);
        if (request.DocumentIds is null || request.DocumentIds.Count < 1 || request.DocumentIds.Count > _options.MaximumMultiGetDocuments)
            return Failure<MultiGetResponse>(start.Context, new ApiFailure(ApiFailureCodes.InvalidMultiGetRequest, $"Request between 1 and {_options.MaximumMultiGetDocuments} document IDs."));
        MultiGetResponse read = await LocalExecutor.GetDocumentsAsync(Entry(indexName).Handle, request.DocumentIds, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, read);
    }

    private async ValueTask<Refusal?> AdmitDocumentReadAsync(OperationStart start, string indexName, CancellationToken cancellationToken)
    {
        if (start.Failure is { } authenticationFailure)
            return new Refusal(authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return new Refusal(failure);
        if (await AdmitLocalSearchAsync(start, cancellationToken).ConfigureAwait(false) is { } searchFailure)
            return new Refusal(searchFailure);
        return TryGetEntry(indexName, out _) ? null : new Refusal(new ApiFailure(IndexNotFound, IndexNotFoundMessage));
    }

    #endregion

    #region Delete by query

    /// <inheritdoc />
    public async ValueTask<ServiceResult<DeleteByQueryResponse>> DeleteByQueryAsync(string indexName, DeleteByQueryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.WriteDocuments, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<DeleteByQueryResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<DeleteByQueryResponse>(start.Context, failure);
        OperationRoute route = await _ports.Router.RouteAsync(new OperationRouteRequest(start.Context, true), cancellationToken).ConfigureAwait(false);
        if (route is RejectedRoute or RemoteRoute)
            return Failure<DeleteByQueryResponse>(start.Context, new ApiFailure(ApiFailureCodes.RouteUnavailable, "The write cannot execute on this server."));
        if (await RequireLocalFeatureAsync(cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<DeleteByQueryResponse>(start.Context, featureFailure);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<DeleteByQueryResponse>(start.Context, new ApiFailure(IndexNotFound, IndexNotFoundMessage));
        if (!Enum.IsDefined(request.Durability))
            return Failure<DeleteByQueryResponse>(start.Context, new ApiFailure(ApiFailureCodes.InvalidDurability, "The requested write durability is not recognised."));
        if (request.Durability is RequestedWriteDurability.Quorum or RequestedWriteDurability.Replicated)
            return Failure<DeleteByQueryResponse>(start.Context, new ApiFailure(ApiFailureCodes.DurabilityNotSupported, "Community Server supports Memory and LocalFsync write durability only."));

        LocalWriteResult local;
        int deleted;
        try
        {
            (local, deleted) = await LocalExecutor.DeleteByQueryAsync(entry!.Handle, request, cancellationToken).ConfigureAwait(false);
        }
        catch (LocalExecutionException exception)
        {
            await PublishAuditAsync(start.Context, false, exception.Failure.Code, cancellationToken).ConfigureAwait(false);
            return Failure<DeleteByQueryResponse>(start.Context, exception.Failure);
        }
        BulkOperationCounter.Add(deleted);
        WriteAcknowledgement acknowledgement = await _ports.WriteAcknowledgements.AcknowledgeAsync(
            new WriteCommitState(start.Context, indexName, local.SequenceNumber, local.Committed, request.Refresh && local.Committed && deleted > 0), cancellationToken).ConfigureAwait(false);
        WriteToken? token = deleted == 0
            ? null
            : new WriteToken(1, entry.Registration.Id, local.SequenceNumber, local.Receipt?.CommitGeneration, local.Receipt?.ContentToken);
        await PublishAuditAsync(start.Context, acknowledgement.IsAcknowledged, acknowledgement.IsAcknowledged ? null : ApiFailureCodes.WriteNotAcknowledged, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, new DeleteByQueryResponse(deleted, acknowledgement.IsAcknowledged, local.Receipt?.CommitGeneration ?? local.VisibleGeneration, token));
    }

    #endregion

    /// <summary>The built-in executor; document reads and delete-by-query are not part of the public executor contract.</summary>
    private LocalIndexExecutor LocalExecutor => _executor as LocalIndexExecutor
        ?? throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.FeatureUnavailable, "This operation needs the built-in local executor."));

    private IndexRuntimeEntry Entry(string indexName) =>
        TryGetEntry(indexName, out IndexRuntimeEntry? entry) ? entry! : throw new LocalExecutionException(new ApiFailure(IndexNotFound, IndexNotFoundMessage));

    private sealed record Refusal(ApiFailure Failure);

    #region Bulk writes

    /// <inheritdoc />
    public async ValueTask<ServiceResult<BulkDocumentsResponse>> BulkAsync(BulkDocumentsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.WriteDocuments, request.IndexName, null, request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<BulkDocumentsResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<BulkDocumentsResponse>(start.Context, failure);

        OperationRoute route = await _ports.Router.RouteAsync(new OperationRouteRequest(start.Context, true), cancellationToken).ConfigureAwait(false);
        if (route is RejectedRoute or RemoteRoute)
            return Failure<BulkDocumentsResponse>(start.Context, new ApiFailure(ApiFailureCodes.RouteUnavailable, "The write cannot execute on this server."));
        if (await RequireLocalFeatureAsync(cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<BulkDocumentsResponse>(start.Context, featureFailure);
        if (!TryGetEntry(request.IndexName, out IndexRuntimeEntry? entry))
            return Failure<BulkDocumentsResponse>(start.Context, new ApiFailure(IndexNotFound, IndexNotFoundMessage));
        if (request.Operations is null || request.Operations.Count < 1 || request.Operations.Count > _options.MaximumBulkOperations)
            return Failure<BulkDocumentsResponse>(start.Context, new ApiFailure(ApiFailureCodes.InvalidBulkRequest, "The request contains an invalid number of document operations."));
        if (!Enum.IsDefined(request.Durability))
            return Failure<BulkDocumentsResponse>(start.Context, new ApiFailure(ApiFailureCodes.InvalidDurability, "The requested write durability is not recognised."));
        if (request.Durability is RequestedWriteDurability.Quorum or RequestedWriteDurability.Replicated)
            return Failure<BulkDocumentsResponse>(start.Context, new ApiFailure(ApiFailureCodes.DurabilityNotSupported, "Community Server supports Memory and LocalFsync write durability only."));

        IdempotencyStore.Reservation? reservation = null;
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            IdempotencyStore idempotency = _idempotency.GetOrAdd(entry!.Registration.Id, _ => new IdempotencyStore(_options.MaximumIdempotencyEntries));
            string fingerprint = Fingerprint(request);
            string scopedKey = start.Context.Caller.SubjectId + ":" + request.IdempotencyKey;
            while (reservation is null)
            {
                // The key is claimed before the write runs: one request executes, identical ones replay its outcome
                // and a different request with the same key is refused before it changes anything.
                IdempotencyStore.Lookup lookup = idempotency.Claim(scopedKey, fingerprint);
                if (lookup.Conflict)
                    return Failure<BulkDocumentsResponse>(start.Context, new ApiFailure(ApiFailureCodes.IdempotencyConflict, "The idempotency key was already used for a different request."));
                if (lookup.Pending is { } pending)
                {
                    if (await pending.WaitAsync(cancellationToken).ConfigureAwait(false) is { } replay)
                        return Success(start.Context, replay);
                    // The request that held the key failed without a response, so the key is free to claim again.
                    continue;
                }
                reservation = lookup.Reservation;
            }
        }

        using IdempotencyStore.Reservation? claimed = reservation;
        BulkOperationCounter.Add(request.Operations.Count);
        LocalWriteResult local = await _executor.WriteAsync(start.Context, entry!.Handle, request, cancellationToken).ConfigureAwait(false);
        foreach (BulkDocumentResult item in local.Items)
            if (!item.Accepted)
                BulkFailureCounter.Add(1);
        WriteAcknowledgement acknowledgement = await _ports.WriteAcknowledgements.AcknowledgeAsync(
            new WriteCommitState(start.Context, request.IndexName, local.SequenceNumber, local.Committed, request.Refresh && local.Committed && local.AcceptedOperations > 0), cancellationToken).ConfigureAwait(false);
        WriteToken? token = local.AcceptedOperations == 0
            ? null
            : new WriteToken(1, entry.Registration.Id, local.SequenceNumber, local.Receipt?.CommitGeneration, local.Receipt?.ContentToken);
        BulkDocumentsResponse response = new(local.Items, acknowledgement.IsAcknowledged, local.Receipt?.CommitGeneration ?? local.VisibleGeneration, token);
        claimed?.Complete(response);
        await PublishAuditAsync(start.Context, acknowledgement.IsAcknowledged, acknowledgement.IsAcknowledged ? null : ApiFailureCodes.WriteNotAcknowledged, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, response);
    }

    private static string Fingerprint(BulkDocumentsRequest request)
    {
        string serialised = JsonSerializer.Serialize(request, ServerJsonSerialiserContext.Default.BulkDocumentsRequest);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialised)));
    }

    #endregion
}
