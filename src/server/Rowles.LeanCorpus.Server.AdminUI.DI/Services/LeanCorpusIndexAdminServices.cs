using Rowles.LeanCorpus.Analysis.Analysers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Buffers;
using System.Text.Json;
using Rowles.LeanCorpus.Server.AdminUI.DependencyInjection.QueryTranslation;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.AdminUI.DependencyInjection;

/// <summary>
/// Implements the Admin UI's services over indexes registered in code. These indexes have no server schema or
/// registry, so the services read stored fields as they are, support a query subset that needs no schema, and refuse
/// creating, deleting, schema changes and document writes with <c>feature_unavailable</c>.
/// </summary>
public sealed partial class LeanCorpusIndexAdminServices : IIndexService, IInspectionService, IHealthService, IIndexMaintenanceService, ISearchService, IDocumentService
{
    private const string Unavailable = ApiFailureCodes.FeatureUnavailable;
    private readonly ILeanCorpusIndexProvider _indexes;
    private readonly LeanCorpusIndexAdminOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly AdminQueryCompiler _queries;

    /// <summary>Creates the services over the registered indexes.</summary>
    /// <param name="indexes">The indexes registered with <c>AddLeanCorpus</c>.</param>
    /// <param name="options">How documents are identified and queries are read.</param>
    /// <param name="time">The clock for response metadata.</param>
    /// <param name="logger">Receives why an index could not be opened, which users are not told.</param>
    public LeanCorpusIndexAdminServices(ILeanCorpusIndexProvider indexes, LeanCorpusIndexAdminOptions options, TimeProvider time, ILogger<LeanCorpusIndexAdminServices>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(indexes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        Validate(options);
        _indexes = indexes;
        _options = options;
        _time = time;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _queries = new AdminQueryCompiler(options);
    }

    internal static void Validate(LeanCorpusIndexAdminOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.DocumentIdField, nameof(options.DocumentIdField));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaximumResults, nameof(options.MaximumResults));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaximumQueryDepth, nameof(options.MaximumQueryDepth));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaximumQueryClauses, nameof(options.MaximumQueryClauses));
        foreach ((string field, IAnalyser analyser) in options.FieldAnalysers)
        {
            if (analyser is not IThreadLocalAnalyser)
                throw new ArgumentException($"The analyser of field '{field}' does not implement {nameof(IThreadLocalAnalyser)}.", nameof(options.FieldAnalysers));
        }
    }

    #region Indexes

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IReadOnlyList<IndexSummary>>> ListAsync(CancellationToken cancellationToken = default)
    {
        List<IndexSummary> summaries = [];
        foreach (string name in _indexes.Names.Order(StringComparer.Ordinal))
        {
            (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(name, cancellationToken).ConfigureAwait(false);
            long documents = 0;
            if (failure is null)
            {
                using SearcherLease lease = index!.AcquireSearcher();
                documents = lease.Searcher.Stats.LiveDocCount;
            }
            summaries.Add(new IndexSummary(name, name, string.Empty, documents, CreatedUtc(index)));
        }
        return Success<IReadOnlyList<IndexSummary>>(summaries);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IndexStatisticsResponse>> GetStatisticsAsync(string indexName, CancellationToken cancellationToken = default)
    {
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<IndexStatisticsResponse>(failure);
        using SearcherLease lease = index!.AcquireSearcher();
        IndexStats stats = lease.Searcher.Stats;
        return Success(new IndexStatisticsResponse(
            indexName,
            string.Empty,
            stats.LiveDocCount,
            Math.Max(0, stats.TotalDocCount - stats.LiveDocCount),
            lease.Searcher.GetIndexSize().TotalSizeBytes,
            lease.Searcher.GetIndexSize().SegmentCount,
            lease.CommitGeneration));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<RefreshIndexResponse>> RefreshAsync(RefreshIndexRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(request.IndexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<RefreshIndexResponse>(failure);
        index!.Refresh();
        using SearcherLease lease = index.AcquireSearcher();
        return Success(new RefreshIndexResponse(request.IndexName, lease.CommitGeneration));
    }

    /// <inheritdoc />
    public ValueTask<ServiceResult<IndexSchemaResponse>> GetSchemaAsync(string indexName, CancellationToken cancellationToken = default) =>
        Refused<IndexSchemaResponse>("Code-registered indexes have no server schema; their fields are defined by the documents the application writes.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<IndexSummary>> CreateAsync(CreateIndexRequest request, CancellationToken cancellationToken = default) =>
        Refused<IndexSummary>("Indexes are registered in code with AddLeanCorpus; add the index there.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<bool>> DeleteAsync(DeleteIndexRequest request, CancellationToken cancellationToken = default) =>
        Refused<bool>("Indexes are registered in code with AddLeanCorpus; remove the index there.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<IndexSummary>> UpdateSettingsAsync(UpdateIndexSettingsRequest request, CancellationToken cancellationToken = default) =>
        Refused<IndexSummary>("Code-registered indexes take their settings from the application's registration.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<SchemaCompatibilityResponse>> CheckSchemaAsync(UpdateIndexSchemaRequest request, CancellationToken cancellationToken = default) =>
        Refused<SchemaCompatibilityResponse>("Code-registered indexes have no server schema.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<SchemaCompatibilityResponse>> UpdateSchemaAsync(UpdateIndexSchemaRequest request, CancellationToken cancellationToken = default) =>
        Refused<SchemaCompatibilityResponse>("Code-registered indexes have no server schema.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<AnalyseResponse>> AnalyseAsync(string? indexName, AnalyseRequest request, CancellationToken cancellationToken = default) =>
        Refused<AnalyseResponse>("Analysis needs a server schema.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<AliasesResponse>> ListAliasesAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Success(new AliasesResponse([])));

    /// <inheritdoc />
    public ValueTask<ServiceResult<AliasesResponse>> UpdateAliasesAsync(UpdateAliasesRequest request, CancellationToken cancellationToken = default) =>
        Refused<AliasesResponse>("Aliases are a server feature.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<ServerCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        Refused<ServerCapabilities>("Capabilities describe a server; this adapter serves code-registered indexes.");

    #endregion

    #region Helpers

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "Index {IndexName} could not be opened.")]
    private static partial void LogUnavailable(ILogger logger, string indexName, Exception exception);

    private async ValueTask<(LeanCorpusIndexReference? Index, ApiFailure? Failure)> AcquireAsync(string? indexName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(indexName) || !_indexes.Names.Contains(indexName, StringComparer.Ordinal))
            return (null, new ApiFailure(ApiFailureCodes.IndexNotFound, "No index with that name is registered."));
        try
        {
            return (await _indexes.AcquireAsync(indexName, cancellationToken).ConfigureAwait(false), null);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            // The message can contain paths, so only the log gets it.
            LogUnavailable(_logger, indexName, exception);
            return (null, new ApiFailure(ApiFailureCodes.IndexUnavailable, "The index could not be opened. The application's log has the details.", true));
        }
    }

    private async ValueTask<(LeanCorpusIndexReference? Index, ApiFailure? Failure)> AcquireWritableAsync(string indexName, CancellationToken cancellationToken)
    {
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is null && !index!.GetDiagnostics().WritesAllowed)
            return (null, new ApiFailure(ApiFailureCodes.IndexReadOnly, "The index is registered read-only or its writer has failed."));
        return (index, failure);
    }

    private static DateTimeOffset CreatedUtc(LeanCorpusIndexReference? index) =>
        index is not null && Directory.Exists(index.Path)
            ? new DateTimeOffset(Directory.GetCreationTimeUtc(index.Path), TimeSpan.Zero)
            : DateTimeOffset.UnixEpoch;

    private static JsonElement WriteJson(Action<Utf8JsonWriter> write)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
            write(writer);
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private ResponseMetadata Metadata() => new(Guid.NewGuid().ToString("N"), ServerApiVersions.V1, _time.GetUtcNow());

    private ServiceResult<T> Success<T>(T value) => ServiceResult<T>.Success(Metadata(), value);

    private ServiceResult<T> Failed<T>(ApiFailure failure) => ServiceResult<T>.Failed(Metadata(), failure);

    private ValueTask<ServiceResult<T>> Refused<T>(string message) => ValueTask.FromResult(Failed<T>(new ApiFailure(Unavailable, message)));

    #endregion
}
