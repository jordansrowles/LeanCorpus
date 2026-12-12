using Microsoft.Extensions.DependencyInjection;
using Rowles.LeanCorpus.Server.AdminUI.Components.Workbench;
using Rowles.LeanCorpus.Server.AdminUI.Hosting;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Administration;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.AdminUI.Features.Tools;

/// <summary>
/// Server-wide service calls: aliases, long-running operations and diagnostics. A host that does not provide a
/// service, such as an application hosting only the dependency-injection adapter, simply offers none of its actions.
/// </summary>
public sealed class ServerTools(WorkbenchActions actions, LeanCorpusAdminAccess access, IServiceProvider services)
{
    private readonly IIndexService? _indices = services.GetService<IIndexService>();
    private readonly IDiagnosticsService? _diagnostics = services.GetService<IDiagnosticsService>();
    private readonly IAdministrationService? _administration = services.GetService<IAdministrationService>();

    private static ServerJsonSerialiserContext Contracts => ServerJsonSerialiserContext.Default;

    /// <summary>The operation service, or <see langword="null"/> when the host has none.</summary>
    public IOperationService? Operations { get; } = services.GetService<IOperationService>();

    /// <summary>Whether the host provides diagnostics or administration calls.</summary>
    public bool HasDiagnostics => _diagnostics is not null || _administration is not null;

    /// <summary>
    /// Reads the server's capabilities, with its effective limits, as an administrator; <see langword="null"/> when
    /// the host has no index service.
    /// </summary>
    public async ValueTask<ServiceResult<ServerCapabilities>?> ReadCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        _indices is { } indices
            ? await access.RunAsync(AdminPermission.Administer, token => indices.GetCapabilitiesAsync(token), cancellationToken).ConfigureAwait(false)
            : null;

    #region Telemetry

    /// <summary>Whether the host provides the telemetry switch and readings.</summary>
    public bool HasTelemetry => _diagnostics is not null;

    /// <summary>Reads the telemetry switch as an operator; <see langword="null"/> when the host has no diagnostics service.</summary>
    public async ValueTask<ServiceResult<TelemetryStatusResponse>?> ReadTelemetryStatusAsync(CancellationToken cancellationToken = default) =>
        _diagnostics is { } diagnostics
            ? await access.RunAsync(AdminPermission.Operate, token => diagnostics.GetTelemetryStatusAsync(token), cancellationToken).ConfigureAwait(false)
            : null;

    /// <summary>Switches telemetry collection on or off as an administrator.</summary>
    public async ValueTask<ServiceResult<TelemetryStatusResponse>?> SetTelemetryAsync(bool enabled, CancellationToken cancellationToken = default) =>
        _diagnostics is { } diagnostics
            ? await access.RunAsync(AdminPermission.Administer, token => diagnostics.SetTelemetryAsync(new SetTelemetryRequest(enabled), token), cancellationToken).ConfigureAwait(false)
            : null;

    /// <summary>Reads the collected telemetry readings as an operator.</summary>
    public async ValueTask<ServiceResult<TelemetrySeriesResponse>?> ReadTelemetrySeriesAsync(TelemetrySeriesRequest request, CancellationToken cancellationToken = default) =>
        _diagnostics is { } diagnostics
            ? await access.RunAsync(AdminPermission.Operate, token => diagnostics.GetTelemetrySeriesAsync(request, token), cancellationToken).ConfigureAwait(false)
            : null;

    /// <summary>Reads the recent span summaries as an administrator.</summary>
    public async ValueTask<ServiceResult<TelemetryTracesResponse>?> ReadTelemetryTracesAsync(CancellationToken cancellationToken = default) =>
        _diagnostics is { } diagnostics
            ? await access.RunAsync(AdminPermission.Administer, token => diagnostics.GetTelemetryTracesAsync(token), cancellationToken).ConfigureAwait(false)
            : null;

    #endregion

    #region Aliases

    /// <summary>Listing aliases and changing them in one atomic request.</summary>
    public IReadOnlyList<WorkbenchAction> Aliases()
    {
        if (_indices is not { } indices)
            return [];
        return
        [
            actions.Create("list-aliases", "List aliases",
                "Lists every alias and the index it points to.",
                AdminPermission.View, Contracts.AliasesResponse,
                token => indices.ListAliasesAsync(token)),
            actions.Create("update-aliases", "Change aliases",
                "Adds and removes aliases in one atomic request: searches see either every change or none. Moving an alias is a remove and an add.",
                AdminPermission.Administer,
                new UpdateAliasesRequest([new AliasAction(AliasActionKind.Remove, "current", "old-index"), new AliasAction(AliasActionKind.Add, "current", "new-index")]),
                Contracts.UpdateAliasesRequest, Contracts.AliasesResponse,
                (request, token) => indices.UpdateAliasesAsync(request, token), changesData: true),
        ];
    }

    #endregion

    #region Operations

    /// <summary>Starting long-running operations and listing backups. Progress is followed in the operations view.</summary>
    public IReadOnlyList<WorkbenchAction> StartOperations()
    {
        if (Operations is not { } operations)
            return [];
        return
        [
            actions.Create("list-backups", "Backups",
                "Lists the backups the server holds, with each one's parent in an incremental chain.",
                AdminPermission.Operate, Contracts.IReadOnlyListBackupSummary,
                token => operations.ListBackupsAsync(token)),
            actions.Create("start-backup", "Back up",
                "Copies the index's latest commit. Name a parent backup to store only what changed since it.",
                AdminPermission.Administer, new StartBackupRequest("index-name", "backup-name"), Contracts.StartBackupRequest, Contracts.OperationStatus,
                (request, token) => operations.StartBackupAsync(request, token), changesData: true),
            actions.Create("start-restore", "Restore",
                "Restores a backup, with its chain, into an index. Restoring over an existing index replaces its contents.",
                AdminPermission.Administer, new StartRestoreRequest("backup-name", "index-name"), Contracts.StartRestoreRequest, Contracts.OperationStatus,
                (request, token) => operations.StartRestoreAsync(request, token), changesData: true),
            actions.Create("start-migration", "Migrate codecs",
                "Rewrites the index's segments with the current codecs. Leave dryRun on to see what would change first.",
                AdminPermission.Administer, new StartCodecMigrationRequest("index-name"), Contracts.StartCodecMigrationRequest, Contracts.OperationStatus,
                (request, token) => operations.StartCodecMigrationAsync(request, token), changesData: true),
            actions.Create("start-reindex", "Reindex",
                "Copies documents into another index, optionally filtered, then can move an alias to it once every document is copied.",
                AdminPermission.Administer, new StartReindexRequest("source-index", "destination-index"), Contracts.StartReindexRequest, Contracts.OperationStatus,
                (request, token) => operations.StartReindexAsync(request, token), changesData: true),
            actions.Create("start-force-merge", "Force merge",
                "Merges an index's segments as a tracked operation, for merges too long to wait for.",
                AdminPermission.Administer, new StartForceMergeRequest("index-name"), Contracts.StartForceMergeRequest, Contracts.OperationStatus,
                (request, token) => operations.StartForceMergeAsync(request, token), changesData: true),
        ];
    }

    #endregion

    #region Diagnostics

    /// <summary>Slow queries, search analytics, cluster and licence state, capabilities and server diagnostics.</summary>
    public IReadOnlyList<WorkbenchAction> Diagnostics()
    {
        List<WorkbenchAction> offered = [];
        if (_diagnostics is { } diagnostics)
        {
            offered.Add(actions.Create("slow-queries", "Slow queries",
                "Lists recent searches slower than the configured threshold. Query text is redacted as configured on the server.",
                AdminPermission.Administer, Contracts.SlowQueryLogResponse,
                token => diagnostics.GetSlowQueriesAsync(token)));
            offered.Add(actions.Create("search-analytics", "Search analytics",
                "Summarises an index's recent searches: volume, latency and queries with no results.",
                AdminPermission.Administer, new IndexInput("index-name"), WorkbenchJsonContext.Default.IndexInput, Contracts.SearchAnalyticsResponse,
                (request, token) => diagnostics.GetSearchAnalyticsAsync(request.IndexName, token)));
        }
        if (_indices is { } indices)
        {
            offered.Add(actions.Create("capabilities", "Capabilities",
                "Lists the field types, queries, facets, aggregations, analysers and limits this server supports.",
                AdminPermission.Administer, Contracts.ServerCapabilities,
                token => indices.GetCapabilitiesAsync(token)));
        }
        if (_administration is { } administration)
        {
            offered.Add(actions.Create("server-diagnostics", "Server diagnostics",
                "Collects the server's runtime, storage and recent error information.",
                AdminPermission.Administer, new DiagnosticsRequest(), Contracts.DiagnosticsRequest, Contracts.DiagnosticsResponse,
                (request, token) => administration.GetDiagnosticsAsync(request, token)));
            offered.Add(actions.Create("cluster", "Cluster",
                "Shows the nodes this server knows about. A single local server reports itself.",
                AdminPermission.Administer, Contracts.ClusterInfoResponse,
                token => administration.GetClusterAsync(token)));
            offered.Add(actions.Create("licence", "Licence",
                "Shows the edition and licence state.",
                AdminPermission.Administer, Contracts.LicenceStatusResponse,
                token => administration.GetLicenceAsync(token)));
        }
        return offered;
    }

    #endregion
}
