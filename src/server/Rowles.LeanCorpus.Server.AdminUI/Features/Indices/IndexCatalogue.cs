using System.Text.Json;
using Rowles.LeanCorpus.Server.AdminUI.Hosting;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.AdminUI.Features.Indices;

/// <summary>Lists, creates, describes and deletes indices for the signed-in user.</summary>
public sealed class IndexCatalogue(
    LeanCorpusAdminAccess access,
    IIndexService indices,
    IInspectionService inspection,
    IHealthService health)
{
    /// <summary>Most segments the overview reads.</summary>
    internal const int MaximumSegments = 200;

    /// <summary>Schema offered when creating an index.</summary>
    public const string SampleSchema = """
        {
          "fields": [
            { "name": "title", "type": 0, "indexed": true, "stored": true, "analyser": "standard" },
            { "name": "id", "type": 1, "indexed": true, "stored": true }
          ],
          "analysis": {}
        }
        """;

    /// <summary>Lists indices with their statistics, by name.</summary>
    public ValueTask<ServiceResult<IReadOnlyList<IndexRow>>> ListAsync(CancellationToken cancellationToken = default) =>
        access.RunAsync(AdminPermission.View, async token =>
        {
            ServiceResult<IReadOnlyList<IndexSummary>> list = await indices.ListAsync(token).ConfigureAwait(false);
            if (list.Value is not { } summaries)
                return ServiceResult<IReadOnlyList<IndexRow>>.Failed(list.Metadata, list.Failure ?? new ApiFailure(ApiFailureCodes.IndexListUnavailable, "The index list is unavailable."));

            List<IndexRow> rows = new(summaries.Count);
            foreach (IndexSummary summary in summaries.OrderBy(static summary => summary.IndexName, StringComparer.Ordinal))
            {
                IndexStatisticsResponse? statistics = (await indices.GetStatisticsAsync(summary.IndexName, token).ConfigureAwait(false)).Value;
                rows.Add(new IndexRow(
                    summary.IndexName,
                    statistics?.DocumentCount ?? summary.DocumentCount,
                    statistics?.DeletedDocumentCount ?? 0,
                    statistics?.SegmentCount ?? 0,
                    statistics?.StorageBytes ?? 0,
                    statistics?.CommitGeneration ?? 0,
                    summary.CreatedUtc,
                    statistics is not null));
            }
            return ServiceResult<IReadOnlyList<IndexRow>>.Success(list.Metadata, rows);
        }, cancellationToken);

    /// <summary>Creates a single-shard index from a JSON schema.</summary>
    public async ValueTask<ServiceResult<IndexSummary>> CreateAsync(string name, string schemaJson, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            return AdminResults.Invalid<IndexSummary>(ApiFailureCodes.InvalidIndexName, "Enter a name for the index.");
        if (!AdminResults.TryParse(schemaJson, ServerJsonSerialiserContext.Default.IndexSchema, "schema", out IndexSchema? schema, out ApiFailure? invalid))
            return AdminResults.Invalid<IndexSummary>(invalid!);
        CreateIndexRequest request = new(name.Trim(), schema!, new IndexTopologySettings(1, 0), new MutableIndexSettings(null, null, null, null));
        return await access.RunAsync(AdminPermission.Administer, token => indices.CreateAsync(request, token), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes an index once the user has typed its name exactly.</summary>
    public async ValueTask<ServiceResult<bool>> DeleteAsync(string name, string? typedName, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(name, typedName, StringComparison.Ordinal))
            return AdminResults.Invalid<bool>(ApiFailureCodes.ConfirmationMismatch, "Type the index name exactly to confirm deletion.");
        DeleteIndexRequest request = new(name, ConfirmationTokens.Create("delete-index", name));
        return await access.RunAsync(AdminPermission.Administer, token => indices.DeleteAsync(request, token), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the statistics, schema, segments, reader state and health of one index.</summary>
    /// <remarks>Only the statistics are required; any other part the host cannot supply is reported on its own.</remarks>
    public ValueTask<ServiceResult<IndexOverview>> OverviewAsync(string name, CancellationToken cancellationToken = default) =>
        access.RunAsync(AdminPermission.View, async token =>
        {
            ServiceResult<IndexStatisticsResponse> statistics = await indices.GetStatisticsAsync(name, token).ConfigureAwait(false);
            if (statistics.Value is not { } stats)
                return ServiceResult<IndexOverview>.Failed(statistics.Metadata, statistics.Failure ?? new ApiFailure(ApiFailureCodes.IndexNotFound, "The index was not found."));

            ServiceResult<IndexSchemaResponse> schema = await indices.GetSchemaAsync(name, token).ConfigureAwait(false);
            (IReadOnlyList<SegmentSummary> segments, bool truncated, ApiFailure? segmentFailure) = await ReadSegmentsAsync(name, token).ConfigureAwait(false);
            ServiceResult<InspectionResponse> reader = await inspection.InspectAsync(name, new InspectionRequest(InspectionResource.ReaderState, 1), token).ConfigureAwait(false);
            ServiceResult<HealthResponse> serverHealth = await health.GetHealthAsync(token).ConfigureAwait(false);
            IndexHealthSummary? indexHealth = serverHealth.Value?.Indices?.FirstOrDefault(index => string.Equals(index.IndexName, name, StringComparison.Ordinal));

            return ServiceResult<IndexOverview>.Success(statistics.Metadata, new IndexOverview(
                stats, schema.Value, schema.Failure, segments, truncated, segmentFailure, reader.Value?.Data, indexHealth));
        }, cancellationToken);

    // Typed commit inspection gives segment identity, document counts and file formats. Hosts without it, such as the
    // DI adapter, report segment sizes through the generic inspection resource instead.
    private async Task<(IReadOnlyList<SegmentSummary> Segments, bool Truncated, ApiFailure? Failure)> ReadSegmentsAsync(string name, CancellationToken cancellationToken)
    {
        ServiceResult<CommitInspectionResponse> commit = await inspection.InspectCommitAsync(name, cancellationToken).ConfigureAwait(false);
        if (commit.Value is { } inspected)
        {
            SegmentSummary[] typed = inspected.Segments.Take(MaximumSegments)
                .Select(static segment => new SegmentSummary(segment.SegmentId, segment.SizeBytes, segment.DocumentCount, segment.LiveDocumentCount, segment.Files.Count, segment.Warnings))
                .ToArray();
            return (typed, inspected.Segments.Count > MaximumSegments, null);
        }

        ServiceResult<InspectionResponse> generic = await inspection.InspectAsync(name, new InspectionRequest(InspectionResource.Segments, MaximumSegments), cancellationToken).ConfigureAwait(false);
        if (generic.Value is not { } response)
            return ([], false, generic.Failure ?? commit.Failure);
        List<SegmentSummary> segments = [];
        if (response.Data.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement segment in response.Data.EnumerateArray())
            {
                string segmentName = ReadString(segment, "segmentName") ?? ReadString(segment, "name") ?? "(unnamed)";
                long size = segment.TryGetProperty("totalSizeBytes", out JsonElement bytes) && bytes.TryGetInt64(out long value) ? value : 0;
                int files = segment.TryGetProperty("fileSizes", out JsonElement fileSizes) && fileSizes.ValueKind == JsonValueKind.Object ? fileSizes.EnumerateObject().Count() : 0;
                segments.Add(new SegmentSummary(segmentName, size, null, null, files, []));
            }
        }
        return (segments, response.IsTruncated, null);
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
