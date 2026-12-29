using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Server.Core.Serialisation;

namespace Rowles.LeanCorpus.Server.Core.Services;

public sealed partial class LocalServerCore
{
    #region Search and inspection

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SearchResponse>> SearchAsync(string indexName, SearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<SearchResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<SearchResponse>(start.Context, failure);
        OperationRoute route = await _ports.Router.RouteAsync(new OperationRouteRequest(start.Context, false), cancellationToken).ConfigureAwait(false);
        if (route is RejectedRoute or RemoteRoute)
            return Failure<SearchResponse>(start.Context, new ApiFailure("route_unavailable", "The search cannot execute on this server."));
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<SearchResponse>(start.Context, featureFailure);
        ConsistencyDecision consistency = await _ports.Consistency.ResolveAsync(start.Context, request.Consistency, cancellationToken).ConfigureAwait(false);
        if (!consistency.IsAllowed)
            return Failure<SearchResponse>(start.Context, new ApiFailure("consistency_unavailable", consistency.Reason ?? "The requested consistency is unavailable."));
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<SearchResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        LocalSearchSession? session = null;
        if (request.SessionId is not null)
        {
            if (_executor is not LocalIndexExecutor)
                return Failure<SearchResponse>(start.Context, new ApiFailure("unsupported_search", "Search sessions need the local index executor."));
            if (request.Consistency == RequestedConsistency.ReadYourWrites)
                return Failure<SearchResponse>(start.Context, new ApiFailure("invalid_search_request", "A search session reads a fixed snapshot and cannot wait for a write."));
            session = _sessions.Find(indexName, request.SessionId);
            if (session is null)
                return Failure<SearchResponse>(start.Context, LocalIndexExecutor.SessionNotFound());
        }
        if (request.Consistency == RequestedConsistency.ReadYourWrites)
        {
            if (request.ReadToken is not { } token)
                return Failure<SearchResponse>(start.Context, new ApiFailure("write_token_required", "ReadYourWrites consistency requires a write token."));
            if (token.Version != 1 || token.SequenceNumber <= 0 || !string.Equals(token.IndexId, entry!.Registration.Id, StringComparison.Ordinal))
                return Failure<SearchResponse>(start.Context, new ApiFailure("invalid_write_token", "The write token does not belong to this index."));
            try
            {
                using CancellationTokenSource consistencyWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                consistencyWait.CancelAfter(_options.MaximumConsistencyWait);
                await entry.Runtime.Commits.WaitUntilCommittedAsync(token.SequenceNumber, consistencyWait.Token).ConfigureAwait(false);
                entry.Runtime.Refresh();
            }
            catch (OperationCanceledException)
            {
                return Failure<SearchResponse>(start.Context, new ApiFailure(cancellationToken.IsCancellationRequested ? "consistency_wait_cancelled" : "consistency_wait_timeout", "Waiting for the requested write did not complete within the configured limit.", true));
            }
        }
        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            SearchResponse response = session is null
                ? await _executor.SearchAsync(start.Context, entry!.Handle, request, cancellationToken).ConfigureAwait(false)
                : await ((LocalIndexExecutor)_executor).SearchAsync(start.Context, entry!.Handle, request, session, () => _sessions.Now, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            double milliseconds = stopwatch.Elapsed.TotalMilliseconds;
            SearchDuration.Record(milliseconds);
            _telemetry.RecordSearchDuration(milliseconds, entry!.Registration.Name);
            _diagnostics.RecordSearch(entry!.Registration.Name, start.Context.Caller.SubjectId, request.Query, stopwatch.Elapsed, response.TotalHits, null);
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            return Success(start.Context, response);
        }
        catch (LocalExecutionException exception)
        {
            return SearchFailed(start.Context, entry!, request, stopwatch, exception.Failure);
        }
        catch (Rowles.LeanCorpus.Search.QueryExpansionLimitException exception)
        {
            return SearchFailed(start.Context, entry!, request, stopwatch, new ApiFailure("query_too_complex", exception.Message));
        }
        catch (NotSupportedException exception)
        {
            return SearchFailed(start.Context, entry!, request, stopwatch, new ApiFailure("unsupported_search", exception.Message));
        }
        catch (ArgumentException exception)
        {
            return SearchFailed(start.Context, entry!, request, stopwatch, new ApiFailure("invalid_sort", exception.Message));
        }
    }

    private ServiceResult<SearchResponse> SearchFailed(OperationContext context, IndexRuntimeEntry entry, SearchRequest request, Stopwatch stopwatch, ApiFailure failure)
    {
        _diagnostics.RecordSearch(entry.Registration.Name, context.Caller.SubjectId, request.Query, stopwatch.Elapsed, null, failure.Code);
        return Failure<SearchResponse>(context, failure);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IScanCursor>> OpenScanAsync(string indexName, ScanRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Scan, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<IScanCursor>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<IScanCursor>(start.Context, failure);
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<IScanCursor>(start.Context, featureFailure);
        if (_executor is not LocalIndexExecutor local)
            return Failure<IScanCursor>(start.Context, new ApiFailure("scan_not_supported", "Scans need the local index executor."));
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<IScanCursor>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        if (Interlocked.Increment(ref _openScans) > _options.MaximumConcurrentScans)
        {
            Interlocked.Decrement(ref _openScans);
            return Failure<IScanCursor>(start.Context, new ApiFailure("scan_limit_reached", "Too many scans are open. Retry after one completes.", true));
        }

        IScanCursor? cursor = null;
        bool returned = false;
        try
        {
            cursor = await local.OpenScanAsync(entry!.Handle, request, () => Interlocked.Decrement(ref _openScans), cancellationToken).ConfigureAwait(false);
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            returned = true;
            return Success(start.Context, cursor);
        }
        catch (LocalExecutionException exception)
        {
            return Failure<IScanCursor>(start.Context, exception.Failure);
        }
        catch (Rowles.LeanCorpus.Search.QueryExpansionLimitException exception)
        {
            return Failure<IScanCursor>(start.Context, new ApiFailure("query_too_complex", exception.Message));
        }
        finally
        {
            // The cursor gives its place back when it closes, which nobody else does unless the caller has it.
            if (cursor is null)
                Interlocked.Decrement(ref _openScans);
            else if (!returned)
                await cursor.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<ExplainResponse>> ExplainAsync(string indexName, ExplainRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<ExplainResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<ExplainResponse>(start.Context, failure);
        OperationRoute route = await _ports.Router.RouteAsync(new OperationRouteRequest(start.Context, false), cancellationToken).ConfigureAwait(false);
        if (route is RejectedRoute or RemoteRoute)
            return Failure<ExplainResponse>(start.Context, new ApiFailure("route_unavailable", "The explanation cannot execute on this server."));
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return Failure<ExplainResponse>(start.Context, featureFailure);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<ExplainResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        try
        {
            ExplainResponse response = await _executor.ExplainAsync(start.Context, entry!.Handle, request, cancellationToken).ConfigureAwait(false);
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            return Success(start.Context, response);
        }
        catch (LocalExecutionException exception)
        {
            return Failure<ExplainResponse>(start.Context, exception.Failure);
        }
        catch (NotSupportedException exception)
        {
            return Failure<ExplainResponse>(start.Context, new ApiFailure("explain_not_supported", exception.Message));
        }
        catch (ArgumentException exception)
        {
            return Failure<ExplainResponse>(start.Context, new ApiFailure("invalid_explain_request", exception.Message));
        }
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<CountResponse>> CountAsync(string indexName, CountRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitLocalSearchAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<CountResponse>(start.Context, refused);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<CountResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        LocalSearchSession? session = null;
        if (request.SessionId is not null && (session = _sessions.Find(indexName, request.SessionId)) is null)
            return Failure<CountResponse>(start.Context, LocalIndexExecutor.SessionNotFound());
        try
        {
            CountResponse response = await ((LocalIndexExecutor)_executor).CountAsync(entry!.Handle, request, session, () => _sessions.Now, cancellationToken).ConfigureAwait(false);
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            return Success(start.Context, response);
        }
        catch (LocalExecutionException exception)
        {
            return Failure<CountResponse>(start.Context, exception.Failure);
        }
        catch (Rowles.LeanCorpus.Search.QueryExpansionLimitException exception)
        {
            return Failure<CountResponse>(start.Context, new ApiFailure("query_too_complex", exception.Message));
        }
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<ValidateQueryResponse>> ValidateQueryAsync(string indexName, ValidateQueryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitLocalSearchAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<ValidateQueryResponse>(start.Context, refused);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<ValidateQueryResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        ValidateQueryResponse response = await ((LocalIndexExecutor)_executor).ValidateQueryAsync(entry!.Handle, request, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, response);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SearchSessionResponse>> OpenSearchSessionAsync(string indexName, OpenSearchSessionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitLocalSearchAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<SearchSessionResponse>(start.Context, refused);
        TimeSpan keepAlive = request.KeepAlive ?? _options.DefaultSearchSessionKeepAlive;
        if (keepAlive <= TimeSpan.Zero || keepAlive > _options.MaximumSearchSessionKeepAlive)
            return Failure<SearchSessionResponse>(start.Context, new ApiFailure("invalid_search_request", $"The session keep-alive must be positive and at most {_options.MaximumSearchSessionKeepAlive}."));
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<SearchSessionResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        if (!_sessions.TryReserve())
            return Failure<SearchSessionResponse>(start.Context, new ApiFailure("search_session_limit_reached", "Too many search sessions are open. Close one or retry after one expires.", true));
        LocalSearchSession session;
        try
        {
            session = await ((LocalIndexExecutor)_executor).OpenSearchSessionAsync(entry!.Handle, indexName, keepAlive, _sessions.Now, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _sessions.CancelReservation();
            throw;
        }
        _sessions.Add(session);
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, new SearchSessionResponse(session.Id, indexName, session.CommitGeneration, session.ExpiresUtc));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SearchSessionResponse>> CloseSearchSessionAsync(string indexName, string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitLocalSearchAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<SearchSessionResponse>(start.Context, refused);
        if (!_sessions.Close(indexName, sessionId, out LocalSearchSession? closed))
            return Failure<SearchSessionResponse>(start.Context, LocalIndexExecutor.SessionNotFound());
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, new SearchSessionResponse(closed!.Id, indexName, closed.CommitGeneration, _sessions.Now));
    }

    /// <summary>The admission checks shared by search operations that run only on the local executor.</summary>
    private async ValueTask<ApiFailure?> AdmitLocalSearchAsync(OperationStart start, CancellationToken cancellationToken)
    {
        if (start.Failure is { } authenticationFailure)
            return authenticationFailure;
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return failure;
        OperationRoute route = await _ports.Router.RouteAsync(new OperationRouteRequest(start.Context, false), cancellationToken).ConfigureAwait(false);
        if (route is RejectedRoute or RemoteRoute)
            return new ApiFailure("route_unavailable", "The operation cannot execute on this server.");
        if (await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false) is { } featureFailure)
            return featureFailure;
        return _executor is LocalIndexExecutor ? null : new ApiFailure("unsupported_search", "This operation needs the local index executor.");
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<InspectionResponse>> InspectAsync(string indexName, InspectionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Inspect, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<InspectionResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<InspectionResponse>(start.Context, failure);
        InspectionDecision decision = await _ports.Inspection.EvaluateAsync(start.Context, request, cancellationToken).ConfigureAwait(false);
        if (!decision.IsAllowed)
            return Failure<InspectionResponse>(start.Context, new ApiFailure("inspection_denied", decision.Reason ?? "The inspection request is not allowed."));
        if (request.Limit < 1 || request.Limit > _options.MaximumInspectionItems || request.Limit > decision.MaximumLimit)
            return Failure<InspectionResponse>(start.Context, new ApiFailure("invalid_inspection_limit", "The inspection limit is outside the configured bounds."));

        IndexRuntimeEntry? entry = null;
        if (request.Resource is not InspectionResource.IndexInventory)
        {
            if (!TryGetEntry(indexName, out entry))
                return Failure<InspectionResponse>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        }

        object payload;
        bool truncated = false;
        switch (request.Resource)
        {
            case InspectionResource.IndexInventory:
                IReadOnlyList<IndexRuntimeEntry> inventory = _registry.List();
                payload = inventory.Take(request.Limit).Select(ToSummary).ToArray();
                truncated = inventory.Count > request.Limit;
                break;
            case InspectionResource.Storage:
                using (SearcherLease storageLease = entry!.Runtime.Searchers.AcquireLease())
                {
                    var size = storageLease.Searcher.GetIndexSize();
                    payload = new StorageInspectionPayload(indexName, size.TotalSizeBytes, size.SegmentCount, size.Segments.Take(request.Limit).ToArray());
                    truncated = size.SegmentCount > request.Limit;
                }
                break;
            case InspectionResource.ReaderState:
                ReaderManagerDiagnostics diagnostics = entry!.Runtime.Searchers.GetReaderDiagnostics();
                payload = new ReaderInspectionPayload(
                    indexName,
                    diagnostics.ActiveReaders,
                    diagnostics.ActiveLeases,
                    diagnostics.Refreshes,
                    diagnostics.RefreshFailures,
                    diagnostics.DisposedReaders,
                    entry.Runtime.Searchers.ConsecutiveRefreshFailures,
                    entry.Runtime.Searchers.LastRefreshError?.Message);
                break;
            case InspectionResource.Fields:
                payload = entry!.Registration.Schema.Fields.Take(request.Limit).ToArray();
                truncated = entry.Registration.Schema.Fields.Count > request.Limit;
                break;
            case InspectionResource.Segments:
                using (SearcherLease segmentLease = entry!.Runtime.Searchers.AcquireLease())
                {
                    var segmentSizes = segmentLease.Searcher.GetIndexSize().Segments;
                    payload = segmentSizes.Take(request.Limit).ToArray();
                    truncated = segmentSizes.Count > request.Limit;
                }
                break;
            case InspectionResource.Documents:
                using (SearcherLease documentLease = entry!.Runtime.Searchers.AcquireLease())
                {
                    TopDocs docs = documentLease.Searcher.Search(new MatchAllDocsQuery(), request.Limit, cancellationToken);
                    payload = docs.ScoreDocs.Select(score => ToBoundedInspectionDocument(documentLease, score, _options.MaximumInspectionValueLength)).ToArray();
                    truncated = docs.TotalHits > request.Limit;
                }
                break;
            case InspectionResource.Terms:
            case InspectionResource.Postings:
            case InspectionResource.VectorGraph:
                return Failure<InspectionResponse>(start.Context, new ApiFailure("inspection_not_supported", $"Inspection resource '{request.Resource}' has a typed endpoint: inspection/terms, inspection/postings or inspection/field-statistics."));
            case InspectionResource.Analysis:
                return Failure<InspectionResponse>(start.Context, new ApiFailure("inspection_not_supported", "Analysis is available through the analyse endpoint."));
            case InspectionResource.EnterpriseTopology:
                return Failure<InspectionResponse>(start.Context, new ApiFailure("inspection_not_supported", $"Inspection resource '{request.Resource}' is not available in Community Server."));
            default:
                return Failure<InspectionResponse>(start.Context, new ApiFailure("invalid_inspection_resource", "The inspection resource is not recognised."));
        }

        JsonElement data = payload switch
        {
            IndexSummary[] inventory => JsonSerializer.SerializeToElement(inventory, ServerCoreJsonSerialiserContext.Default.IndexSummaryArray),
            StorageInspectionPayload storage => JsonSerializer.SerializeToElement(storage, ServerCoreJsonSerialiserContext.Default.StorageInspectionPayload),
            ReaderInspectionPayload reader => JsonSerializer.SerializeToElement(reader, ServerCoreJsonSerialiserContext.Default.ReaderInspectionPayload),
            IndexFieldDefinition[] fields => JsonSerializer.SerializeToElement(fields, ServerCoreJsonSerialiserContext.Default.IndexFieldDefinitionArray),
            SegmentSizeReport[] segments => JsonSerializer.SerializeToElement(segments, ServerCoreJsonSerialiserContext.Default.SegmentSizeReportArray),
            BoundedInspectionDocument[] documents => JsonSerializer.SerializeToElement(documents, ServerCoreJsonSerialiserContext.Default.BoundedInspectionDocumentArray),
            _ => throw new InvalidOperationException("The inspection payload type is not registered for serialisation.")
        };
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, new InspectionResponse(request.Resource, data, truncated));
    }

    private static BoundedInspectionDocument ToBoundedInspectionDocument(SearcherLease lease, ScoreDoc scoreDocument, int maximumValueLength)
    {
        IReadOnlyDictionary<string, IReadOnlyList<string>> stored = lease.Searcher.GetStoredFields(scoreDocument.DocId);
        string documentId = stored.TryGetValue(ServerDocumentMapper.DocumentIdField, out IReadOnlyList<string>? identifiers) && identifiers.Count > 0
            ? identifiers[0]
            : scoreDocument.DocId.ToString(CultureInfo.InvariantCulture);
        string raw = stored.TryGetValue(ServerDocumentMapper.RawDocumentField, out IReadOnlyList<string>? rawDocuments) && rawDocuments.Count > 0
            ? rawDocuments[0]
            : string.Empty;
        bool truncated = raw.Length > maximumValueLength;
        return new BoundedInspectionDocument(documentId, truncated ? raw[..maximumValueLength] : raw, truncated);
    }

    private static ExplainResponse ToExplainResponse(Explanation explanation) =>
        new(explanation.Score > 0f, explanation.Score, explanation.Description, explanation.Details.Select(ToExplainResponse).ToArray());

    #endregion
}
