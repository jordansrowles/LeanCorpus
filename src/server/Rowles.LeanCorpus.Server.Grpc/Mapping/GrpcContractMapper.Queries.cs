using System.Buffers;
using System.Text.Json;
using Google.Protobuf;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc;

internal static partial class GrpcContractMapper
{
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
                query.MultiMatch.Type switch
                {
                    V1.MultiMatchType.BestFields => MultiMatchType.BestFields,
                    V1.MultiMatchType.CombinedFields => MultiMatchType.CombinedFields,
                    _ => throw InvalidArgument($"'{query.MultiMatch.Type}' is not a multi-match type."),
                },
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
            V1.Query.KindOneofCase.Fuzzy => new FuzzyQueryDefinition(query.Fuzzy.Field, query.Fuzzy.Value, query.Fuzzy.HasMaxEdits ? query.Fuzzy.MaxEdits : null),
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
        new(value.Field, value.Direction switch
        {
            V1.SortDirection.Descending => SortDirection.Descending,
            V1.SortDirection.Ascending => SortDirection.Ascending,
            _ => throw InvalidArgument($"'{value.Direction}' is not a sort direction."),
        });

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
}
