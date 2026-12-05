using System.Text.Json;
using Rowles.LeanCorpus.AdminUI.Models;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.AdminUI.Services;

/// <summary>
/// Reads and changes LeanCorpus indices through the <c>Server.Abstractions</c> service interfaces. The UI never
/// touches the engine, so every action is authorised by the services for the signed-in caller.
/// </summary>
public sealed class LeanCorpusAdminQueries(
    IIndexService indices,
    IInspectionService inspection,
    IHealthService health,
    IIndexMaintenanceService maintenance,
    ISearchService search,
    IDocumentService documents)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Default schema offered when creating an index.</summary>
    public const string SampleSchema = """
        {
          "fields": [
            { "name": "title", "type": 0, "indexed": true, "stored": true, "analyser": "standard" },
            { "name": "id", "type": 1, "indexed": true, "stored": true }
          ],
          "analysis": {}
        }
        """;

    /// <summary>Default query offered by the query console.</summary>
    public const string SampleQuery = """{ "kind": "queryString", "query": "*:*" }""";

    /// <summary>Lists indices with their statistics.</summary>
    public async Task<IndexListModel> ListAsync(Func<string, string> detailsUrl, CancellationToken cancellationToken = default)
    {
        ServiceResult<IReadOnlyList<IndexSummary>> list = await indices.ListAsync(cancellationToken).ConfigureAwait(false);
        if (!list.IsSuccess || list.Value is null)
            return new IndexListModel([], Describe(list.Failure), detailsUrl);

        List<IndexRow> rows = [];
        foreach (IndexSummary summary in list.Value.OrderBy(static s => s.IndexName, StringComparer.Ordinal))
        {
            ServiceResult<IndexStatisticsResponse> stats = await indices.GetStatisticsAsync(summary.IndexName, cancellationToken).ConfigureAwait(false);
            IndexStatisticsResponse? s = stats.Value;
            rows.Add(new IndexRow(summary.IndexName, s?.DocumentCount ?? summary.DocumentCount, s?.DeletedDocumentCount ?? 0,
                s?.SegmentCount ?? 0, s?.StorageBytes ?? 0, s?.CommitGeneration ?? 0, summary.CreatedUtc));
        }
        return new IndexListModel(rows, null, detailsUrl);
    }

    /// <summary>Creates an index from a JSON schema.</summary>
    public async Task<OperationOutcome> CreateAsync(string name, string schemaJson, CancellationToken cancellationToken = default)
    {
        IndexSchema? schema;
        try
        {
            schema = JsonSerializer.Deserialize(schemaJson, ServerJsonSerialiserContext.Default.IndexSchema);
        }
        catch (JsonException exception)
        {
            return new OperationOutcome(false, $"The schema is not valid JSON: {exception.Message}");
        }
        if (schema is null)
            return new OperationOutcome(false, "A schema is required.");

        CreateIndexRequest request = new(name, schema, new IndexTopologySettings(1, 0), new MutableIndexSettings(null, null, null, null));
        ServiceResult<IndexSummary> created = await indices.CreateAsync(request, cancellationToken).ConfigureAwait(false);
        return created.IsSuccess
            ? new OperationOutcome(true, $"Created index {name}.")
            : new OperationOutcome(false, Describe(created.Failure));
    }

    /// <summary>Deletes an index once the caller has typed its name to confirm.</summary>
    public async Task<OperationOutcome> DeleteAsync(string name, string? typedName, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(name, typedName, StringComparison.Ordinal))
            return new OperationOutcome(false, "Type the index name exactly to confirm deletion.");
        ServiceResult<bool> deleted = await indices.DeleteAsync(
            new DeleteIndexRequest(name, ConfirmationTokens.Create("delete-index", name)), cancellationToken).ConfigureAwait(false);
        return deleted.IsSuccess
            ? new OperationOutcome(true, $"Deleted index {name}.")
            : new OperationOutcome(false, Describe(deleted.Failure));
    }

    /// <summary>Loads the details page model.</summary>
    public async Task<IndexDetailsModel> DetailsAsync(string name, AdminCapabilities capabilities, Func<string, string> actionUrl, CancellationToken cancellationToken = default)
    {
        ServiceResult<IndexStatisticsResponse> stats = await indices.GetStatisticsAsync(name, cancellationToken).ConfigureAwait(false);
        if (!stats.IsSuccess)
            return new IndexDetailsModel(name, null, [], [], null, null, Describe(stats.Failure), capabilities, actionUrl);

        ServiceResult<IndexSchemaResponse> schema = await indices.GetSchemaAsync(name, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<IndexFieldDefinition> fields = schema.Value?.Schema.Fields ?? [];

        List<SegmentRow> segments = [];
        string? error = null;
        ServiceResult<InspectionResponse> segmentResult = await inspection.InspectAsync(name, new InspectionRequest(InspectionResource.Segments, 200), cancellationToken).ConfigureAwait(false);
        if (segmentResult.Value is { } segmentValue)
            segments.AddRange(segmentValue.Data.Deserialize<SegmentRow[]>(Json) ?? []);
        else
            error = Describe(segmentResult.Failure);
        ServiceResult<InspectionResponse> readerResult = await inspection.InspectAsync(name, new InspectionRequest(InspectionResource.ReaderState, 1), cancellationToken).ConfigureAwait(false);
        ReaderStateRow? reader = readerResult.Value?.Data.Deserialize<ReaderStateRow>(Json);

        ServiceResult<HealthResponse> healthResult = await health.GetHealthAsync(cancellationToken).ConfigureAwait(false);
        IndexHealthSummary? indexHealth = healthResult.Value?.Indices?.FirstOrDefault(i => string.Equals(i.IndexName, name, StringComparison.Ordinal));
        return new IndexDetailsModel(name, stats.Value, fields, segments, reader, indexHealth, error, capabilities, actionUrl);
    }

    /// <summary>Runs a maintenance operation: <c>refresh</c>, <c>commit</c> or <c>forcemerge</c>.</summary>
    public async Task<OperationOutcome> RunAsync(string name, string operation, int maxSegments = 1, CancellationToken cancellationToken = default)
    {
        switch (operation)
        {
            case "commit":
                return Outcome(await maintenance.CommitAsync(name, cancellationToken).ConfigureAwait(false));
            case "forcemerge":
                return Outcome(await maintenance.ForceMergeAsync(name, maxSegments, cancellationToken).ConfigureAwait(false));
            case "refresh":
                ServiceResult<RefreshIndexResponse> refreshed = await indices.RefreshAsync(new RefreshIndexRequest(name), cancellationToken).ConfigureAwait(false);
                return refreshed.IsSuccess
                    ? new OperationOutcome(true, $"Refreshed {name} at generation {refreshed.Value!.CommitGeneration}.")
                    : new OperationOutcome(false, Describe(refreshed.Failure));
            default:
                return new OperationOutcome(false, $"Unknown operation '{operation}'.");
        }

        static OperationOutcome Outcome(ServiceResult<IndexMaintenanceResponse> result) => result.Value is { } value
            ? new OperationOutcome(true, $"{value.Operation} on {value.IndexName}: segments {value.SegmentsBefore} to {value.SegmentsAfter}, generation {value.CommitGeneration}, {value.ElapsedMilliseconds:0} ms.")
            : new OperationOutcome(false, Describe(result.Failure));
    }

    /// <summary>Runs a query console search, and optionally explains one document.</summary>
    public async Task<QueryRunModel> QueryAsync(string name, string queryJson, int size, string? explainDocumentId, CancellationToken cancellationToken = default)
    {
        QueryDefinition? query;
        try
        {
            query = JsonSerializer.Deserialize(queryJson, ServerJsonSerialiserContext.Default.QueryDefinition);
        }
        catch (JsonException exception)
        {
            return new QueryRunModel(null, null, $"The query is not valid: {exception.Message}");
        }
        if (query is null)
            return new QueryRunModel(null, null, "A query is required.");

        ServiceResult<SearchResponse> searched = await search.SearchAsync(name, new SearchRequest(query, Math.Clamp(size, 1, 100)), cancellationToken).ConfigureAwait(false);
        if (!searched.IsSuccess)
            return new QueryRunModel(null, null, Describe(searched.Failure));
        ExplainResponse? explanation = null;
        string? error = null;
        if (!string.IsNullOrWhiteSpace(explainDocumentId))
        {
            ServiceResult<ExplainResponse> explained = await search.ExplainAsync(name, new ExplainRequest(explainDocumentId, query), cancellationToken).ConfigureAwait(false);
            explanation = explained.Value;
            error = explained.IsSuccess ? null : Describe(explained.Failure);
        }
        return new QueryRunModel(searched.Value, explanation, error);
    }

    /// <summary>Indexes or replaces one JSON document and refreshes so it is visible.</summary>
    public async Task<OperationOutcome> IndexDocumentAsync(string name, string documentId, string documentJson, CancellationToken cancellationToken = default)
    {
        JsonElement document;
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(documentJson);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                return new OperationOutcome(false, "The document must be a JSON object.");
            document = parsed.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            return new OperationOutcome(false, $"The document is not valid JSON: {exception.Message}");
        }

        BulkDocumentsRequest request = new(name, [new BulkDocumentOperation(DocumentOperationKind.Index, documentId, document)], Refresh: true);
        ServiceResult<BulkDocumentsResponse> written = await documents.BulkAsync(request, cancellationToken).ConfigureAwait(false);
        if (!written.IsSuccess)
            return new OperationOutcome(false, Describe(written.Failure));
        BulkDocumentResult? failed = written.Value!.Items.FirstOrDefault(static item => !item.Accepted);
        return failed is null
            ? new OperationOutcome(true, $"Indexed document {documentId}.")
            : new OperationOutcome(false, Describe(failed.Failure));
    }

    internal static string Describe(ApiFailure? failure) => failure is null ? "Unknown failure." : $"{failure.Code}: {failure.Message}";
}
