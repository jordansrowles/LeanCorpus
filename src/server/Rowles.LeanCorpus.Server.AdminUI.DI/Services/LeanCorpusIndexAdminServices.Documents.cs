using System.Globalization;
using System.Text.Json;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;

namespace Rowles.LeanCorpus.Server.AdminUI.DependencyInjection;

public sealed partial class LeanCorpusIndexAdminServices
{
    #region Documents

    /// <inheritdoc />
    public async ValueTask<ServiceResult<DocumentResponse>> GetAsync(string indexName, string documentId, CancellationToken cancellationToken = default)
    {
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<DocumentResponse>(failure);
        using SearcherLease lease = index!.AcquireSearcher();
        DocumentResponse document = ReadDocument(lease, documentId);
        return document.Found ? Success(document) : Failed<DocumentResponse>(new ApiFailure(ApiFailureCodes.DocumentNotFound, "No document has that identifier."));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<MultiGetResponse>> MultiGetAsync(string indexName, MultiGetRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.DocumentIds is null || request.DocumentIds.Count < 1 || request.DocumentIds.Count > _options.MaximumResults)
            return Failed<MultiGetResponse>(new ApiFailure(ApiFailureCodes.InvalidMultiGetRequest, $"Request between 1 and {_options.MaximumResults} document IDs."));
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<MultiGetResponse>(failure);
        using SearcherLease lease = index!.AcquireSearcher();
        return Success(new MultiGetResponse(request.DocumentIds.Select(id => ReadDocument(lease, id)).ToArray(), lease.CommitGeneration));
    }

    /// <inheritdoc />
    public ValueTask<ServiceResult<BulkDocumentsResponse>> BulkAsync(BulkDocumentsRequest request, CancellationToken cancellationToken = default) =>
        Refused<BulkDocumentsResponse>("The application writes documents to code-registered indexes; the Admin UI is read-only for them.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<DeleteByQueryResponse>> DeleteByQueryAsync(string indexName, DeleteByQueryRequest request, CancellationToken cancellationToken = default) =>
        Refused<DeleteByQueryResponse>("The application writes documents to code-registered indexes; the Admin UI is read-only for them.");

    private DocumentResponse ReadDocument(SearcherLease lease, string documentId) =>
        FindDocument(lease, documentId) is int document
            ? new DocumentResponse(documentId, true, WriteJson(writer => WriteStoredFields(writer, lease.Searcher.GetStoredFields(document))))
            : new DocumentResponse(documentId, false, null);

    private int? FindDocument(SearcherLease lease, string documentId)
    {
        if (string.IsNullOrEmpty(documentId))
            return null;
        TopDocs match = lease.Searcher.Search(new TermQuery(_options.DocumentIdField, documentId), 1);
        return match.ScoreDocs.Length == 0 ? null : match.ScoreDocs[0].DocId;
    }

    private string DocumentId(IReadOnlyDictionary<string, IReadOnlyList<string>> stored, int documentNumber) =>
        stored.TryGetValue(_options.DocumentIdField, out IReadOnlyList<string>? values) && values.Count > 0
            ? values[0]
            : "#" + documentNumber.ToString(CultureInfo.InvariantCulture);

    /// <summary>Writes stored fields as a JSON object: one value as a string, several as an array.</summary>
    private static void WriteStoredFields(Utf8JsonWriter writer, IReadOnlyDictionary<string, IReadOnlyList<string>> stored)
    {
        writer.WriteStartObject();
        foreach ((string name, IReadOnlyList<string> values) in stored.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (values.Count == 1)
            {
                writer.WriteString(name, values[0]);
                continue;
            }
            writer.WriteStartArray(name);
            foreach (string value in values)
                writer.WriteStringValue(value);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    #endregion
}
