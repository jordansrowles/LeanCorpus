using Rowles.LeanCorpus.Index.Format;
using Rowles.LeanCorpus.Index.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Core.Analysis;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Server.Core.Schema;

namespace Rowles.LeanCorpus.Server.Core.Services;

public sealed partial class LocalServerCore
{
    /// <summary>The most terms one term listing reads, matching the engine inspector's own limit.</summary>
    private const int TermsWindow = 100_000;

    #region Analysis

    /// <inheritdoc />
    public async ValueTask<ServiceResult<AnalyseResponse>> AnalyseAsync(string? indexName, AnalyseRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(indexName is null ? OperationKind.ReadCapabilities : OperationKind.ReadIndexMetadata, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (start.Failure is { } authenticationFailure)
            return Failure<AnalyseResponse>(start.Context, authenticationFailure);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Public, cancellationToken).ConfigureAwait(false) is { } failure)
            return Failure<AnalyseResponse>(start.Context, failure);
        CompiledIndexSchema? schema = null;
        if (indexName is not null)
        {
            if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
                return Failure<AnalyseResponse>(start.Context, new ApiFailure(IndexNotFound, IndexNotFoundMessage));
            schema = entry!.Runtime.Schema;
        }
        try
        {
            return Success(start.Context, ServerAnalysis.Analyse(request, schema, _options));
        }
        catch (LocalExecutionException exception)
        {
            return Failure<AnalyseResponse>(start.Context, exception.Failure);
        }
    }

    #endregion

    #region Typed inspection

    /// <inheritdoc />
    public async ValueTask<ServiceResult<TermsInspectionResponse>> InspectTermsAsync(string indexName, TermsInspectionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Inspect, indexName, null, null, cancellationToken).ConfigureAwait(false);
        (ApiFailure? refused, IndexRuntimeEntry? entry) = await AdmitInspectionAsync(start, indexName, InspectionResource.Terms, request.Limit, cancellationToken).ConfigureAwait(false);
        if (refused is not null)
            return Failure<TermsInspectionResponse>(start.Context, refused);
        if (InvertedField(entry!, request.Field) is { } fieldFailure)
            return Failure<TermsInspectionResponse>(start.Context, fieldFailure);
        return await InspectAsync(start, entry!, inspector =>
        {
            IReadOnlyList<IndexInspectionTerm> window = inspector.GetTerms(request.Field, string.IsNullOrEmpty(request.Prefix) ? null : request.Prefix, TermsWindow);
            int first = 0;
            if (request.After is { } after)
            {
                first = UpperBound(window, after);
                if (first == window.Count && window.Count == TermsWindow)
                    throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.InspectionWindowExceeded, $"Term listings read at most {TermsWindow} terms; add or lengthen a prefix to continue past '{after}'."));
            }
            InspectedTerm[] page = window.Skip(first).Take(request.Limit).Select(term => new InspectedTerm(term.Term, term.DocumentFrequency, term.TotalTermFrequency)).ToArray();
            bool more = first + page.Length < window.Count || window.Count == TermsWindow;
            return new TermsInspectionResponse(request.Field, inspector.Overview.CommitGeneration, page, more && page.Length > 0 ? page[^1].Term : null);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<PostingsInspectionResponse>> InspectPostingsAsync(string indexName, PostingsInspectionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Inspect, indexName, null, null, cancellationToken).ConfigureAwait(false);
        (ApiFailure? refused, IndexRuntimeEntry? entry) = await AdmitInspectionAsync(start, indexName, InspectionResource.Postings, request.Limit, cancellationToken).ConfigureAwait(false);
        if (refused is not null)
            return Failure<PostingsInspectionResponse>(start.Context, refused);
        if (InvertedField(entry!, request.Field) is { } fieldFailure)
            return Failure<PostingsInspectionResponse>(start.Context, fieldFailure);
        if (request.Term is null)
            return Failure<PostingsInspectionResponse>(start.Context, new ApiFailure(ApiFailureCodes.InvalidInspectionRequest, "A term is required."));
        return await InspectAsync(start, entry!, inspector =>
        {
            // Postings come back in document order, so read growing windows until the page past the cursor is full.
            int after = request.AfterDocument ?? -1;
            int take = request.Limit + 1;
            IReadOnlyList<IndexInspectionPosting> window;
            List<IndexInspectionPosting> beyond;
            while (true)
            {
                window = inspector.GetPostings(request.Field, request.Term, take);
                beyond = window.Where(posting => posting.DocumentId > after).ToList();
                if (beyond.Count > request.Limit || window.Count < take || take >= 1_000_000)
                    break;
                take = (int)Math.Min(1_000_000L, (long)take * 2);
            }
            InspectedPosting[] page = beyond.Take(request.Limit).Select(posting => new InspectedPosting(
                posting.DocumentId,
                ServerDocumentId(inspector, posting.DocumentId),
                posting.SegmentId,
                posting.Frequency,
                request.IncludePositions ? posting.Positions : null)).ToArray();
            int? next = beyond.Count > request.Limit ? page[^1].InternalDocumentId : null;
            return new PostingsInspectionResponse(request.Field, request.Term, inspector.Overview.CommitGeneration, page, next);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<DocumentInspectionResponse>> InspectDocumentAsync(string indexName, string documentId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        using OperationStart start = await BeginAsync(OperationKind.Inspect, indexName, null, null, cancellationToken).ConfigureAwait(false);
        (ApiFailure? refused, IndexRuntimeEntry? entry) = await AdmitInspectionAsync(start, indexName, InspectionResource.Documents, 1, cancellationToken).ConfigureAwait(false);
        if (refused is not null)
            return Failure<DocumentInspectionResponse>(start.Context, refused);
        return await InspectAsync(start, entry!, inspector =>
        {
            IReadOnlyList<IndexInspectionPosting> match = inspector.GetPostings(ServerDocumentMapper.DocumentIdField, documentId, 1);
            if (match.Count == 0)
                throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.DocumentNotFound, "The document is not in the latest commit."));
            IndexInspectionDocument document = inspector.GetDocument(match[0].DocumentId);
            int limit = _options.MaximumInspectionValueLength;
            bool truncated = false;
            string Bound(string value)
            {
                if (value.Length <= limit)
                    return value;
                truncated = true;
                return value[..limit];
            }
            Dictionary<string, IReadOnlyList<string>> stored = document.StoredFields.ToDictionary(
                pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value.Select(Bound).ToArray(), StringComparer.Ordinal);
            InspectedDocValue[] docValues = document.DocValues.Select(value => new InspectedDocValue(value.FieldName, value.Kind, value.Values.Select(Bound).ToArray())).ToArray();
            Dictionary<string, int> vectors = document.Vectors.ToDictionary(pair => pair.Key, pair => pair.Value.Count, StringComparer.Ordinal);
            return new DocumentInspectionResponse(documentId, document.DocumentId, document.SegmentId, inspector.Overview.CommitGeneration, stored, docValues, vectors, truncated);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<CommitInspectionResponse>> InspectCommitAsync(string indexName, CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.Inspect, indexName, null, null, cancellationToken).ConfigureAwait(false);
        (ApiFailure? refused, IndexRuntimeEntry? entry) = await AdmitInspectionAsync(start, indexName, InspectionResource.Segments, 1, cancellationToken).ConfigureAwait(false);
        if (refused is not null)
            return Failure<CommitInspectionResponse>(start.Context, refused);
        return await InspectAsync(start, entry!, inspector =>
        {
            IndexInspectionOverview overview = inspector.Overview;
            InspectedSegment[] segments = inspector.GetSegments().Select(segment => new InspectedSegment(
                segment.SegmentId,
                segment.DocumentCount,
                segment.LiveDocumentCount,
                segment.CommitGeneration,
                segment.DeleteGeneration,
                segment.TotalSizeBytes,
                segment.IsCompound,
                segment.Files.Select(file => new InspectedFile(file.FileName, file.CodecName, file.FormatVersion, file.CurrentFormatVersion)).ToArray(),
                segment.Warnings)).ToArray();
            IndexFormatInventory format = inspector.GetFormatInventory();
            InspectedIssue[] issues = format.Issues.Select(issue => new InspectedIssue(issue.Severity.ToString(), issue.Code, issue.Message, issue.FileName)).ToArray();
            return new CommitInspectionResponse(
                overview.CommitGeneration,
                overview.ContentToken,
                overview.DocumentCount,
                overview.LiveDocumentCount,
                overview.DeletedDocumentCount,
                overview.FileCount,
                overview.TotalSizeBytes,
                overview.HasUnsupportedFutureFormat,
                overview.HasOutdatedCodec,
                overview.HasUnknownFormat,
                overview.OrphanFileCount,
                segments,
                issues);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<FieldStatisticsResponse>> InspectFieldStatisticsAsync(string indexName, CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.Inspect, indexName, null, null, cancellationToken).ConfigureAwait(false);
        (ApiFailure? refused, IndexRuntimeEntry? entry) = await AdmitInspectionAsync(start, indexName, InspectionResource.Fields, 1, cancellationToken).ConfigureAwait(false);
        if (refused is not null)
            return Failure<FieldStatisticsResponse>(start.Context, refused);
        CompiledIndexSchema schema = entry!.Runtime.Schema;
        return await InspectAsync(start, entry, inspector =>
        {
            InspectedField[] fields = inspector.GetFields().Select(field => new InspectedField(
                field.Name,
                schema.Fields.TryGetValue(field.Name, out CompiledFieldDefinition? declared) ? declared.Source.Type.ToString() : null,
                field.Indexed,
                field.Stored,
                field.HasDocValues,
                field.HasTermVectors,
                field.DocumentCount,
                field.UniqueTermCount,
                field.TotalTermFrequency,
                field.VectorDimension,
                field.VectorQuantisation?.ToString(),
                field.HasVectorGraph ?? field.HasHnsw,
                field.VectorGraphNodeCount ?? field.HnswNodeCount,
                field.SpatialKind?.ToString())).ToArray();
            return new FieldStatisticsResponse(inspector.Overview.CommitGeneration, fields);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The checks every typed inspection shares: authentication, administrative access, the inspection policy and the limit.</summary>
    private async ValueTask<(ApiFailure? Failure, IndexRuntimeEntry? Entry)> AdmitInspectionAsync(OperationStart start, string indexName, InspectionResource resource, int limit, CancellationToken cancellationToken)
    {
        if (start.Failure is { } authenticationFailure)
            return (authenticationFailure, null);
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return (failure, null);
        if (limit < 1 || limit > _options.MaximumInspectionItems)
            return (new ApiFailure(ApiFailureCodes.InvalidInspectionLimit, "The inspection limit is outside the configured bounds."), null);
        InspectionDecision decision = await _ports.Inspection.EvaluateAsync(start.Context, new InspectionRequest(resource, limit), cancellationToken).ConfigureAwait(false);
        if (!decision.IsAllowed)
            return (new ApiFailure(ApiFailureCodes.InspectionDenied, decision.Reason ?? "The inspection request is not allowed."), null);
        if (limit > decision.MaximumLimit)
            return (new ApiFailure(ApiFailureCodes.InvalidInspectionLimit, "The inspection limit is above what the inspection policy allows."), null);
        return TryGetEntry(indexName, out IndexRuntimeEntry? entry)
            ? (null, entry)
            : (new ApiFailure(IndexNotFound, IndexNotFoundMessage), null);
    }

    /// <summary>Opens an inspector over the latest commit, runs <paramref name="read"/> and audits the read.</summary>
    private async ValueTask<ServiceResult<T>> InspectAsync<T>(OperationStart start, IndexRuntimeEntry entry, Func<IndexInspector, T> read, CancellationToken cancellationToken)
    {
        T value;
        try
        {
            using IndexInspector inspector = entry.Runtime.OpenInspector();
            value = read(inspector);
        }
        catch (LocalExecutionException exception)
        {
            return Failure<T>(start.Context, exception.Failure);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            return Failure<T>(start.Context, new ApiFailure(ApiFailureCodes.InspectionUnavailable, "The index changed or closed while it was being inspected. Retry.", true));
        }
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, value);
    }

    /// <summary>Terms and postings exist for indexed text, keyword and boolean fields and for the document identifier.</summary>
    private static ApiFailure? InvertedField(IndexRuntimeEntry entry, string? field)
    {
        if (field == ServerDocumentMapper.DocumentIdField)
            return null;
        return field is not null
            && entry.Runtime.Schema.Fields.TryGetValue(field, out CompiledFieldDefinition? definition)
            && definition.Source is { Indexed: true, Type: IndexFieldType.Text or IndexFieldType.Keyword or IndexFieldType.Boolean }
            ? null
            : new ApiFailure(ApiFailureCodes.InvalidInspectionField, $"Field '{field}' has no inspectable terms; use an indexed text, keyword or boolean field, or _id.");
    }

    /// <summary>The index of the first term after <paramref name="after"/> in an ordinally sorted list.</summary>
    private static int UpperBound(IReadOnlyList<IndexInspectionTerm> terms, string after)
    {
        int low = 0, high = terms.Count;
        while (low < high)
        {
            int middle = low + ((high - low) / 2);
            if (string.CompareOrdinal(terms[middle].Term, after) <= 0)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    private static string? ServerDocumentId(IndexInspector inspector, int documentNumber) =>
        inspector.GetDocument(documentNumber).StoredFields.TryGetValue(ServerDocumentMapper.DocumentIdField, out IReadOnlyList<string>? values) && values.Count > 0
            ? values[0]
            : null;

    #endregion
}
