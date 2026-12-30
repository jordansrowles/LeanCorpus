using System.Diagnostics;
using System.Globalization;
using System.Text;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.QueryTranslation;
using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Search.Aggregations;
using Rowles.LeanCorpus.Server.Core.Schema;
using ServerFacetResult = Rowles.LeanCorpus.Server.Abstractions.Contracts.Search.FacetResult;
using AggregationResult = Rowles.LeanCorpus.Server.Abstractions.Contracts.Search.AggregationResult;

namespace Rowles.LeanCorpus.Server.Core.Execution;

/// <summary>Default transport-independent executor for local physical indexes.</summary>
public sealed partial class LocalIndexExecutor(ServerCoreOptions options) : ILocalIndexExecutor
{
    private readonly ServerCoreOptions _options = options ?? throw new ArgumentNullException(nameof(options));

    /// <inheritdoc />
    public async ValueTask<LocalWriteResult> WriteAsync(OperationContext context, LocalIndexHandle index, BulkDocumentsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        using LocalIndexHandle.OperationLease operationLease = await index.EnterOperationWithLeaseAsync(cancellationToken).ConfigureAwait(false);
        if (index.Mode != LocalIndexOpenMode.ReadWrite)
            throw new InvalidOperationException("The selected local index is read-only.");

        List<BulkDocumentResult> results = new(request.Operations.Count);
        int accepted = 0;
        LocalCommitReceipt? receipt = null;
        bool committed = false;
        bool commitRequired = false;
        long lastSequence = 0;
        IndexRuntime runtime = index.Runtime;
        lock (runtime.WriteLock)
        {
            BulkWritePreparation preparation = PrepareBulkWrite(runtime, request, out LeanDocument[] bulkDocuments);
            if (preparation != BulkWritePreparation.Ineligible)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (preparation == BulkWritePreparation.AppendOnly)
                {
                    runtime.Writer.AddDocuments(bulkDocuments);
                }
                else
                {
                    List<(string Term, LeanDocument Replacement)> replacements = new(bulkDocuments.Length);
                    for (int i = 0; i < bulkDocuments.Length; i++)
                        replacements.Add((request.Operations[i].DocumentId, bulkDocuments[i]));
                    runtime.Writer.UpdateDocuments(ServerDocumentMapper.DocumentIdField, replacements);
                }

                foreach (BulkDocumentOperation operation in request.Operations)
                {
                    lastSequence = runtime.MarkWrite();
                    accepted++;
                    results.Add(new BulkDocumentResult(operation.DocumentId, true));
                }
            }
            else
            {
                List<(string Id, LeanDocument Document)> pendingReplacements = new(request.Operations.Count);
                HashSet<string> pendingReplacementIds = new(StringComparer.Ordinal);

                void FlushPendingReplacements()
                {
                    if (pendingReplacements.Count == 0)
                        return;

                    List<(string Term, LeanDocument Replacement)> replacements = new(pendingReplacements.Count);
                    foreach ((string id, LeanDocument document) in pendingReplacements)
                        replacements.Add((id, document));
                    runtime.Writer.UpdateDocuments(ServerDocumentMapper.DocumentIdField, replacements);
                    foreach ((string id, _) in pendingReplacements)
                    {
                        lastSequence = runtime.MarkWrite();
                        accepted++;
                        results.Add(new BulkDocumentResult(id, true));
                    }
                    pendingReplacements.Clear();
                    pendingReplacementIds.Clear();
                }

                for (int operationIndex = 0; operationIndex < request.Operations.Count; operationIndex++)
                {
                    BulkDocumentOperation operation = request.Operations[operationIndex];
                    if (cancellationToken.IsCancellationRequested)
                    {
                        FlushPendingReplacements();
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    if (string.IsNullOrWhiteSpace(operation.DocumentId))
                    {
                        FlushPendingReplacements();
                        results.Add(new BulkDocumentResult(operation.DocumentId, false, new ApiFailure("invalid_document_id", "Document IDs are required.")));
                        continue;
                    }

                    switch (operation.Kind)
                    {
                        case DocumentOperationKind.Index:
                        case DocumentOperationKind.Update:
                            if (operation.Document is not { ValueKind: System.Text.Json.JsonValueKind.Object } document)
                            {
                                FlushPendingReplacements();
                                results.Add(new BulkDocumentResult(operation.DocumentId, false, new ApiFailure("invalid_document", "Index and update operations require a JSON object.")));
                                continue;
                            }
                            if (!ServerDocumentMapper.TryMap(operation.DocumentId, document, runtime.Schema, _options.MaximumDocumentBytes, _options.MaximumGeoShapePoints, out LeanDocument? mapped, out string code, out string message))
                            {
                                FlushPendingReplacements();
                                results.Add(new BulkDocumentResult(operation.DocumentId, false, new ApiFailure(code, message)));
                                continue;
                            }

                            if (!pendingReplacementIds.Add(operation.DocumentId))
                            {
                                FlushPendingReplacements();
                                runtime.Writer.UpdateDocument(ServerDocumentMapper.DocumentIdField, operation.DocumentId, mapped!);
                                lastSequence = runtime.MarkWrite();
                                accepted++;
                                results.Add(new BulkDocumentResult(operation.DocumentId, true));
                                break;
                            }

                            pendingReplacements.Add((operation.DocumentId, mapped!));
                            break;
                        case DocumentOperationKind.Delete:
                            FlushPendingReplacements();
                            runtime.Writer.DeleteDocuments(new TermQuery(ServerDocumentMapper.DocumentIdField, operation.DocumentId));
                            lastSequence = runtime.MarkWrite();
                            accepted++;
                            results.Add(new BulkDocumentResult(operation.DocumentId, true));
                            break;
                        default:
                            FlushPendingReplacements();
                            results.Add(new BulkDocumentResult(operation.DocumentId, false, new ApiFailure("invalid_operation", "The document operation is not recognised.")));
                            break;
                    }
                }

                FlushPendingReplacements();
            }

            if (accepted > 0 && (request.Refresh || request.Durability == RequestedWriteDurability.LocalFsync || runtime.PendingOperations >= _options.MaximumUncommittedOperations))
                commitRequired = true;
        }

        if (commitRequired)
        {
            CommitResult result = runtime.Commits.CommitUnderOperation(request.Refresh, operationLease.PhysicalOperation);
            receipt = result switch
            {
                CommitPublished published => published.Receipt,
                CommitFailed failed => throw new IOException(failed.Message, failed.Exception),
                NothingToCommit => null
            };
            committed = receipt is not null;
        }

        using SearcherLease visible = runtime.Searchers.AcquireLease();
        return new LocalWriteResult(results, accepted, committed, receipt, lastSequence, visible.CommitGeneration);
    }

    private enum BulkWritePreparation
    {
        Ineligible,
        AppendOnly,
        ReplacementBatch
    }

    private BulkWritePreparation PrepareBulkWrite(IndexRuntime runtime, BulkDocumentsRequest request, out LeanDocument[] documents)
    {
        documents = [];
        if (request.Operations.Count == 0
            || request.Operations.Any(static operation => operation.Kind is not (DocumentOperationKind.Index or DocumentOperationKind.Update)))
            return BulkWritePreparation.Ineligible;

        HashSet<string> ids = new(StringComparer.Ordinal);
        List<LeanDocument> mappedDocuments = new(request.Operations.Count);
        foreach (BulkDocumentOperation operation in request.Operations)
        {
            if (string.IsNullOrWhiteSpace(operation.DocumentId)
                || !ids.Add(operation.DocumentId)
                || operation.Document is not { ValueKind: System.Text.Json.JsonValueKind.Object } document
                || !ServerDocumentMapper.TryMap(operation.DocumentId, document, runtime.Schema, _options.MaximumDocumentBytes, _options.MaximumGeoShapePoints, out LeanDocument? mapped, out _, out _))
                return BulkWritePreparation.Ineligible;
            mappedDocuments.Add(mapped!);
        }

        documents = mappedDocuments.ToArray();
        if (runtime.PendingOperations != 0)
            return BulkWritePreparation.ReplacementBatch;

        using SearcherLease visible = runtime.Searchers.AcquireLease();
        if (visible.CommitGeneration != runtime.Writer.CurrentCommitGeneration)
            return BulkWritePreparation.ReplacementBatch;

        if (visible.Searcher.Stats.LiveDocCount == 0)
            return BulkWritePreparation.AppendOnly;

        if (ids.Count <= TermInSetQuery.MaxTermCount)
        {
            TopDocs existingIds = visible.Searcher.Search(
                new TermInSetQuery(ServerDocumentMapper.DocumentIdField, ids),
                topN: 1);
            if (existingIds.TotalHits > 0)
                return BulkWritePreparation.ReplacementBatch;
            return BulkWritePreparation.AppendOnly;
        }

        return BulkWritePreparation.ReplacementBatch;
    }

    /// <inheritdoc />
    public ValueTask<SearchResponse> SearchAsync(OperationContext context, LocalIndexHandle index, SearchRequest request, CancellationToken cancellationToken = default)
        => SearchAsync(context, index, request, session: null, static () => DateTimeOffset.UtcNow, cancellationToken);

    /// <summary>Searches the latest snapshot, or the snapshot a search session holds.</summary>
    internal async ValueTask<SearchResponse> SearchAsync(OperationContext context, LocalIndexHandle index, SearchRequest request, LocalSearchSession? session, Func<DateTimeOffset> clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        using IDisposable operationLease = await index.EnterOperationAsync(cancellationToken).ConfigureAwait(false);
        // Entered after the gate: a runtime transition releases sessions while it holds the gate.
        using SessionUse use = SessionUse.Enter(session, clock);
        IndexRuntime runtime = session?.Runtime ?? index.Runtime;
        ValidateSearchRequest(request);

        // The lease is taken before translation so that a more-like-this source document resolves on the searched snapshot.
        SearcherLease? owned = session is null ? runtime.Searchers.AcquireLease() : null;
        try
        {
            SearcherLease lease = owned ?? session!.Lease;
            if (!ServerQueryTranslator.TryTranslate(request.Query, runtime.Schema, _options, index.Descriptor.Settings.DefaultField, index.Descriptor.Settings.MaximumQueryClauses, out Query? query, out ApiFailure? queryFailure, DocumentResolver(lease, cancellationToken)))
                throw new LocalExecutionException(queryFailure!);
            CollapseField? collapse = BuildCollapse(request, runtime.Schema);
            List<SortField> sorts = BuildSorts(request.Sort, runtime.Schema);
            IFacetRequest[] facetRequests = BuildFacetRequests(request.Facets, runtime.Schema);
            ISearchAggregationRequest[] aggregationRequests = BuildAggregations(request.Aggregations, runtime.Schema);
            HighlightPlan? highlight = BuildHighlightPlan(request, runtime.Schema, query!);
            Query? rescoreQuery = null;
            if (request.Rescore is { } rescoreDefinition
                && !ServerQueryTranslator.TryTranslate(rescoreDefinition.Query, runtime.Schema, _options, index.Descriptor.Settings.DefaultField, index.Descriptor.Settings.MaximumQueryClauses, out rescoreQuery, out ApiFailure? rescoreFailure))
                throw new LocalExecutionException(rescoreFailure!);

            Stopwatch stopwatch = Stopwatch.StartNew();
            TopDocs documents;
            if (rescoreQuery is not null)
            {
                RescoreDefinition definition = request.Rescore!;
                TopDocs window = lease.Searcher.Search(query!, definition.WindowSize, sorts, SearchOptions.Default);
                documents = new QueryRescorer(rescoreQuery, definition.QueryWeight, definition.RescoreQueryWeight).Rescore(lease.Searcher, window, request.Size);
            }
            else if (collapse is not null)
                documents = lease.Searcher.SearchWithCollapse(query!, request.Size, collapse);
            else if (request.SearchAfter is not null)
            {
                if (!TryDecodeSearchAfter(request.SearchAfter, sorts, out SearchAfterValue[] after))
                    throw new LocalExecutionException(new ApiFailure("invalid_search_after", "Search-after is not a valid cursor for the requested sort order."));
                documents = lease.Searcher.SearchAfter(after, query!, request.Size, sorts);
            }
            else
                documents = lease.Searcher.Search(query!, request.Size, sorts, SearchOptions.Default);

            // Facets and aggregations cover every match, whatever page or collapse the hits use.
            IReadOnlyList<ServerFacetResult>? facets = facetRequests.Length == 0
                ? null
                : MapFacets(request.Facets!, lease.Searcher.SearchWithFacetRequests(query!, 1, facetRequests, cancellationToken).Facets);
            IReadOnlyList<AggregationResult>? aggregations = aggregationRequests.Length == 0
                ? null
                : MapAggregations(request.Aggregations!, lease.Searcher.SearchWithAggregations(query!, 1, aggregationRequests, cancellationToken).Aggregations);
            stopwatch.Stop();

            SearchHit[] hits = documents.ScoreDocs.Select(score => ToSearchHit(lease, score, request.IncludeDocuments, sorts, highlight)).ToArray();
            // A rescored page has no search-after cursor: its order exists only within the window.
            IReadOnlyList<object?>? next = hits.Length == 0 || collapse is not null || rescoreQuery is not null ? null : CreateSearchAfter(lease, documents.ScoreDocs[^1], sorts);
            return new SearchResponse(hits, documents.TotalHits, TotalHitsRelation.Exact, ScoringModel.ShardLocal,
                new ShardSearchSummary(1, documents.IsPartial ? 0 : 1, documents.IsPartial ? 1 : 0, 0),
                new SearchTiming((long)stopwatch.Elapsed.TotalMilliseconds), next, facets, null, documents.IsPartial, aggregations);
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private void ValidateSearchRequest(SearchRequest request)
    {
        if (request.Size < 1 || request.Size > _options.MaximumSearchResults)
            throw new LocalExecutionException(new ApiFailure("invalid_search_request", "The requested result size is outside the configured limit."));
        if (IsRankOnly(request.Query) && (request.Sort is { Count: > 0 } || request.SearchAfter is { Count: > 0 } || request.Facets is { Count: > 0 } || request.Aggregations is { Count: > 0 } || request.Collapse is not null))
            throw new LocalExecutionException(new ApiFailure("unsupported_search", "Hybrid and more-like-this queries return a ranked list; they cannot be sorted, paged with search-after, faceted, aggregated or collapsed."));
        if (request.Rescore is { } rescore)
        {
            if (request.Sort is { Count: > 0 } || request.SearchAfter is not null || request.Collapse is not null || IsRankOnly(request.Query) || IsRankOnly(rescore.Query))
                throw new LocalExecutionException(new ApiFailure("unsupported_search", "Rescoring re-ranks a relevance-ordered window; it cannot be combined with sort, search-after, collapse, hybrid or more-like-this queries."));
            if (rescore.WindowSize < request.Size || rescore.WindowSize > _options.MaximumRescoreWindow)
                throw new LocalExecutionException(new ApiFailure("invalid_search_request", $"The rescore window must be at least the result size and at most {_options.MaximumRescoreWindow}."));
            if (!float.IsFinite(rescore.QueryWeight) || !float.IsFinite(rescore.RescoreQueryWeight))
                throw new LocalExecutionException(new ApiFailure("invalid_search_request", "Rescore weights must be finite numbers."));
        }
        if ((request.Facets?.Count ?? 0) + (request.Aggregations?.Count ?? 0) > _options.MaximumAggregations)
            throw new LocalExecutionException(new ApiFailure("invalid_search_request", $"A search may request at most {_options.MaximumAggregations} facets and aggregations together."));
    }

    /// <summary>
    /// Opens a point-in-time scan: a physical runtime pin and one searcher lease are held until the cursor is disposed,
    /// and every batch pages with search-after over that same snapshot.
    /// </summary>
    /// <remarks>
    /// The index's exclusive operation gate is held only while the pin and lease are taken. A cursor can stay open for
    /// the whole scan duration, for example while a gRPC stream waits on HTTP/2 back-pressure, and holding the gate
    /// for that time would block every search and write on the index.
    /// </remarks>
    internal async ValueTask<IScanCursor> OpenScanAsync(LocalIndexHandle index, ScanRequest request, Action onClosed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(request);
        if (request.BatchSize < 1 || request.BatchSize > _options.MaximumScanBatchSize)
            throw new LocalExecutionException(new ApiFailure("invalid_scan_request", "The requested batch size is outside the configured limit."));
        IndexRuntime runtime = index.Runtime;
        if (IsRankOnly(request.Query))
            throw new LocalExecutionException(new ApiFailure("unsupported_query", "Hybrid and more-like-this queries return a ranked list and cannot be scanned."));
        if (!ServerQueryTranslator.TryTranslate(request.Query, runtime.Schema, _options, index.Descriptor.Settings.DefaultField, index.Descriptor.Settings.MaximumQueryClauses, out Query? query, out ApiFailure? queryFailure))
            throw new LocalExecutionException(queryFailure!);
        List<SortField> sorts;
        try
        {
            sorts = BuildSorts(request.Sort is { Count: > 0 } ? request.Sort : [new SortDefinition("_id", SortDirection.Ascending)], runtime.Schema);
        }
        catch (ArgumentException exception)
        {
            throw new LocalExecutionException(new ApiFailure("invalid_sort", exception.Message));
        }
        if (sorts.Any(static sort => sort.Type == SortFieldType.Score))
            throw new LocalExecutionException(new ApiFailure("invalid_sort", "Scans cannot sort by score; use stored fields and _id."));
        SearchAfterValue[]? after = null;
        if (request.SearchAfter is { Count: > 0 } && !TryDecodeSearchAfter(request.SearchAfter, sorts, out after))
            throw new LocalExecutionException(new ApiFailure("invalid_search_after", "Search-after is not a valid cursor for the requested sort order."));

        IDisposable pin;
        SearcherLease lease;
        using (await index.EnterOperationAsync(cancellationToken).ConfigureAwait(false))
        {
            IndexRuntime admitted = index.Runtime;
            pin = admitted.EnterPhysicalOperation();
            try
            {
                lease = admitted.Searchers.AcquireLease();
            }
            catch
            {
                pin.Dispose();
                throw;
            }
        }

        try
        {
            return new LocalScanCursor(lease, pin, query!, sorts, after, request, DateTimeOffset.UtcNow + _options.MaximumScanDuration, onClosed);
        }
        catch
        {
            // Counting can fail, for example on an expansion limit or a read failure. A leaked lease would pin its
            // generation and stop the physical runtime from closing.
            try { lease.Dispose(); }
            finally { pin.Dispose(); }
            throw;
        }
    }

    private sealed class LocalScanCursor : IScanCursor
    {
        private readonly SearcherLease _lease;
        private readonly IDisposable _pin;
        private readonly Query _query;
        private readonly List<SortField> _sorts;
        private readonly ScanRequest _request;
        private readonly DateTimeOffset _deadline;
        private readonly Action _onClosed;
        private SearchAfterValue[]? _after;
        private bool _exhausted;
        private int _disposed;

        internal LocalScanCursor(SearcherLease lease, IDisposable pin, Query query, List<SortField> sorts, SearchAfterValue[]? after, ScanRequest request, DateTimeOffset deadline, Action onClosed)
        {
            _lease = lease;
            _pin = pin;
            _query = query;
            _sorts = sorts;
            _after = after;
            _request = request;
            _deadline = deadline;
            _onClosed = onClosed;
            // Count once on the held snapshot; every batch reads the same searcher.
            TotalHits = lease.Searcher.Count(query);
            CommitGeneration = lease.CommitGeneration;
        }

        public long TotalHits { get; }

        public long CommitGeneration { get; }

        public DateTimeOffset ExpiresUtc => _deadline;

        public ValueTask<ScanBatch?> ReadNextAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (_exhausted)
                return ValueTask.FromResult<ScanBatch?>(null);
            if (DateTimeOffset.UtcNow > _deadline)
                throw new ScanExpiredException("The scan exceeded the maximum scan duration. Resume with the last cursor.");

            TopDocs page = _after is null
                ? _lease.Searcher.Search(_query, _request.BatchSize, _sorts, SearchOptions.Default)
                : _lease.Searcher.SearchAfter(_after, _query, _request.BatchSize, _sorts);
            if (page.ScoreDocs.Length == 0)
            {
                _exhausted = true;
                return ValueTask.FromResult<ScanBatch?>(null);
            }
            ScoreDoc last = page.ScoreDocs[^1];
            SearchHit[] hits = page.ScoreDocs.Select(score => ToSearchHit(_lease, score, _request.IncludeDocuments, _sorts, highlight: null)).ToArray();
            _after = _lease.Searcher.CaptureSortValues(last, _sorts);
            if (page.ScoreDocs.Length < _request.BatchSize)
                _exhausted = true;
            return ValueTask.FromResult<ScanBatch?>(new ScanBatch(hits, CreateSearchAfter(_lease, last, _sorts)));
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return ValueTask.CompletedTask;
            try
            {
                _lease.Dispose();
            }
            finally
            {
                try { _pin.Dispose(); }
                finally { _onClosed(); }
            }
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public async ValueTask<ExplainResponse> ExplainAsync(OperationContext context, LocalIndexHandle index, ExplainRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        using IDisposable operation = await index.EnterOperationAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.DocumentId))
            throw new LocalExecutionException(new ApiFailure("invalid_document_id", "A document ID is required for explanations."));
        IndexRuntime runtime = index.Runtime;
        using SearcherLease lease = runtime.Searchers.AcquireLease();
        Func<string, int?> resolveDocument = DocumentResolver(lease, cancellationToken);
        if (!ServerQueryTranslator.TryTranslate(request.Query, runtime.Schema, _options, index.Descriptor.Settings.DefaultField, index.Descriptor.Settings.MaximumQueryClauses, out Query? query, out ApiFailure? queryFailure, resolveDocument))
            throw new LocalExecutionException(queryFailure!);
        int? document = resolveDocument(request.DocumentId);
        if (document is null)
            return new ExplainResponse(false, null, "The document does not exist.");
        Explanation? explanation = query switch
        {
            TermQuery term => lease.Searcher.Explain(term, document.Value),
            VectorQuery vector => lease.Searcher.Explain(vector, document.Value),
            _ => null
        };
        if (explanation is null)
            throw new NotSupportedException("Explanations are available for term and vector queries only.");
        return ToExplainResponse(explanation);
    }

    /// <summary>Whether the query ranks the whole index itself, so it supports only a top-k score-ordered search.</summary>
    internal static bool IsRankOnly(QueryDefinition query) => query is HybridQueryDefinition or MoreLikeThisQueryDefinition;

    /// <summary>Resolves a server document ID to its internal document number on one searcher snapshot.</summary>
    internal static Func<string, int?> DocumentResolver(SearcherLease lease, CancellationToken cancellationToken) => documentId =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var query = new TermQuery(ServerDocumentMapper.DocumentIdField, documentId);
        TopDocs match = cancellationToken.CanBeCanceled
            ? lease.Searcher.Search(query, 1, cancellationToken)
            : lease.Searcher.Search(query, 1);
        return match.ScoreDocs.Length == 0 ? null : match.ScoreDocs[0].DocId;
    };

    private static SearchHit ToSearchHit(
        SearcherLease lease,
        ScoreDoc scoreDocument,
        bool includeDocument,
        IReadOnlyList<SortField> sorts,
        HighlightPlan? highlight)
    {
        IReadOnlyDictionary<string, IReadOnlyList<string>> stored = lease.Searcher.GetStoredFields(scoreDocument.DocId);
        string documentId = stored.TryGetValue(ServerDocumentMapper.DocumentIdField, out IReadOnlyList<string>? identifiers) && identifiers.Count > 0 ? identifiers[0] : scoreDocument.DocId.ToString(CultureInfo.InvariantCulture);
        System.Text.Json.JsonElement? document = null;
        IReadOnlyDictionary<string, IReadOnlyList<string>>? highlights = null;
        if ((includeDocument || highlight is not null) && stored.TryGetValue(ServerDocumentMapper.RawDocumentField, out IReadOnlyList<string>? rawDocuments) && rawDocuments.Count > 0)
        {
            using System.Text.Json.JsonDocument parsed = System.Text.Json.JsonDocument.Parse(rawDocuments[0]);
            if (highlight is not null)
                highlights = Highlight(highlight, parsed.RootElement);
            if (includeDocument)
                document = parsed.RootElement.Clone();
        }
        IReadOnlyList<object?> sortValues = lease.Searcher.CaptureSortValues(scoreDocument, sorts).Select(ToPublicSortValue).ToArray();
        return new SearchHit(documentId, scoreDocument.Score, document, highlights, sortValues);
    }

    private static List<SortField> BuildSorts(IReadOnlyList<SortDefinition>? definitions, CompiledIndexSchema schema)
    {
        List<SortField> sorts = [];
        if (definitions is null or { Count: 0 })
        {
            sorts.Add(SortField.Score);
            sorts.Add(SortField.String(ServerDocumentMapper.DocumentIdField));
            return sorts;
        }
        foreach (SortDefinition definition in definitions)
        {
            bool descending = definition.Direction == SortDirection.Descending;
            if (definition.Field is "_id") { sorts.Add(new SortField(SortFieldType.String, ServerDocumentMapper.DocumentIdField, descending)); continue; }
            if (!schema.Fields.TryGetValue(definition.Field, out CompiledFieldDefinition? field) || !field.Source.Indexed)
                throw new ArgumentException($"Field '{definition.Field}' is not available for sorting.");
            if (!field.DocValues)
                throw new ArgumentException($"Field '{definition.Field}' keeps no doc values and cannot be sorted.");
            sorts.Add(field.Source.Type switch
            {
                IndexFieldType.Int64 => SortField.Int64(definition.Field, descending),
                IndexFieldType.Double => SortField.Numeric(definition.Field, descending),
                IndexFieldType.DateTime => SortField.Int64(definition.Field, descending),
                IndexFieldType.Keyword or IndexFieldType.Boolean => SortField.String(definition.Field, descending),
                _ => throw new ArgumentException($"Field '{definition.Field}' cannot be sorted.")
            });
        }
        if (!sorts.Any(sort => sort.Type == SortFieldType.String && sort.FieldName == ServerDocumentMapper.DocumentIdField))
            sorts.Add(SortField.String(ServerDocumentMapper.DocumentIdField));
        return sorts;
    }

    private static IReadOnlyList<object?> CreateSearchAfter(
        SearcherLease lease,
        ScoreDoc scoreDocument,
        IReadOnlyList<SortField> sorts)
    {
        SearchAfterValue[] values = lease.Searcher.CaptureSortValues(scoreDocument, sorts);
        object?[] cursor = new object?[values.Length + 2];
        cursor[0] = 1;
        cursor[1] = SortIdentity(sorts);
        for (int i = 0; i < values.Length; i++)
            cursor[i + 2] = ToPublicSortValue(values[i]);
        return cursor;
    }

    private static bool TryDecodeSearchAfter(
        IReadOnlyList<object?> values,
        IReadOnlyList<SortField> sorts,
        out SearchAfterValue[] afterValues)
    {
        afterValues = [];
        if (!HasValidSearchAfterHeader(values, sorts))
            return false;

        var decoded = new SearchAfterValue[sorts.Count];
        for (int i = 0; i < sorts.Count; i++)
        {
            object? value = values[i + 2];
            SortField sort = sorts[i];
            switch (sort.Type)
            {
                case SortFieldType.Score:
                case SortFieldType.Numeric:
                    if (!TryConvertDouble(value, out double number)) return false;
                    decoded[i] = SearchAfterValue.FromNumeric(sort.Type, number);
                    break;
                case SortFieldType.DocId:
                case SortFieldType.Int64:
                    if (!TryConvertLong(value, out long integer)) return false;
                    decoded[i] = SearchAfterValue.FromInt64(sort.Type, integer);
                    break;
                case SortFieldType.String:
                    if (!TryConvertString(value, out string? text) || text is null) return false;
                    decoded[i] = SearchAfterValue.FromString(text);
                    break;
                default:
                    return false;
            }
        }

        afterValues = decoded;
        return true;
    }

    private static bool HasValidSearchAfterHeader(IReadOnlyList<object?> values, IReadOnlyList<SortField> sorts)
    {
        if (values.Count != sorts.Count + 2 || !TryConvertInt(values[0], out int version) || version != 1)
            return false;
        return TryConvertString(values[1], out string? shape) && string.Equals(shape, SortIdentity(sorts), StringComparison.Ordinal);
    }

    private static string SortIdentity(IReadOnlyList<SortField> sorts)
    {
        var builder = new StringBuilder();
        foreach (SortField sort in sorts)
        {
            builder.Append((int)sort.Type)
                .Append(':')
                .Append(sort.Descending ? '1' : '0')
                .Append(':')
                .Append((int)sort.Selector)
                .Append(':')
                .Append(sort.FieldName.Length)
                .Append(':')
                .Append(sort.FieldName)
                .Append(';');
        }
        return builder.ToString();
    }

    private static object ToPublicSortValue(SearchAfterValue value) => value.Type switch
    {
        SortFieldType.Score or SortFieldType.Numeric => value.NumericValue,
        SortFieldType.DocId or SortFieldType.Int64 => value.Int64Value,
        SortFieldType.String => value.StringValue!,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value.Type, "The sort value type is not supported.")
    };

    private static bool TryConvertInt(object? value, out int result)
    {
        switch (value)
        {
            case int integer:
                result = integer;
                return true;
            case long value64 when value64 is >= int.MinValue and <= int.MaxValue:
                result = (int)value64;
                return true;
            case System.Text.Json.JsonElement json when json.ValueKind == System.Text.Json.JsonValueKind.Number && json.TryGetInt32(out result):
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static bool TryConvertLong(object? value, out long result)
    {
        switch (value)
        {
            case long integer:
                result = integer;
                return true;
            case int value32:
                result = value32;
                return true;
            case System.Text.Json.JsonElement json when json.ValueKind == System.Text.Json.JsonValueKind.Number && json.TryGetInt64(out result):
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static bool TryConvertDouble(object? value, out double result)
    {
        switch (value)
        {
            case double number when double.IsFinite(number):
                result = number;
                return true;
            case float single when float.IsFinite(single):
                result = single;
                return true;
            case decimal decimalValue:
                result = (double)decimalValue;
                return double.IsFinite(result);
            case System.Text.Json.JsonElement json when json.ValueKind == System.Text.Json.JsonValueKind.Number && json.TryGetDouble(out result):
                return double.IsFinite(result);
            default:
                result = 0;
                return false;
        }
    }

    private static bool TryConvertString(object? value, out string? result)
    {
        switch (value)
        {
            case string text:
                result = text;
                return true;
            case System.Text.Json.JsonElement json when json.ValueKind == System.Text.Json.JsonValueKind.String:
                result = json.GetString();
                return true;
            default:
                result = null;
                return false;
        }
    }

    private static ExplainResponse ToExplainResponse(Explanation explanation) => new(explanation.Score > 0f, explanation.Score, explanation.Description, explanation.Details.Select(ToExplainResponse).ToArray());

}
