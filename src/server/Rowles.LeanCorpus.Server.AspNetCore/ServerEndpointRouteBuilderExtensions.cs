using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.AspNetCore;

/// <summary>Maps the Community REST endpoints implemented by the local server.</summary>
public static class ServerEndpointRouteBuilderExtensions
{
    /// <summary>Maps the available version-one Community endpoints.</summary>
    public static IEndpointRouteBuilder MapLeanCorpusServerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/health", async ([FromServices] IHealthService service, CancellationToken cancellationToken) =>
            (await service.GetHealthAsync(cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/ready", async ([FromServices] IHealthService service, CancellationToken cancellationToken) =>
            (await service.GetReadinessAsync(cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/indices", async ([FromServices] IIndexService service, CancellationToken cancellationToken) =>
            (await service.ListAsync(cancellationToken)).ToHttpResult());
        endpoints.MapPut("/v1/indices/{name}", async (string name, [FromBody] CreateIndexRequest request, [FromServices] IIndexService service, CancellationToken cancellationToken) =>
            (await service.CreateAsync(request with { IndexName = name }, cancellationToken)).ToHttpResult());
        endpoints.MapDelete("/v1/indices/{name}", async (HttpContext httpContext, string name, [FromBody] DeleteIndexRequest? request, [FromServices] IIndexService service, CancellationToken cancellationToken) =>
        {
            string token = request?.ConfirmationToken
                ?? httpContext.Request.Headers["X-LeanCorpus-Confirm"].FirstOrDefault()
                ?? string.Empty;
            return (await service.DeleteAsync(new DeleteIndexRequest(name, token), cancellationToken)).ToHttpResult();
        });
        endpoints.MapGet("/v1/indices/{name}/documents/{documentId}", async (string name, string documentId, [FromServices] IDocumentService service, CancellationToken cancellationToken) =>
            (await service.GetAsync(name, documentId, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/documents:mget", async (string name, [FromBody] MultiGetRequest request, [FromServices] IDocumentService service, CancellationToken cancellationToken) =>
            (await service.MultiGetAsync(name, request, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/documents:delete-by-query", async (string name, [FromBody] DeleteByQueryRequest request, [FromServices] IDocumentService service, CancellationToken cancellationToken) =>
            (await service.DeleteByQueryAsync(name, request, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/documents:bulk", async (string name, [FromBody] BulkDocumentsRequest request, [FromServices] IDocumentService service, CancellationToken cancellationToken) =>
            (await service.BulkAsync(request with { IndexName = name }, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/refresh", async (string name, [FromServices] IIndexService service, CancellationToken cancellationToken) =>
            (await service.RefreshAsync(new RefreshIndexRequest(name), cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/commit", async (string name, [FromServices] IIndexMaintenanceService service, CancellationToken cancellationToken) =>
            (await service.CommitAsync(name, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/forcemerge", async (string name, int? maxSegments, [FromServices] IIndexMaintenanceService service, CancellationToken cancellationToken) =>
            (await service.ForceMergeAsync(name, maxSegments ?? 1, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/search", async (string name, [FromBody] SearchRequest request, [FromServices] ISearchService service, CancellationToken cancellationToken) =>
            (await service.SearchAsync(name, request, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/explain", async (string name, [FromBody] ExplainRequest request, [FromServices] ISearchService service, CancellationToken cancellationToken) =>
            (await service.ExplainAsync(name, request, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/suggest", async (string name, [FromBody] SuggestRequest request, [FromServices] ISearchService service, CancellationToken cancellationToken) =>
            (await service.SuggestAsync(name, request, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/rank-eval", async (string name, [FromBody] RankEvaluationRequest request, [FromServices] ISearchService service, CancellationToken cancellationToken) =>
            (await service.EvaluateRankingAsync(name, request, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/count", async (string name, [FromBody] CountRequest request, [FromServices] ISearchService service, CancellationToken cancellationToken) =>
            (await service.CountAsync(name, request, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/query:validate", async (string name, [FromBody] ValidateQueryRequest request, [FromServices] ISearchService service, CancellationToken cancellationToken) =>
            (await service.ValidateQueryAsync(name, request, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/sessions", async (string name, [FromBody] OpenSearchSessionRequest? request, [FromServices] ISearchService service, CancellationToken cancellationToken) =>
            (await service.OpenSearchSessionAsync(name, request ?? new OpenSearchSessionRequest(), cancellationToken)).ToHttpResult());
        endpoints.MapDelete("/v1/indices/{name}/sessions/{sessionId}", async (string name, string sessionId, [FromServices] ISearchService service, CancellationToken cancellationToken) =>
            (await service.CloseSearchSessionAsync(name, sessionId, cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/indices/{name}/schema", async (string name, [FromServices] IIndexService service, CancellationToken cancellationToken) =>
            (await service.GetSchemaAsync(name, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/schema:check", async (string name, [FromBody] UpdateIndexSchemaRequest request, [FromServices] IIndexService service, CancellationToken cancellationToken) =>
            (await service.CheckSchemaAsync(request with { IndexName = name }, cancellationToken)).ToHttpResult());
        endpoints.MapPut("/v1/indices/{name}/schema", async (HttpContext httpContext, string name, [FromBody] UpdateIndexSchemaRequest request, [FromServices] IIndexService service, CancellationToken cancellationToken) =>
        {
            string? confirmation = request.ConfirmationToken
                ?? httpContext.Request.Headers["X-LeanCorpus-Confirm"].FirstOrDefault();
            return (await service.UpdateSchemaAsync(request with { IndexName = name, ConfirmationToken = confirmation }, cancellationToken)).ToHttpResult();
        });
        endpoints.MapGet("/v1/aliases", async ([FromServices] IIndexService service, CancellationToken cancellationToken) =>
            (await service.ListAliasesAsync(cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/aliases", async ([FromBody] UpdateAliasesRequest request, [FromServices] IIndexService service, CancellationToken cancellationToken) =>
            (await service.UpdateAliasesAsync(request, cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/capabilities", async ([FromServices] IIndexService service, CancellationToken cancellationToken) =>
            (await service.GetCapabilitiesAsync(cancellationToken)).ToHttpResult());
        endpoints.MapPatch("/v1/indices/{name}/settings", async (HttpContext httpContext, string name, [FromBody] UpdateIndexSettingsRequest request, [FromServices] IIndexService service, CancellationToken cancellationToken) =>
        {
            string? confirmation = request.ConfirmationToken
                ?? httpContext.Request.Headers["X-LeanCorpus-Confirm"].FirstOrDefault();
            return (await service.UpdateSettingsAsync(request with { IndexName = name, ConfirmationToken = confirmation }, cancellationToken)).ToHttpResult();
        });
        endpoints.MapGet("/v1/indices/{name}/stats", async (string name, [FromServices] IIndexService service, CancellationToken cancellationToken) =>
            (await service.GetStatisticsAsync(name, cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/indices/{name}/inspection/{resource}", async (HttpContext httpContext, string name, string resource, [FromServices] IInspectionService service, CancellationToken cancellationToken) =>
        {
            if (!Enum.TryParse(resource, ignoreCase: true, out InspectionResource parsed))
                return ServiceResultHttpExtensions.ToHttpFailure("invalid_inspection_resource", "The inspection resource is not recognised.");
            int limit = 100;
            if (httpContext.Request.Query.TryGetValue("limit", out var values) && (!int.TryParse(values.FirstOrDefault(), out limit) || limit < 1))
                return ServiceResultHttpExtensions.ToHttpFailure("invalid_inspection_limit", "The inspection limit must be a positive integer.");
            return (await service.InspectAsync(name, new InspectionRequest(parsed, limit), cancellationToken)).ToHttpResult();
        });
        endpoints.MapPost("/v1/indices/{name}/operations:force-merge", async (string name, [FromBody] StartForceMergeRequest request, [FromServices] IOperationService service, CancellationToken cancellationToken) =>
            (await service.StartForceMergeAsync(request with { IndexName = name }, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/operations:backup", async (string name, [FromBody] StartBackupRequest request, [FromServices] IOperationService service, CancellationToken cancellationToken) =>
            (await service.StartBackupAsync(request with { IndexName = name }, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/operations:codec-migration", async (string name, [FromBody] StartCodecMigrationRequest request, [FromServices] IOperationService service, CancellationToken cancellationToken) =>
            (await service.StartCodecMigrationAsync(request with { IndexName = name }, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/backups/{backupName}:restore", async (string backupName, [FromBody] StartRestoreRequest request, [FromServices] IOperationService service, CancellationToken cancellationToken) =>
            (await service.StartRestoreAsync(request with { BackupName = backupName }, cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/diagnostics/slow-queries", async ([FromServices] IDiagnosticsService service, CancellationToken cancellationToken) =>
            (await service.GetSlowQueriesAsync(cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/indices/{name}/analytics", async (string name, [FromServices] IDiagnosticsService service, CancellationToken cancellationToken) =>
            (await service.GetSearchAnalyticsAsync(name, cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/diagnostics/telemetry", async ([FromServices] IDiagnosticsService service, CancellationToken cancellationToken) =>
            (await service.GetTelemetryStatusAsync(cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/diagnostics/telemetry:enable", async ([FromServices] IDiagnosticsService service, CancellationToken cancellationToken) =>
            (await service.SetTelemetryAsync(new SetTelemetryRequest(true), cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/diagnostics/telemetry:disable", async ([FromServices] IDiagnosticsService service, CancellationToken cancellationToken) =>
            (await service.SetTelemetryAsync(new SetTelemetryRequest(false), cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/diagnostics/telemetry/series", async ([FromQuery] string? instrument, [FromQuery] DateTimeOffset? since, [FromServices] IDiagnosticsService service, CancellationToken cancellationToken) =>
            (await service.GetTelemetrySeriesAsync(new TelemetrySeriesRequest(instrument, since), cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/diagnostics/telemetry/traces", async ([FromServices] IDiagnosticsService service, CancellationToken cancellationToken) =>
            (await service.GetTelemetryTracesAsync(cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/backups", async ([FromServices] IOperationService service, CancellationToken cancellationToken) =>
            (await service.ListBackupsAsync(cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/operations:reindex", async ([FromBody] StartReindexRequest request, [FromServices] IOperationService service, CancellationToken cancellationToken) =>
            (await service.StartReindexAsync(request, cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/operations", async ([FromServices] IOperationService service, CancellationToken cancellationToken) =>
            (await service.ListOperationsAsync(cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/operations/{operationId}", async (string operationId, [FromServices] IOperationService service, CancellationToken cancellationToken) =>
            (await service.GetOperationAsync(operationId, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/operations/{operationId}:cancel", async (string operationId, [FromServices] IOperationService service, CancellationToken cancellationToken) =>
            (await service.CancelOperationAsync(operationId, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/analyse", async ([FromBody] AnalyseRequest request, [FromServices] IIndexService service, CancellationToken cancellationToken) =>
            (await service.AnalyseAsync(null, request, cancellationToken)).ToHttpResult());
        endpoints.MapPost("/v1/indices/{name}/analyse", async (string name, [FromBody] AnalyseRequest request, [FromServices] IIndexService service, CancellationToken cancellationToken) =>
            (await service.AnalyseAsync(name, request, cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/indices/{name}/inspection/terms", async (HttpContext httpContext, string name, [FromServices] IInspectionService service, CancellationToken cancellationToken) =>
        {
            IQueryCollection query = httpContext.Request.Query;
            if (!TryReadLimit(query, out int limit))
                return ServiceResultHttpExtensions.ToHttpFailure("invalid_inspection_limit", "The inspection limit must be a positive integer.");
            TermsInspectionRequest request = new(query["field"].FirstOrDefault() ?? string.Empty, query["prefix"].FirstOrDefault(), query["after"].FirstOrDefault(), limit);
            return (await service.InspectTermsAsync(name, request, cancellationToken)).ToHttpResult();
        });
        endpoints.MapGet("/v1/indices/{name}/inspection/postings", async (HttpContext httpContext, string name, [FromServices] IInspectionService service, CancellationToken cancellationToken) =>
        {
            IQueryCollection query = httpContext.Request.Query;
            if (!TryReadLimit(query, out int limit))
                return ServiceResultHttpExtensions.ToHttpFailure("invalid_inspection_limit", "The inspection limit must be a positive integer.");
            int? after = null;
            if (query.TryGetValue("afterDocument", out var afterValues))
            {
                if (!int.TryParse(afterValues.FirstOrDefault(), out int parsedAfter))
                    return ServiceResultHttpExtensions.ToHttpFailure("invalid_inspection_request", "afterDocument must be an integer.");
                after = parsedAfter;
            }
            bool positions = !query.TryGetValue("positions", out var positionValues) || !string.Equals(positionValues.FirstOrDefault(), "false", StringComparison.OrdinalIgnoreCase);
            PostingsInspectionRequest request = new(query["field"].FirstOrDefault() ?? string.Empty, query["term"].FirstOrDefault() ?? string.Empty, after, limit, positions);
            return (await service.InspectPostingsAsync(name, request, cancellationToken)).ToHttpResult();
        });
        endpoints.MapGet("/v1/indices/{name}/inspection/documents/{documentId}", async (string name, string documentId, [FromServices] IInspectionService service, CancellationToken cancellationToken) =>
            (await service.InspectDocumentAsync(name, documentId, cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/indices/{name}/inspection/commit", async (string name, [FromServices] IInspectionService service, CancellationToken cancellationToken) =>
            (await service.InspectCommitAsync(name, cancellationToken)).ToHttpResult());
        endpoints.MapGet("/v1/indices/{name}/inspection/field-statistics", async (string name, [FromServices] IInspectionService service, CancellationToken cancellationToken) =>
            (await service.InspectFieldStatisticsAsync(name, cancellationToken)).ToHttpResult());
        return endpoints;
    }

    private static bool TryReadLimit(IQueryCollection query, out int limit)
    {
        limit = 100;
        return !query.TryGetValue("limit", out var values) || (int.TryParse(values.FirstOrDefault(), out limit) && limit >= 1);
    }
}
