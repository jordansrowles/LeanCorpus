using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;

namespace Rowles.LeanCorpus.Server.Abstractions.Services;

/// <summary>Applies document write batches.</summary>
public interface IDocumentService
{
    /// <summary>Applies a batch of document operations.</summary>
    ValueTask<ServiceResult<BulkDocumentsResponse>> BulkAsync(BulkDocumentsRequest request, CancellationToken cancellationToken = default);

    /// <summary>Reads one document by identifier from the latest visible snapshot.</summary>
    ValueTask<ServiceResult<DocumentResponse>> GetAsync(string indexName, string documentId, CancellationToken cancellationToken = default);

    /// <summary>Reads several documents by identifier from one snapshot.</summary>
    ValueTask<ServiceResult<MultiGetResponse>> MultiGetAsync(string indexName, MultiGetRequest request, CancellationToken cancellationToken = default);

    /// <summary>Deletes every document that matches a query, up to the configured limit.</summary>
    ValueTask<ServiceResult<DeleteByQueryResponse>> DeleteByQueryAsync(string indexName, DeleteByQueryRequest request, CancellationToken cancellationToken = default);
}
