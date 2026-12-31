using System.Text.Json;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

namespace Rowles.LeanCorpus.Server.AdminUI.DependencyInjection;

public sealed partial class LeanCorpusIndexAdminServices
{
    #region Inspection and health

    /// <inheritdoc />
    public async ValueTask<ServiceResult<InspectionResponse>> InspectAsync(string indexName, InspectionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Limit is < 1 or > 1_000)
            return Failed<InspectionResponse>(new ApiFailure(ApiFailureCodes.InspectionWindowExceeded, "The inspection limit must be between 1 and 1000."));
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<InspectionResponse>(failure);

        bool truncated = false;
        JsonElement data;
        switch (request.Resource)
        {
            case InspectionResource.Segments:
            {
                using SearcherLease lease = index!.AcquireSearcher();
                var segments = lease.Searcher.GetIndexSize().Segments;
                truncated = segments.Count > request.Limit;
                data = WriteJson(writer =>
                {
                    writer.WriteStartArray();
                    foreach (var segment in segments.Take(request.Limit))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("name", segment.SegmentName);
                        writer.WriteNumber("totalSizeBytes", segment.TotalSizeBytes);
                        writer.WriteStartObject("fileSizes");
                        foreach ((string file, long size) in segment.FileSizes)
                            writer.WriteNumber(file, size);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                });
                break;
            }
            case InspectionResource.Storage:
            {
                using SearcherLease lease = index!.AcquireSearcher();
                var size = lease.Searcher.GetIndexSize();
                data = WriteJson(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("indexName", indexName);
                    writer.WriteNumber("totalSizeBytes", size.TotalSizeBytes);
                    writer.WriteNumber("segmentCount", size.SegmentCount);
                    writer.WriteEndObject();
                });
                break;
            }
            case InspectionResource.ReaderState:
            {
                LeanCorpusIndexDiagnostics diagnostics = index!.GetDiagnostics();
                data = WriteJson(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("indexName", indexName);
                    writer.WriteString("state", diagnostics.State.ToString());
                    writer.WriteString("health", diagnostics.Health.ToString());
                    writer.WriteNumber("activeLeases", diagnostics.ActiveSearcherLeases);
                    writer.WriteNumber("activeOperations", diagnostics.ActiveOperations);
                    writer.WriteNumber("refreshFailures", diagnostics.ConsecutiveRefreshFailures);
                    if (diagnostics.LastRefreshFailure is { } refreshFailure)
                        writer.WriteString("lastRefreshError", refreshFailure.Message);
                    writer.WriteEndObject();
                });
                break;
            }
            case InspectionResource.Documents:
            {
                using SearcherLease lease = index!.AcquireSearcher();
                TopDocs top = lease.Searcher.Search(new MatchAllDocsQuery(), request.Limit, cancellationToken);
                truncated = top.TotalHits > request.Limit;
                data = WriteJson(writer =>
                {
                    writer.WriteStartArray();
                    foreach (ScoreDoc hit in top.ScoreDocs)
                    {
                        IReadOnlyDictionary<string, IReadOnlyList<string>> stored = lease.Searcher.GetStoredFields(hit.DocId);
                        writer.WriteStartObject();
                        writer.WriteString("documentId", DocumentId(stored, hit.DocId));
                        writer.WritePropertyName("fields");
                        WriteStoredFields(writer, stored);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                });
                break;
            }
            default:
                return Failed<InspectionResponse>(new ApiFailure(ApiFailureCodes.InspectionNotSupported, $"Inspection resource '{request.Resource}' is not available for code-registered indexes."));
        }
        return Success(new InspectionResponse(request.Resource, data, truncated));
    }

    /// <inheritdoc />
    public ValueTask<ServiceResult<TermsInspectionResponse>> InspectTermsAsync(string indexName, TermsInspectionRequest request, CancellationToken cancellationToken = default) =>
        Refused<TermsInspectionResponse>("Typed inspection is a server feature.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<PostingsInspectionResponse>> InspectPostingsAsync(string indexName, PostingsInspectionRequest request, CancellationToken cancellationToken = default) =>
        Refused<PostingsInspectionResponse>("Typed inspection is a server feature.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<DocumentInspectionResponse>> InspectDocumentAsync(string indexName, string documentId, CancellationToken cancellationToken = default) =>
        Refused<DocumentInspectionResponse>("Typed inspection is a server feature.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<CommitInspectionResponse>> InspectCommitAsync(string indexName, CancellationToken cancellationToken = default) =>
        Refused<CommitInspectionResponse>("Typed inspection is a server feature.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<FieldStatisticsResponse>> InspectFieldStatisticsAsync(string indexName, CancellationToken cancellationToken = default) =>
        Refused<FieldStatisticsResponse>("Typed inspection is a server feature.");

    /// <inheritdoc />
    /// <remarks>Opens every registered index that is not open yet, so that its state can be reported.</remarks>
    public async ValueTask<ServiceResult<HealthResponse>> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        List<IndexHealthSummary> summaries = [];
        foreach (string name in _indexes.Names.Order(StringComparer.Ordinal))
        {
            (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(name, cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                summaries.Add(new IndexHealthSummary(name, name, "Unavailable", 0, 0, 0, null, failure.Message, 0, 0, false, false, true, null));
                continue;
            }
            LeanCorpusIndexDiagnostics diagnostics = index!.GetDiagnostics();
            summaries.Add(new IndexHealthSummary(
                name,
                name,
                index.Mode.ToString(),
                diagnostics.CurrentGeneration,
                diagnostics.CurrentGeneration,
                0,
                null,
                diagnostics.LastFailure?.Exception.Message,
                0,
                diagnostics.ActiveSearcherLeases,
                false,
                diagnostics.SearchesAllowed,
                diagnostics.Health != LeanCorpusIndexHealth.Healthy,
                null));
        }
        bool healthy = summaries.All(summary => summary.IsUsable && !summary.IsDegraded);
        return Success(new HealthResponse(healthy, healthy ? "Healthy" : "Degraded", _time.GetUtcNow(), summaries));
    }

    /// <inheritdoc />
    public ValueTask<ServiceResult<ReadinessResponse>> GetReadinessAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Success(new ReadinessResponse(true, "Ready", _time.GetUtcNow())));

    #endregion
}
