using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;
using OperationStatus = Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations.OperationStatus;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc;

/// <summary>Maps between the typed version-one protobuf contract and the transport-neutral Abstractions contracts.</summary>
internal static class GrpcContractMapper
{
    internal const string FailureCodeTrailer = "leancorpus-failure-code";
    internal const string RetryableTrailer = "leancorpus-retryable";
    internal const string RequestIdTrailer = "leancorpus-request-id";

    #region Failures

    /// <summary>Returns the value of a successful result, or throws the failure as a gRPC status with trailers.</summary>
    internal static T Unwrap<T>(ServiceResult<T> result)
    {
        if (result.Failure is { } failure)
            throw ToRpcException(failure, result.Metadata.RequestId);
        return result.Value!;
    }

    internal static RpcException ToRpcException(ApiFailure failure, string? requestId)
    {
        Metadata trailers = new()
        {
            { FailureCodeTrailer, failure.Code },
            { RetryableTrailer, failure.Retryable ? "true" : "false" },
        };
        if (!string.IsNullOrEmpty(requestId))
            trailers.Add(RequestIdTrailer, requestId);
        return new RpcException(new Status(StatusFor(failure.Code), failure.Message), trailers);
    }

    /// <summary>Maps contract failure codes to gRPC status codes, mirroring the REST status mapping.</summary>
    internal static StatusCode StatusFor(string code) => code switch
    {
        "index_not_found" or "document_not_found" or "search_session_not_found" or "operation_not_found" or "backup_not_found" or "alias_not_found" => StatusCode.NotFound,
        "index_exists" or "backup_exists" => StatusCode.AlreadyExists,
        "schema_incompatible" or "alias_conflict" => StatusCode.FailedPrecondition,
        "idempotency_conflict" or "scan_expired" or "write_conflict" => StatusCode.Aborted,
        "unauthenticated" => StatusCode.Unauthenticated,
        "forbidden" or "inspection_denied" or "feature_unavailable" => StatusCode.PermissionDenied,
        "route_unavailable" or "consistency_unavailable" or "consistency_wait_cancelled" or "server_stopping" or "inspection_unavailable" => StatusCode.Unavailable,
        "consistency_wait_timeout" => StatusCode.DeadlineExceeded,
        "document_too_large" or "scan_limit_reached" or "search_session_limit_reached" or "operation_queue_full" => StatusCode.ResourceExhausted,
        "confirmation_required" or "write_token_required" => StatusCode.FailedPrecondition,
        "unsupported_query" or "unsupported_search" or "unsupported_facet" or "explain_not_supported"
            or "inspection_not_supported" or "durability_not_supported" or "scan_not_supported" => StatusCode.Unimplemented,
        _ when code.StartsWith("invalid_", StringComparison.Ordinal) => StatusCode.InvalidArgument,
        "unknown_field" or "multi_value_not_allowed" or "schema_validation" or "query_too_complex" or "aggregation_too_large" or "inspection_window_exceeded" or "delete_by_query_too_large" => StatusCode.InvalidArgument,
        _ => StatusCode.Internal,
    };

    internal static RpcException InvalidArgument(string message) =>
        ToRpcException(new ApiFailure("invalid_request", message), null);

    internal static V1.ContractFailure? ToGrpc(ApiFailure? failure)
    {
        if (failure is null)
            return null;
        V1.ContractFailure mapped = new() { Code = failure.Code, Message = failure.Message, Retryable = failure.Retryable };
        if (failure.Details is not null)
        {
            foreach ((string key, string value) in failure.Details)
                mapped.Details[key] = value;
        }
        return mapped;
    }

    #region Operations

    internal static V1.OperationStatus ToGrpc(OperationStatus status)
    {
        V1.OperationStatus mapped = new()
        {
            OperationId = status.OperationId,
            Type = (V1.OperationType)(int)status.Type,
            Target = status.Target,
            Actor = status.Actor,
            State = (V1.OperationState)(int)status.State,
            CreatedUtc = status.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
            ResultJson = status.Result is { } result ? ByteString.CopyFromUtf8(result.GetRawText()) : ByteString.Empty,
            Failure = ToGrpc(status.Failure),
        };
        if (status.StartedUtc is { } started)
            mapped.StartedUtc = started.ToString("O", CultureInfo.InvariantCulture);
        if (status.CompletedUtc is { } completed)
            mapped.CompletedUtc = completed.ToString("O", CultureInfo.InvariantCulture);
        if (status.Progress is { } progress)
        {
            mapped.Progress = new V1.OperationProgress { Completed = progress.Completed };
            if (progress.Total is { } total)
                mapped.Progress.Total = total;
            if (progress.Stage is { } stage)
                mapped.Progress.Stage = stage;
        }
        return mapped;
    }

    internal static V1.BackupSummary ToGrpc(BackupSummary backup)
    {
        V1.BackupSummary mapped = new()
        {
            Name = backup.Name,
            IndexName = backup.IndexName,
            CommitGeneration = backup.CommitGeneration,
            CreatedUtc = backup.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
            FileCount = backup.FileCount,
        };
        if (backup.ParentBackupName is { } parent)
            mapped.ParentBackupName = parent;
        return mapped;
    }

    #endregion

    #region Document reads and delete by query

    internal static V1.FoundDocument ToGrpc(DocumentResponse document) => new()
    {
        DocumentId = document.DocumentId,
        Found = document.Found,
        DocumentJson = document.Document is { } json ? ByteString.CopyFromUtf8(json.GetRawText()) : ByteString.Empty,
    };

    internal static V1.MultiGetResponse ToGrpc(ResponseMetadata metadata, MultiGetResponse response)
    {
        V1.MultiGetResponse mapped = new() { Metadata = ToGrpc(metadata) };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        mapped.Documents.AddRange(response.Documents.Select(ToGrpc));
        return mapped;
    }

    internal static DeleteByQueryRequest ToContract(V1.DeleteByQueryRequest request) =>
        new(ToContract(request.Query), request.Refresh, ToContract(request.Durability));

    internal static V1.DeleteByQueryResponse ToGrpc(ResponseMetadata metadata, DeleteByQueryResponse response)
    {
        V1.DeleteByQueryResponse mapped = new() { Metadata = ToGrpc(metadata), Deleted = response.Deleted, Acknowledged = response.Acknowledged, WriteToken = ToGrpc(response.WriteToken) };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        return mapped;
    }

    #endregion

    #region Analysis and typed inspection

    internal static AnalyseRequest ToContract(V1.AnalyseRequest request) => new(
        request.Text,
        request.HasField ? request.Field : null,
        request.HasAnalyser ? request.Analyser : null,
        request.Definition is { } definition ? new AnalysisDefinition(definition.Tokeniser, definition.CharacterFilters.ToArray(), definition.TokenFilters.ToArray()) : null,
        request.IncludeStages);

    internal static V1.AnalyseResponse ToGrpc(ResponseMetadata metadata, AnalyseResponse response)
    {
        V1.AnalyseResponse mapped = new() { Metadata = ToGrpc(metadata), Analyser = response.Analyser, IsTruncated = response.IsTruncated };
        mapped.Tokens.AddRange(response.Tokens.Select(ToGrpc));
        foreach (AnalysisStage stage in response.Stages ?? [])
        {
            V1.AnalysisStage item = new() { Name = stage.Name };
            item.Tokens.AddRange(stage.Tokens.Select(ToGrpc));
            mapped.Stages.Add(item);
        }
        return mapped;
    }

    private static V1.AnalysedTerm ToGrpc(AnalysedTerm term) => new()
    {
        Term = term.Term,
        Position = term.Position,
        StartOffset = term.StartOffset,
        EndOffset = term.EndOffset,
        Type = term.Type,
        PositionLength = term.PositionLength,
    };

    internal static TermsInspectionRequest ToContract(V1.TermsInspectionRequest request) =>
        new(request.Field, request.HasPrefix ? request.Prefix : null, request.HasAfter ? request.After : null, request.Limit == 0 ? 100 : request.Limit);

    internal static V1.TermsInspectionResponse ToGrpc(ResponseMetadata metadata, TermsInspectionResponse response)
    {
        V1.TermsInspectionResponse mapped = new() { Metadata = ToGrpc(metadata), Field = response.Field };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        if (response.NextAfter is { } next)
            mapped.NextAfter = next;
        mapped.Terms.AddRange(response.Terms.Select(term => new V1.InspectedTerm { Term = term.Term, DocumentFrequency = term.DocumentFrequency, TotalTermFrequency = term.TotalTermFrequency }));
        return mapped;
    }

    internal static PostingsInspectionRequest ToContract(V1.PostingsInspectionRequest request) =>
        new(request.Field, request.Term, request.HasAfterDocument ? request.AfterDocument : null, request.Limit == 0 ? 100 : request.Limit, !request.ExcludePositions);

    internal static V1.PostingsInspectionResponse ToGrpc(ResponseMetadata metadata, PostingsInspectionResponse response)
    {
        V1.PostingsInspectionResponse mapped = new() { Metadata = ToGrpc(metadata), Field = response.Field, Term = response.Term };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        if (response.NextAfterDocument is { } next)
            mapped.NextAfterDocument = next;
        foreach (InspectedPosting posting in response.Postings)
        {
            V1.InspectedPosting item = new() { InternalDocumentId = posting.InternalDocumentId, SegmentId = posting.SegmentId, Frequency = posting.Frequency };
            if (posting.DocumentId is { } documentId)
                item.DocumentId = documentId;
            item.Positions.AddRange(posting.Positions ?? []);
            mapped.Postings.Add(item);
        }
        return mapped;
    }

    internal static V1.DocumentInspectionResponse ToGrpc(ResponseMetadata metadata, DocumentInspectionResponse response)
    {
        V1.DocumentInspectionResponse mapped = new()
        {
            Metadata = ToGrpc(metadata),
            DocumentId = response.DocumentId,
            InternalDocumentId = response.InternalDocumentId,
            SegmentId = response.SegmentId,
            IsTruncated = response.IsTruncated,
        };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        foreach ((string field, IReadOnlyList<string> values) in response.StoredFields)
        {
            V1.InspectedValues item = new();
            item.Values.AddRange(values);
            mapped.StoredFields[field] = item;
        }
        foreach (InspectedDocValue value in response.DocValues)
        {
            V1.InspectedDocValue item = new() { Field = value.Field, Kind = value.Kind };
            item.Values.AddRange(value.Values);
            mapped.DocValues.Add(item);
        }
        foreach ((string field, int dimension) in response.VectorDimensions)
            mapped.VectorDimensions[field] = dimension;
        return mapped;
    }

    internal static V1.CommitInspectionResponse ToGrpc(ResponseMetadata metadata, CommitInspectionResponse response)
    {
        V1.CommitInspectionResponse mapped = new()
        {
            Metadata = ToGrpc(metadata),
            DocumentCount = response.DocumentCount,
            LiveDocumentCount = response.LiveDocumentCount,
            DeletedDocumentCount = response.DeletedDocumentCount,
            FileCount = response.FileCount,
            TotalSizeBytes = response.TotalSizeBytes,
            HasUnsupportedFutureFormat = response.HasUnsupportedFutureFormat,
            HasOutdatedCodec = response.HasOutdatedCodec,
            HasUnknownFormat = response.HasUnknownFormat,
            OrphanFileCount = response.OrphanFileCount,
        };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        if (response.ContentToken is { } token)
            mapped.ContentToken = token;
        foreach (InspectedSegment segment in response.Segments)
        {
            V1.InspectedSegment item = new() { SegmentId = segment.SegmentId, SizeBytes = segment.SizeBytes };
            if (segment.DocumentCount is { } documents)
                item.DocumentCount = documents;
            if (segment.LiveDocumentCount is { } live)
                item.LiveDocumentCount = live;
            if (segment.CommitGeneration is { } segmentGeneration)
                item.CommitGeneration = segmentGeneration;
            if (segment.DeleteGeneration is { } deleteGeneration)
                item.DeleteGeneration = deleteGeneration;
            if (segment.IsCompound is { } compound)
                item.IsCompound = compound;
            foreach (InspectedFile file in segment.Files)
            {
                V1.InspectedFile mappedFile = new() { FileName = file.FileName, CodecName = file.CodecName };
                if (file.FormatVersion is { } version)
                    mappedFile.FormatVersion = version;
                if (file.CurrentFormatVersion is { } current)
                    mappedFile.CurrentFormatVersion = current;
                item.Files.Add(mappedFile);
            }
            item.Warnings.AddRange(segment.Warnings);
            mapped.Segments.Add(item);
        }
        foreach (InspectedIssue issue in response.Issues)
        {
            V1.InspectedIssue item = new() { Severity = issue.Severity, Code = issue.Code, Message = issue.Message };
            if (issue.FileName is { } fileName)
                item.FileName = fileName;
            mapped.Issues.Add(item);
        }
        return mapped;
    }

    internal static V1.FieldStatisticsResponse ToGrpc(ResponseMetadata metadata, FieldStatisticsResponse response)
    {
        V1.FieldStatisticsResponse mapped = new() { Metadata = ToGrpc(metadata) };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        foreach (InspectedField field in response.Fields)
        {
            V1.InspectedField item = new()
            {
                Name = field.Name,
                Indexed = field.Indexed,
                Stored = field.Stored,
                HasDocValues = field.HasDocValues,
                HasTermVectors = field.HasTermVectors,
                DocumentCount = field.DocumentCount,
            };
            if (field.SchemaType is { } schemaType)
                item.SchemaType = schemaType;
            if (field.UniqueTermCount is { } unique)
                item.UniqueTermCount = unique;
            if (field.TotalTermFrequency is { } total)
                item.TotalTermFrequency = total;
            if (field.VectorDimension is { } dimension)
                item.VectorDimension = dimension;
            if (field.VectorQuantisation is { } quantisation)
                item.VectorQuantisation = quantisation;
            if (field.HasVectorGraph is { } graph)
                item.HasVectorGraph = graph;
            if (field.VectorGraphNodeCount is { } nodes)
                item.VectorGraphNodeCount = nodes;
            if (field.SpatialKind is { } spatial)
                item.SpatialKind = spatial;
            mapped.Fields.Add(item);
        }
        return mapped;
    }

    #endregion

    internal static V1.ResponseMetadata ToGrpc(ResponseMetadata metadata) => new()
    {
        RequestId = metadata.RequestId,
        ApiVersion = metadata.ApiVersion,
        GeneratedUtc = metadata.GeneratedUtc.ToString("O", CultureInfo.InvariantCulture),
    };

    #endregion

    #region Queries

    internal static QueryDefinition ToContract(V1.Query? query, string missingMessage = "A query is required.")
    {
        if (query is null)
            throw InvalidArgument(missingMessage);
        return query.KindCase switch
        {
            V1.Query.KindOneofCase.QueryString => new QueryStringDefinition(query.QueryString.Text, query.QueryString.HasDefaultField ? query.QueryString.DefaultField : null),
            V1.Query.KindOneofCase.Term => new TermQueryDefinition(query.Term.Field, query.Term.Value),
            V1.Query.KindOneofCase.Boolean => new BooleanQueryDefinition(
                Clauses(query.Boolean.Must),
                Clauses(query.Boolean.Should),
                Clauses(query.Boolean.MustNot),
                query.Boolean.HasMinimumShouldMatch ? query.Boolean.MinimumShouldMatch : null),
            V1.Query.KindOneofCase.Phrase => new PhraseQueryDefinition(query.Phrase.Field, query.Phrase.Terms.ToArray(), query.Phrase.Slop),
            V1.Query.KindOneofCase.Prefix => new PrefixQueryDefinition(query.Prefix.Field, query.Prefix.Prefix),
            V1.Query.KindOneofCase.Wildcard => new WildcardQueryDefinition(query.Wildcard.Field, query.Wildcard.Pattern),
            V1.Query.KindOneofCase.Regexp => new RegexpQueryDefinition(query.Regexp.Field, query.Regexp.Pattern),
            V1.Query.KindOneofCase.SpanNear => new SpanNearQueryDefinition(
                query.SpanNear.Clauses.Select(clause => ToContract(clause)).ToArray(), query.SpanNear.Slop, query.SpanNear.InOrder),
            V1.Query.KindOneofCase.Vector => new VectorQueryDefinition(
                query.Vector.Field,
                query.Vector.Vector.ToArray(),
                query.Vector.CandidateCount,
                query.Vector.Filter is null ? null : ToContract(query.Vector.Filter)),
            V1.Query.KindOneofCase.MatchAll => new MatchAllQueryDefinition(),
            V1.Query.KindOneofCase.MatchNone => new MatchNoneQueryDefinition(),
            V1.Query.KindOneofCase.Match => new MatchQueryDefinition(
                query.Match.Field,
                query.Match.Text,
                ToContract(query.Match.Operator),
                query.Match.HasMinimumShouldMatch ? query.Match.MinimumShouldMatch : null,
                query.Match.Fuzziness),
            V1.Query.KindOneofCase.MultiMatch => new MultiMatchQueryDefinition(
                query.MultiMatch.Fields.ToArray(),
                query.MultiMatch.Text,
                query.MultiMatch.Type == V1.MultiMatchType.CombinedFields ? MultiMatchType.CombinedFields : MultiMatchType.BestFields,
                ToContract(query.MultiMatch.Operator),
                query.MultiMatch.TieBreaker),
            V1.Query.KindOneofCase.Range => new RangeQueryDefinition(
                query.Range.Field,
                query.Range.HasFrom ? query.Range.From : null,
                query.Range.HasTo ? query.Range.To : null,
                !query.Range.HasIncludeFrom || query.Range.IncludeFrom,
                !query.Range.HasIncludeTo || query.Range.IncludeTo),
            V1.Query.KindOneofCase.Terms => new TermsQueryDefinition(query.Terms.Field, query.Terms.Values.ToArray()),
            V1.Query.KindOneofCase.Exists => new ExistsQueryDefinition(query.Exists.Field),
            V1.Query.KindOneofCase.Fuzzy => new FuzzyQueryDefinition(query.Fuzzy.Field, query.Fuzzy.Value, query.Fuzzy.HasMaxEdits ? query.Fuzzy.MaxEdits : 2),
            V1.Query.KindOneofCase.DisMax => new DisMaxQueryDefinition(query.DisMax.Queries.Select(clause => ToContract(clause)).ToArray(), query.DisMax.TieBreaker),
            V1.Query.KindOneofCase.ConstantScore => new ConstantScoreQueryDefinition(
                ToContract(query.ConstantScore.Filter, "A constant-score query requires a filter."),
                query.ConstantScore.HasScore ? query.ConstantScore.Score : 1f),
            V1.Query.KindOneofCase.FunctionScore => new FunctionScoreQueryDefinition(
                ToContract(query.FunctionScore.Query, "A function-score query requires a query."),
                query.FunctionScore.Field,
                query.FunctionScore.Mode switch
                {
                    V1.FunctionScoreMode.Multiply => FunctionScoreMode.Multiply,
                    V1.FunctionScoreMode.Replace => FunctionScoreMode.Replace,
                    V1.FunctionScoreMode.Sum => FunctionScoreMode.Sum,
                    V1.FunctionScoreMode.Max => FunctionScoreMode.Max,
                    _ => throw InvalidArgument($"'{query.FunctionScore.Mode}' is not a function score mode."),
                }),
            V1.Query.KindOneofCase.MoreLikeThis => new MoreLikeThisQueryDefinition(
                query.MoreLikeThis.DocumentId,
                query.MoreLikeThis.Fields.ToArray(),
                query.MoreLikeThis.HasMaxQueryTerms ? query.MoreLikeThis.MaxQueryTerms : 25,
                query.MoreLikeThis.HasMinTermFrequency ? query.MoreLikeThis.MinTermFrequency : 1,
                query.MoreLikeThis.HasMinDocumentFrequency ? query.MoreLikeThis.MinDocumentFrequency : 1,
                query.MoreLikeThis.HasMinWordLength ? query.MoreLikeThis.MinWordLength : 3),
            V1.Query.KindOneofCase.Hybrid => new HybridQueryDefinition(
                query.Hybrid.Queries.Select(clause => ToContract(clause)).ToArray(),
                query.Hybrid.HasRankConstant ? query.Hybrid.RankConstant : 60),
            V1.Query.KindOneofCase.Intervals => new IntervalsQueryDefinition(query.Intervals.Field, ToContract(query.Intervals.Rule)),
            V1.Query.KindOneofCase.GeoDistance => new GeoDistanceQueryDefinition(
                query.GeoDistance.Field, query.GeoDistance.Latitude, query.GeoDistance.Longitude, query.GeoDistance.DistanceMetres),
            V1.Query.KindOneofCase.GeoBoundingBox => new GeoBoundingBoxQueryDefinition(
                query.GeoBoundingBox.Field, query.GeoBoundingBox.Top, query.GeoBoundingBox.Left, query.GeoBoundingBox.Bottom, query.GeoBoundingBox.Right),
            V1.Query.KindOneofCase.GeoShape => new GeoShapeQueryDefinition(
                query.GeoShape.Field,
                ReadShape(query.GeoShape.ShapeJson),
                query.GeoShape.Relation switch
                {
                    V1.GeoShapeRelation.Intersects => GeoShapeRelation.Intersects,
                    V1.GeoShapeRelation.Within => GeoShapeRelation.Within,
                    V1.GeoShapeRelation.Contains => GeoShapeRelation.Contains,
                    V1.GeoShapeRelation.Disjoint => GeoShapeRelation.Disjoint,
                    _ => throw InvalidArgument($"'{query.GeoShape.Relation}' is not a shape relation."),
                }),
            _ => throw InvalidArgument(missingMessage),
        };

        static QueryDefinition[]? Clauses(IReadOnlyCollection<V1.Query> clauses) =>
            clauses.Count == 0 ? null : clauses.Select(clause => ToContract(clause)).ToArray();
    }

    private static JsonElement ReadShape(ByteString json)
    {
        if (json.IsEmpty)
            throw InvalidArgument("A geo-shape query requires shape_json.");
        try
        {
            using JsonDocument document = JsonDocument.Parse(json.Memory);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw InvalidArgument("shape_json is not valid JSON.");
        }
    }

    private static MatchOperator ToContract(V1.MatchOperator value) => value switch
    {
        V1.MatchOperator.Or => MatchOperator.Or,
        V1.MatchOperator.And => MatchOperator.And,
        _ => throw InvalidArgument($"'{value}' is not a match operator."),
    };

    private static IntervalsRule ToContract(V1.IntervalsRule? rule) => rule?.KindCase switch
    {
        V1.IntervalsRule.KindOneofCase.Match => new IntervalsMatchRule(
            rule.Match.Text,
            !rule.Match.HasOrdered || rule.Match.Ordered,
            rule.Match.HasMaxGaps ? rule.Match.MaxGaps : 0),
        V1.IntervalsRule.KindOneofCase.AnyOf => new IntervalsAnyOfRule(rule.AnyOf.Rules.Select(ToContract).ToArray()),
        V1.IntervalsRule.KindOneofCase.AllOf => new IntervalsAllOfRule(
            rule.AllOf.Rules.Select(ToContract).ToArray(),
            !rule.AllOf.HasOrdered || rule.AllOf.Ordered,
            rule.AllOf.HasMaxGaps ? rule.AllOf.MaxGaps : -1),
        _ => throw InvalidArgument("An intervals rule is required."),
    };

    internal static SortDefinition ToContract(V1.SortDefinition value) =>
        new(value.Field, value.Direction == V1.SortDirection.Ascending ? SortDirection.Ascending : SortDirection.Descending);

    internal static FacetDefinition ToContract(V1.FacetDefinition value) =>
        new(
            value.Name,
            value.Field,
            value.Kind switch
            {
                V1.FacetKind.Terms => FacetKind.Terms,
                V1.FacetKind.Range => FacetKind.Range,
                V1.FacetKind.DateHistogram => FacetKind.DateHistogram,
                _ => throw InvalidArgument($"'{value.Kind}' is not a valid facet kind."),
            },
            value.HasSize ? value.Size : null,
            value.Ranges.Select(range => new FacetRange(range.Key, range.HasFrom ? range.From : null, range.HasTo ? range.To : null)).ToArray(),
            value.HasInterval ? value.Interval : null);

    internal static AggregationDefinition ToContract(V1.AggregationDefinition value) =>
        new(value.Name, value.Field, ToContract(value.Kind), value.HasInterval ? value.Interval : null, value.Percentiles.Count == 0 ? null : value.Percentiles.ToArray());

    internal static AggregationKind ToContract(V1.AggregationKind kind) => kind switch
    {
        V1.AggregationKind.Stats => AggregationKind.Stats,
        V1.AggregationKind.Histogram => AggregationKind.Histogram,
        V1.AggregationKind.Cardinality => AggregationKind.Cardinality,
        V1.AggregationKind.Percentiles => AggregationKind.Percentiles,
        V1.AggregationKind.GeoBounds => AggregationKind.GeoBounds,
        V1.AggregationKind.GeoCentroid => AggregationKind.GeoCentroid,
        _ => throw InvalidArgument($"'{kind}' is not a valid aggregation kind."),
    };

    internal static V1.AggregationKind ToGrpc(AggregationKind kind) => kind switch
    {
        AggregationKind.Stats => V1.AggregationKind.Stats,
        AggregationKind.Histogram => V1.AggregationKind.Histogram,
        AggregationKind.Cardinality => V1.AggregationKind.Cardinality,
        AggregationKind.Percentiles => V1.AggregationKind.Percentiles,
        AggregationKind.GeoBounds => V1.AggregationKind.GeoBounds,
        _ => V1.AggregationKind.GeoCentroid,
    };

    internal static HighlightDefinition? ToContract(V1.HighlightDefinition? value)
    {
        if (value is null)
            return null;
        HighlightDefinition defaults = new();
        return new HighlightDefinition(
            value.Fields.Count == 0 ? null : value.Fields.ToArray(),
            value.HasPreTag ? value.PreTag : defaults.PreTag,
            value.HasPostTag ? value.PostTag : defaults.PostTag,
            value.HasFragmentLength ? value.FragmentLength : defaults.FragmentLength,
            value.HasFragmentCount ? value.FragmentCount : defaults.FragmentCount);
    }

    internal static RequestedConsistency ToContract(V1.ReadConsistency value) => value switch
    {
        V1.ReadConsistency.Local => RequestedConsistency.Local,
        V1.ReadConsistency.Primary => RequestedConsistency.Primary,
        V1.ReadConsistency.Replica => RequestedConsistency.Replica,
        V1.ReadConsistency.ReadYourWrites => RequestedConsistency.ReadYourWrites,
        _ => throw InvalidArgument($"'{value}' is not a valid read consistency."),
    };

    internal static WriteToken? ToContract(V1.WriteToken? token) => token is null
        ? null
        : new WriteToken(token.Version, token.IndexId, token.SequenceNumber, token.HasCommitGeneration ? token.CommitGeneration : null, token.HasContentToken ? token.ContentToken : null);

    internal static SearchRequest ToContract(V1.SearchRequest request) => new(
        ToContract(request.Query),
        request.HasSize ? request.Size : 10,
        ReadCursor(request.SearchAfterJson),
        request.Sort.Select(ToContract).ToArray(),
        request.Facets.Select(ToContract).ToArray(),
        ToContract(request.Consistency),
        !request.HasIncludeDocuments || request.IncludeDocuments,
        request.IncludeHighlights,
        ToContract(request.ReadToken),
        request.Aggregations.Count == 0 ? null : request.Aggregations.Select(ToContract).ToArray(),
        ToContract(request.Highlight),
        request.Collapse is null ? null : new CollapseDefinition(request.Collapse.Field),
        string.IsNullOrEmpty(request.SessionId) ? null : request.SessionId,
        request.Rescore is null ? null : new RescoreDefinition(
            ToContract(request.Rescore.Query),
            request.Rescore.WindowSize == 0 ? 50 : request.Rescore.WindowSize,
            request.Rescore.HasQueryWeight ? request.Rescore.QueryWeight : 1f,
            request.Rescore.HasRescoreQueryWeight ? request.Rescore.RescoreQueryWeight : 1f));

    internal static ScanRequest ToContract(V1.ScanRequest request) => new(
        ToContract(request.Query),
        request.BatchSize == 0 ? 500 : request.BatchSize,
        request.Sort.Count == 0 ? null : request.Sort.Select(ToContract).ToArray(),
        ReadCursor(request.SearchAfterJson),
        !request.HasIncludeDocuments || request.IncludeDocuments);

    #endregion

    #region Schema and settings

    internal static IndexSchema ToContract(V1.IndexSchema? schema)
    {
        if (schema is null)
            throw InvalidArgument("An index schema is required.");
        IndexFieldDefinition[] fields = schema.Fields.Select(field => new IndexFieldDefinition(
            field.Name,
            ToContract(field.Type),
            field.Indexed,
            field.Stored,
            field.MultiValued,
            field.HasAnalyser ? field.Analyser : null,
            field.HasVectorDimensions ? field.VectorDimensions : null,
            field.TermVectors,
            field.HasDateFormat ? field.DateFormat : null,
            ToContract(field.DateResolution),
            field.HasNormaliser ? field.Normaliser : null,
            field.HasDocValues ? field.DocValues : null,
            field.HasSimilarity ? field.Similarity : null)).ToArray();
        Dictionary<string, AnalysisDefinition> analysis = schema.Analysis.ToDictionary(
            pair => pair.Key,
            pair => new AnalysisDefinition(pair.Value.Tokeniser, pair.Value.CharacterFilters.ToArray(), pair.Value.TokenFilters.ToArray()),
            StringComparer.Ordinal);
        return new IndexSchema(fields, analysis);
    }

    internal static MutableIndexSettings ToContract(V1.IndexSettings? settings) => settings is null
        ? new MutableIndexSettings(null, null, null, null)
        : new MutableIndexSettings(
            settings.RefreshInterval?.ToTimeSpan(),
            settings.CommitInterval?.ToTimeSpan(),
            settings.HasDefaultField ? settings.DefaultField : null,
            settings.HasMaximumQueryClauses ? settings.MaximumQueryClauses : null);

    private static DateResolution ToContract(V1.DateResolution resolution) => resolution switch
    {
        V1.DateResolution.Milliseconds => DateResolution.Milliseconds,
        V1.DateResolution.Seconds => DateResolution.Seconds,
        V1.DateResolution.Minutes => DateResolution.Minutes,
        V1.DateResolution.Hours => DateResolution.Hours,
        V1.DateResolution.Days => DateResolution.Days,
        _ => throw InvalidArgument($"'{resolution}' is not a date resolution."),
    };

    private static V1.DateResolution ToGrpc(DateResolution resolution) => resolution switch
    {
        DateResolution.Seconds => V1.DateResolution.Seconds,
        DateResolution.Minutes => V1.DateResolution.Minutes,
        DateResolution.Hours => V1.DateResolution.Hours,
        DateResolution.Days => V1.DateResolution.Days,
        _ => V1.DateResolution.Milliseconds,
    };

    internal static V1.FieldCapabilities ToGrpc(IndexFieldCapabilities capabilities) => new()
    {
        Searchable = capabilities.Searchable,
        Retrievable = capabilities.Retrievable,
        Sortable = capabilities.Sortable,
        Aggregatable = capabilities.Aggregatable,
        Highlightable = capabilities.Highlightable,
        MoreLikeThis = capabilities.MoreLikeThis,
    };

    internal static V1.SchemaCompatibilityResponse ToGrpc(ResponseMetadata metadata, SchemaCompatibilityResponse value)
    {
        V1.SchemaCompatibilityResponse mapped = new()
        {
            Metadata = ToGrpc(metadata),
            IndexName = value.IndexName,
            Compatible = value.Compatible,
            CurrentSchemaHash = value.CurrentSchemaHash,
            ProposedSchemaHash = value.ProposedSchemaHash,
            Applied = value.Applied,
        };
        mapped.Changes.AddRange(value.Changes.Select(change => new V1.SchemaChange
        {
            Kind = change.Kind switch
            {
                SchemaChangeKind.FieldRemoved => V1.SchemaChangeKind.FieldRemoved,
                SchemaChangeKind.FieldChanged => V1.SchemaChangeKind.FieldChanged,
                SchemaChangeKind.AnalysisAdded => V1.SchemaChangeKind.AnalysisAdded,
                SchemaChangeKind.AnalysisRemoved => V1.SchemaChangeKind.AnalysisRemoved,
                SchemaChangeKind.AnalysisChanged => V1.SchemaChangeKind.AnalysisChanged,
                _ => V1.SchemaChangeKind.FieldAdded,
            },
            Name = change.Name,
            RequiresReindex = change.RequiresReindex,
            Description = change.Description,
        }));
        return mapped;
    }

    internal static V1.ServerCapabilitiesResponse ToGrpc(ResponseMetadata metadata, ServerCapabilities value)
    {
        V1.ServerCapabilitiesResponse mapped = new() { Metadata = ToGrpc(metadata) };
        mapped.FieldTypes.AddRange(value.FieldTypes.Select(ToGrpc));
        mapped.QueryKinds.AddRange(value.QueryKinds.Select(kind => kind.ToString()));
        mapped.FacetKinds.AddRange(value.FacetKinds.Select(kind => kind.ToString()));
        mapped.Analysers.AddRange(value.Analysers);
        mapped.Tokenisers.AddRange(value.Tokenisers);
        mapped.CharacterFilters.AddRange(value.CharacterFilters);
        mapped.TokenFilters.AddRange(value.TokenFilters);
        mapped.Normalisers.AddRange(value.Normalisers);
        mapped.Similarities.AddRange(value.Similarities);
        mapped.DateFormats.AddRange(value.DateFormats);
        foreach ((string name, long limit) in value.Limits)
            mapped.Limits.Add(name, limit);
        if (value.AggregationKinds is not null)
            mapped.AggregationKinds.AddRange(value.AggregationKinds.Select(kind => kind.ToString()));
        return mapped;
    }

    private static IndexFieldType ToContract(V1.FieldType type) => type switch
    {
        V1.FieldType.Text => IndexFieldType.Text,
        V1.FieldType.Keyword => IndexFieldType.Keyword,
        V1.FieldType.Int64 => IndexFieldType.Int64,
        V1.FieldType.Double => IndexFieldType.Double,
        V1.FieldType.Boolean => IndexFieldType.Boolean,
        V1.FieldType.DateTime => IndexFieldType.DateTime,
        V1.FieldType.Binary => IndexFieldType.Binary,
        V1.FieldType.Vector => IndexFieldType.Vector,
        V1.FieldType.GeoPoint => IndexFieldType.GeoPoint,
        V1.FieldType.GeoShape => IndexFieldType.GeoShape,
        V1.FieldType.Ip => IndexFieldType.Ip,
        _ => throw InvalidArgument($"'{type}' is not a valid field type."),
    };

    private static V1.FieldType ToGrpc(IndexFieldType type) => type switch
    {
        IndexFieldType.Text => V1.FieldType.Text,
        IndexFieldType.Keyword => V1.FieldType.Keyword,
        IndexFieldType.Int64 => V1.FieldType.Int64,
        IndexFieldType.Double => V1.FieldType.Double,
        IndexFieldType.Boolean => V1.FieldType.Boolean,
        IndexFieldType.DateTime => V1.FieldType.DateTime,
        IndexFieldType.Binary => V1.FieldType.Binary,
        IndexFieldType.Vector => V1.FieldType.Vector,
        IndexFieldType.GeoPoint => V1.FieldType.GeoPoint,
        IndexFieldType.GeoShape => V1.FieldType.GeoShape,
        IndexFieldType.Ip => V1.FieldType.Ip,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    internal static V1.IndexSchema ToGrpc(IndexSchema schema)
    {
        V1.IndexSchema mapped = new();
        foreach (IndexFieldDefinition field in schema.Fields)
        {
            V1.FieldDefinition definition = new()
            {
                Name = field.Name,
                Type = ToGrpc(field.Type),
                Indexed = field.Indexed,
                Stored = field.Stored,
                MultiValued = field.MultiValued,
                TermVectors = field.TermVectors,
                DateResolution = ToGrpc(field.DateResolution),
            };
            if (field.Analyser is not null) definition.Analyser = field.Analyser;
            if (field.DateFormat is not null) definition.DateFormat = field.DateFormat;
            if (field.Normaliser is not null) definition.Normaliser = field.Normaliser;
            if (field.DocValues is { } docValues) definition.DocValues = docValues;
            if (field.Similarity is not null) definition.Similarity = field.Similarity;
            if (field.VectorDimensions is { } dimensions) definition.VectorDimensions = dimensions;
            mapped.Fields.Add(definition);
        }
        foreach ((string name, AnalysisDefinition analysis) in schema.Analysis)
        {
            V1.AnalysisDefinition definition = new() { Tokeniser = analysis.Tokeniser };
            definition.CharacterFilters.AddRange(analysis.CharacterFilters);
            definition.TokenFilters.AddRange(analysis.TokenFilters);
            mapped.Analysis.Add(name, definition);
        }
        return mapped;
    }

    internal static V1.IndexSettings ToGrpc(MutableIndexSettings settings)
    {
        V1.IndexSettings mapped = new()
        {
            RefreshInterval = settings.RefreshInterval is { } refresh ? Duration.FromTimeSpan(refresh) : null,
            CommitInterval = settings.CommitInterval is { } commit ? Duration.FromTimeSpan(commit) : null,
        };
        if (settings.DefaultField is not null) mapped.DefaultField = settings.DefaultField;
        if (settings.MaximumQueryClauses is { } clauses) mapped.MaximumQueryClauses = clauses;
        return mapped;
    }

    #endregion

    #region Documents

    internal static DocumentOperationKind ToContract(V1.DocumentOperationKind kind) => kind switch
    {
        V1.DocumentOperationKind.DocumentOperationIndex => DocumentOperationKind.Index,
        V1.DocumentOperationKind.DocumentOperationUpdate => DocumentOperationKind.Update,
        V1.DocumentOperationKind.DocumentOperationDelete => DocumentOperationKind.Delete,
        _ => throw InvalidArgument($"'{kind}' is not a valid document operation."),
    };

    internal static RequestedWriteDurability ToContract(V1.WriteDurability durability) => durability switch
    {
        V1.WriteDurability.Memory => RequestedWriteDurability.Memory,
        V1.WriteDurability.LocalFsync => RequestedWriteDurability.LocalFsync,
        V1.WriteDurability.Quorum => RequestedWriteDurability.Quorum,
        V1.WriteDurability.Replicated => RequestedWriteDurability.Replicated,
        _ => throw InvalidArgument($"'{durability}' is not a valid write durability."),
    };

    internal static BulkDocumentsRequest ToContract(string indexName, IEnumerable<V1.DocumentOperation> operations, bool refresh, string idempotencyKey, V1.WriteDurability durability) => new(
        indexName,
        operations.Select(operation => new BulkDocumentOperation(
            ToContract(operation.Kind),
            operation.DocumentId,
            ReadDocument(operation.DocumentJson, operation.DocumentId),
            string.IsNullOrWhiteSpace(operation.IdempotencyKey) ? null : operation.IdempotencyKey)).ToArray(),
        refresh,
        string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey,
        ToContract(durability));

    private static JsonElement? ReadDocument(ByteString json, string documentId)
    {
        if (json.IsEmpty)
            return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json.Memory);
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw ToRpcException(new ApiFailure("invalid_document", $"Document '{documentId}' is not valid JSON: {exception.Message}"), null);
        }
    }

    internal static V1.DocumentResult ToGrpc(BulkDocumentResult item) => new()
    {
        DocumentId = item.DocumentId,
        Accepted = item.Accepted,
        Failure = ToGrpc(item.Failure),
    };

    internal static V1.WriteToken? ToGrpc(WriteToken? token)
    {
        if (token is null)
            return null;
        V1.WriteToken mapped = new() { Version = token.Version, IndexId = token.IndexId, SequenceNumber = token.SequenceNumber };
        if (token.CommitGeneration is { } generation) mapped.CommitGeneration = generation;
        if (token.ContentToken is { } content) mapped.ContentToken = content;
        return mapped;
    }

    #endregion

    #region JSON payloads

    internal static ByteString ToBytes(JsonElement? value) =>
        value is { } element ? ByteString.CopyFromUtf8(element.GetRawText()) : ByteString.Empty;

    /// <summary>Writes a cursor or sort-value list as JSON without reflection, so Int64 values stay exact.</summary>
    internal static ByteString WriteCursor(IReadOnlyList<object?>? values)
    {
        if (values is null)
            return ByteString.Empty;
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartArray();
            foreach (object? value in values)
            {
                switch (value)
                {
                    case null: writer.WriteNullValue(); break;
                    case string text: writer.WriteStringValue(text); break;
                    case bool flag: writer.WriteBooleanValue(flag); break;
                    case int number: writer.WriteNumberValue(number); break;
                    case long number: writer.WriteNumberValue(number); break;
                    case float number: writer.WriteNumberValue(number); break;
                    case double number: writer.WriteNumberValue(number); break;
                    case decimal number: writer.WriteNumberValue(number); break;
                    case JsonElement element: element.WriteTo(writer); break;
                    default: writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture)); break;
                }
            }
            writer.WriteEndArray();
        }
        return ByteString.CopyFrom(buffer.WrittenSpan);
    }

    /// <summary>Reads a cursor written by <see cref="WriteCursor"/> into the JSON element values the executor decodes.</summary>
    internal static IReadOnlyList<object?>? ReadCursor(ByteString json)
    {
        if (json.IsEmpty)
            return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json.Memory);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw ToRpcException(new ApiFailure("invalid_search_after", "Search-after must be a JSON array."), null);
            return document.RootElement.EnumerateArray()
                .Select(static element => element.ValueKind == JsonValueKind.Null ? null : (object?)element.Clone())
                .ToArray();
        }
        catch (JsonException exception)
        {
            throw ToRpcException(new ApiFailure("invalid_search_after", $"Search-after is not valid JSON: {exception.Message}"), null);
        }
    }

    #endregion

    #region Responses

    internal static V1.IndexSummary ToGrpc(IndexSummary value) => new()
    {
        IndexName = value.IndexName,
        IndexId = value.IndexId,
        SchemaHash = value.SchemaHash,
        DocumentCount = value.DocumentCount,
        CreatedUtc = value.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
    };

    internal static V1.SearchHit ToGrpc(SearchHit hit)
    {
        V1.SearchHit mapped = new()
        {
            DocumentId = hit.DocumentId,
            Score = hit.Score,
            DocumentJson = ToBytes(hit.Document),
            SortValuesJson = WriteCursor(hit.SortValues),
        };
        if (hit.Highlights is not null)
        {
            foreach ((string field, IReadOnlyList<string> fragments) in hit.Highlights)
            {
                V1.HighlightFragments value = new();
                value.Fragments.AddRange(fragments);
                mapped.Highlights.Add(field, value);
            }
        }
        return mapped;
    }

    internal static V1.AggregationResult ToGrpc(AggregationResult value)
    {
        V1.AggregationResult mapped = new() { Name = value.Name, Field = value.Field, Kind = ToGrpc(value.Kind), Count = value.Count };
        if (value.Min is { } min) mapped.Min = min;
        if (value.Max is { } max) mapped.Max = max;
        if (value.Sum is { } sum) mapped.Sum = sum;
        if (value.Average is { } average) mapped.Average = average;
        if (value.Cardinality is { } cardinality) mapped.Cardinality = cardinality;
        if (value.Buckets is not null)
            mapped.Buckets.AddRange(value.Buckets.Select(bucket => new V1.AggregationBucket { From = bucket.From, To = bucket.To, Count = bucket.Count }));
        if (value.Percentiles is not null)
            mapped.Percentiles.AddRange(value.Percentiles.Select(item => new V1.AggregationPercentile { Percentile = item.Percentile, Value = item.Value }));
        if (value.Bounds is { } bounds)
            mapped.Bounds = new V1.GeoBounds { Top = bounds.Top, Left = bounds.Left, Bottom = bounds.Bottom, Right = bounds.Right };
        if (value.Centroid is { } centroid)
            mapped.Centroid = new V1.GeoCoordinate { Latitude = centroid.Latitude, Longitude = centroid.Longitude };
        return mapped;
    }

    internal static V1.SearchSessionResponse ToGrpc(ResponseMetadata metadata, SearchSessionResponse value) => new()
    {
        Metadata = ToGrpc(metadata),
        SessionId = value.SessionId,
        IndexName = value.IndexName,
        CommitGeneration = value.CommitGeneration,
        ExpiresUtc = value.ExpiresUtc.ToString("O", CultureInfo.InvariantCulture),
    };

    internal static V1.SearchResponse ToGrpc(ResponseMetadata metadata, SearchResponse value)
    {
        V1.SearchResponse response = new()
        {
            Metadata = ToGrpc(metadata),
            TotalHits = value.TotalHits,
            TotalHitsRelation = value.TotalHitsRelation.ToString(),
            ScoringModel = value.ScoringModel.ToString(),
            ShardsTotal = value.Shards.Total,
            ShardsSuccessful = value.Shards.Successful,
            ShardsFailed = value.Shards.Failed,
            ShardsSkipped = value.Shards.Skipped,
            TookMilliseconds = value.Timing.TookMilliseconds,
            IsPartial = value.IsPartial,
            NextSearchAfterJson = WriteCursor(value.NextSearchAfter),
        };
        response.Hits.AddRange(value.Hits.Select(ToGrpc));
        if (value.Facets is not null)
        {
            response.Facets.AddRange(value.Facets.Select(facet =>
            {
                V1.FacetResult mapped = new() { Name = facet.Name, Completeness = facet.Completeness.ToString() };
                mapped.Buckets.AddRange(facet.Buckets.Select(bucket => new V1.FacetBucket { Key = bucket.Key, Count = bucket.Count }));
                return mapped;
            }));
        }
        if (value.Aggregations is not null)
            response.Aggregations.AddRange(value.Aggregations.Select(ToGrpc));
        return response;
    }

    internal static V1.ExplainNode ToGrpc(ExplainResponse value)
    {
        V1.ExplainNode result = new() { IsMatch = value.IsMatch, Description = value.Description };
        if (value.Score is float score)
            result.Score = score;
        if (value.Details is not null)
            result.Details.AddRange(value.Details.Select(ToGrpc));
        return result;
    }

    internal static V1.MaintenanceResponse ToGrpc(ResponseMetadata metadata, IndexMaintenanceResponse value) => new()
    {
        Metadata = ToGrpc(metadata),
        IndexName = value.IndexName,
        Operation = value.Operation,
        CommitGeneration = value.CommitGeneration,
        SegmentsBefore = value.SegmentsBefore,
        SegmentsAfter = value.SegmentsAfter,
        MergedSegments = value.MergedSegments,
        ElapsedMilliseconds = value.ElapsedMilliseconds,
    };

    internal static V1.InspectionResponse ToGrpc(ResponseMetadata metadata, InspectionResponse value)
    {
        V1.InspectionResponse response = new()
        {
            Metadata = ToGrpc(metadata),
            Resource = value.Resource.ToString(),
            DataJson = ByteString.CopyFrom(Encoding.UTF8.GetBytes(value.Data.GetRawText())),
            IsTruncated = value.IsTruncated,
        };
        if (value.MetadataEpoch is long epoch)
            response.MetadataEpoch = epoch;
        return response;
    }

    internal static V1.HealthResponse ToGrpc(ResponseMetadata metadata, HealthResponse value)
    {
        V1.HealthResponse response = new()
        {
            Metadata = ToGrpc(metadata),
            IsHealthy = value.IsHealthy,
            Status = value.Status,
            ObservedUtc = value.ObservedUtc.ToString("O", CultureInfo.InvariantCulture),
            Reason = value.Reason ?? string.Empty,
        };
        if (value.Indices is not null)
        {
            response.Indices.AddRange(value.Indices.Select(index => new V1.IndexHealthSummary
            {
                IndexName = index.IndexName,
                IndexId = index.IndexId,
                Mode = index.Mode,
                VisibleGeneration = index.VisibleGeneration,
                DurableGeneration = index.DurableGeneration,
                PendingOperations = index.PendingOperations,
                LastSuccessfulCommitUtc = index.LastSuccessfulCommitUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                LastCommitError = index.LastCommitError ?? string.Empty,
                ConsecutiveCommitFailures = index.ConsecutiveCommitFailures,
                ActiveSnapshotLeases = index.ActiveSnapshotLeases,
                IsInstalling = index.IsInstalling,
                IsUsable = index.IsUsable,
                IsDegraded = index.IsDegraded,
                LastInstallError = index.LastInstallError ?? string.Empty,
            }));
        }
        return response;
    }

    internal static V1.ReadinessResponse ToGrpc(ResponseMetadata metadata, ReadinessResponse value) => new()
    {
        Metadata = ToGrpc(metadata),
        IsReady = value.IsReady,
        Status = value.Status,
        ObservedUtc = value.ObservedUtc.ToString("O", CultureInfo.InvariantCulture),
        Reason = value.Reason ?? string.Empty,
    };

    #endregion
}
