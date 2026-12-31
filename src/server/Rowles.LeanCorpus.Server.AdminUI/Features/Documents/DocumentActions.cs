using System.Text.Json;
using Rowles.LeanCorpus.Server.AdminUI.Hosting;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.AdminUI.Features.Documents;

/// <summary>Reads, writes and deletes single documents for the signed-in user.</summary>
public sealed class DocumentActions(LeanCorpusAdminAccess access, IDocumentService documents, IIndexService indices)
{
    /// <summary>Name of the server limit on operations in one bulk request.</summary>
    internal const string BulkLimitName = "MaximumBulkOperations";

    /// <summary>
    /// Reads the server's limit on operations per bulk request, or returns <see langword="null"/> when it is not
    /// published or the user may not read the server's capabilities.
    /// </summary>
    public async ValueTask<int?> BulkLimitAsync(CancellationToken cancellationToken = default)
    {
        if (!(await access.GetAccessAsync(cancellationToken).ConfigureAwait(false)).CanAdminister)
            return null;
        ServiceResult<ServerCapabilities> capabilities = await access.RunAsync(AdminPermission.Administer, token => indices.GetCapabilitiesAsync(token), cancellationToken).ConfigureAwait(false);
        return capabilities.Value?.Limits.TryGetValue(BulkLimitName, out long limit) == true && limit is > 0 and <= int.MaxValue ? (int)limit : null;
    }

    /// <summary>Reads one document by its identifier.</summary>
    public ValueTask<ServiceResult<DocumentResponse>> GetAsync(string indexName, string documentId, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(documentId)
            ? ValueTask.FromResult(AdminResults.Invalid<DocumentResponse>(ApiFailureCodes.InvalidRequest, "Enter a document identifier."))
            : access.RunAsync(AdminPermission.View, token => documents.GetAsync(indexName, documentId, token), cancellationToken);

    /// <summary>Indexes or replaces one JSON document.</summary>
    /// <param name="indexName">Index to write to.</param>
    /// <param name="documentId">Document identifier.</param>
    /// <param name="documentJson">The document as a JSON object.</param>
    /// <param name="refresh">Whether to make the write visible to searches before returning.</param>
    /// <param name="durability">Whether to wait for a durable local commit.</param>
    /// <param name="idempotencyKey">Key that makes a retried write apply once; reuse it only for the same document.</param>
    /// <param name="cancellationToken">Cancels the wait; the write may still have been applied.</param>
    public ValueTask<ServiceResult<BulkDocumentsResponse>> IndexAsync(
        string indexName,
        string documentId,
        string documentJson,
        bool refresh,
        RequestedWriteDurability durability,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(documentId))
            return ValueTask.FromResult(AdminResults.Invalid<BulkDocumentsResponse>(ApiFailureCodes.InvalidRequest, "Enter a document identifier."));
        if (!AdminResults.TryParseObject(documentJson, "document", out JsonElement document, out ApiFailure? invalid))
            return ValueTask.FromResult(AdminResults.Invalid<BulkDocumentsResponse>(invalid!));
        BulkDocumentsRequest request = new(indexName, [new BulkDocumentOperation(DocumentOperationKind.Index, documentId, document)], refresh, idempotencyKey, durability);
        return access.RunAsync(AdminPermission.Operate, token => documents.BulkAsync(request, token), cancellationToken);
    }

    /// <summary>Deletes one document by its identifier.</summary>
    public ValueTask<ServiceResult<BulkDocumentsResponse>> DeleteAsync(string indexName, string documentId, bool refresh, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(documentId))
            return ValueTask.FromResult(AdminResults.Invalid<BulkDocumentsResponse>(ApiFailureCodes.InvalidRequest, "Enter a document identifier."));
        BulkDocumentsRequest request = new(indexName, [new BulkDocumentOperation(DocumentOperationKind.Delete, documentId)], refresh, idempotencyKey);
        return access.RunAsync(AdminPermission.Operate, token => documents.BulkAsync(request, token), cancellationToken);
    }

    /// <summary>Sends one batch of an import. The key makes a retried batch apply once.</summary>
    public ValueTask<ServiceResult<BulkDocumentsResponse>> ImportBatchAsync(
        string indexName,
        NdjsonBatch batch,
        string importKey,
        bool refresh,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        BulkDocumentsRequest request = new(indexName, batch.Operations, refresh, $"{importKey}-{batch.Number}");
        return access.RunAsync(AdminPermission.Operate, token => documents.BulkAsync(request, token), cancellationToken);
    }
}
