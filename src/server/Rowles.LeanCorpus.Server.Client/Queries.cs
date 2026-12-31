using System.Globalization;
using Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Client;

/// <summary>Builds typed <see cref="Query"/> messages.</summary>
public static class Queries
{
    /// <summary>Parses query-string syntax, for example <c>title:search AND year:2026</c>.</summary>
    public static Query QueryString(string text, string? defaultField = null)
    {
        QueryStringQuery query = new() { Text = text };
        if (defaultField is not null)
            query.DefaultField = defaultField;
        return new Query { QueryString = query };
    }

    /// <summary>Matches an exact indexed term.</summary>
    public static Query Term(string field, string value) => new() { Term = new TermQuery { Field = field, Value = value } };

    /// <summary>Matches terms starting with <paramref name="prefix"/>.</summary>
    public static Query Prefix(string field, string prefix) => new() { Prefix = new PrefixQuery { Field = field, Prefix = prefix } };

    /// <summary>Matches a wildcard pattern (<c>*</c> and <c>?</c>).</summary>
    public static Query Wildcard(string field, string pattern) => new() { Wildcard = new WildcardQuery { Field = field, Pattern = pattern } };

    /// <summary>Matches a regular expression.</summary>
    public static Query Regexp(string field, string pattern) => new() { Regexp = new RegexpQuery { Field = field, Pattern = pattern } };

    /// <summary>Matches terms in sequence, with up to <paramref name="slop"/> positions between them.</summary>
    public static Query Phrase(string field, IEnumerable<string> terms, int slop = 0)
    {
        PhraseQuery query = new() { Field = field, Slop = slop };
        query.Terms.AddRange(terms);
        return new Query { Phrase = query };
    }

    /// <summary>Combines clauses.</summary>
    public static Query Boolean(IEnumerable<Query>? must = null, IEnumerable<Query>? should = null, IEnumerable<Query>? mustNot = null, int? minimumShouldMatch = null)
    {
        BooleanQuery query = new();
        if (must is not null) query.Must.AddRange(must);
        if (should is not null) query.Should.AddRange(should);
        if (mustNot is not null) query.MustNot.AddRange(mustNot);
        if (minimumShouldMatch is { } minimum) query.MinimumShouldMatch = minimum;
        return new Query { Boolean = query };
    }

    /// <summary>Finds the nearest vectors, optionally restricted by a filter query.</summary>
    public static Query Vector(string field, IEnumerable<float> vector, int candidateCount, Query? filter = null)
    {
        VectorQuery query = new() { Field = field, CandidateCount = candidateCount, Filter = filter };
        query.Vector.AddRange(vector);
        return new Query { Vector = query };
    }

    /// <summary>Matches every document.</summary>
    public static Query MatchAll() => new() { MatchAll = new MatchAllQuery() };

    /// <summary>Matches no documents.</summary>
    public static Query MatchNone() => new() { MatchNone = new MatchNoneQuery() };

    /// <summary>Analyses <paramref name="text"/> with the field's analyser and matches the resulting terms.</summary>
    public static Query Match(string field, string text, MatchOperator matchOperator = MatchOperator.Or, int? minimumShouldMatch = null, int fuzziness = 0)
    {
        MatchQuery query = new() { Field = field, Text = text, Operator = matchOperator, Fuzziness = fuzziness };
        if (minimumShouldMatch is { } minimum) query.MinimumShouldMatch = minimum;
        return new Query { Match = query };
    }

    /// <summary>Matches analysed text against several text fields.</summary>
    public static Query MultiMatch(IEnumerable<string> fields, string text, MultiMatchType type = MultiMatchType.BestFields, MatchOperator matchOperator = MatchOperator.Or, float tieBreaker = 0f)
    {
        MultiMatchQuery query = new() { Text = text, Type = type, Operator = matchOperator, TieBreaker = tieBreaker };
        query.Fields.AddRange(fields);
        return new Query { MultiMatch = query };
    }

    /// <summary>Matches values between two bounds, interpreted by the field's type; a <see langword="null"/> bound is open.</summary>
    public static Query Range(string field, string? from = null, string? to = null, bool includeFrom = true, bool includeTo = true)
    {
        RangeQuery query = new() { Field = field, IncludeFrom = includeFrom, IncludeTo = includeTo };
        if (from is not null) query.From = from;
        if (to is not null) query.To = to;
        return new Query { Range = query };
    }

    /// <summary>Matches Int64 values between two bounds; a <see langword="null"/> bound is open.</summary>
    public static Query Range(string field, long? from, long? to, bool includeFrom = true, bool includeTo = true) =>
        Range(field, from?.ToString(CultureInfo.InvariantCulture), to?.ToString(CultureInfo.InvariantCulture), includeFrom, includeTo);

    /// <summary>Matches Double values between two bounds; a <see langword="null"/> bound is open.</summary>
    public static Query Range(string field, double? from, double? to, bool includeFrom = true, bool includeTo = true) =>
        Range(field, from?.ToString("R", CultureInfo.InvariantCulture), to?.ToString("R", CultureInfo.InvariantCulture), includeFrom, includeTo);

    /// <summary>Matches DateTime values between two instants; a <see langword="null"/> bound is open.</summary>
    public static Query Range(string field, DateTimeOffset? from, DateTimeOffset? to, bool includeFrom = true, bool includeTo = true) =>
        Range(field, from?.ToString("O", CultureInfo.InvariantCulture), to?.ToString("O", CultureInfo.InvariantCulture), includeFrom, includeTo);

    /// <summary>Matches documents whose field holds any of the given exact values.</summary>
    public static Query Terms(string field, IEnumerable<string> values)
    {
        TermsQuery query = new() { Field = field };
        query.Values.AddRange(values);
        return new Query { Terms = query };
    }

    /// <summary>Matches documents that have a value in <paramref name="field"/>.</summary>
    public static Query Exists(string field) => new() { Exists = new ExistsQuery { Field = field } };

    /// <summary>
    /// Matches terms within <paramref name="maxEdits"/> edits of <paramref name="value"/>. Without a number of edits, the length
    /// of the value decides.
    /// </summary>
    public static Query Fuzzy(string field, string value, int? maxEdits = null)
    {
        FuzzyQuery query = new() { Field = field, Value = value };
        if (maxEdits is int edits)
            query.MaxEdits = edits;
        return new Query { Fuzzy = query };
    }

    /// <summary>Scores each document by its best-matching clause, plus a tie-breaker share of the others.</summary>
    public static Query DisMax(IEnumerable<Query> queries, float tieBreaker = 0f)
    {
        DisMaxQuery query = new() { TieBreaker = tieBreaker };
        query.Queries.AddRange(queries);
        return new Query { DisMax = query };
    }

    /// <summary>Matches what <paramref name="filter"/> matches, with one constant score.</summary>
    public static Query ConstantScore(Query filter, float score = 1f) =>
        new() { ConstantScore = new ConstantScoreQuery { Filter = filter, Score = score } };

    /// <summary>Rescores the matches of <paramref name="query"/> with a numeric field value.</summary>
    public static Query FunctionScore(Query query, string field, FunctionScoreMode mode = FunctionScoreMode.Multiply) =>
        new() { FunctionScore = new FunctionScoreQuery { Query = query, Field = field, Mode = mode } };

    /// <summary>Finds documents similar to <paramref name="documentId"/>; must be the top-level query.</summary>
    public static Query MoreLikeThis(string documentId, IEnumerable<string> fields, int maxQueryTerms = 25, int minTermFrequency = 1, int minDocumentFrequency = 1, int minWordLength = 3)
    {
        MoreLikeThisQuery query = new()
        {
            DocumentId = documentId,
            MaxQueryTerms = maxQueryTerms,
            MinTermFrequency = minTermFrequency,
            MinDocumentFrequency = minDocumentFrequency,
            MinWordLength = minWordLength,
        };
        query.Fields.AddRange(fields);
        return new Query { MoreLikeThis = query };
    }

    /// <summary>Fuses the rankings of several queries with reciprocal rank fusion; must be the top-level query.</summary>
    public static Query Hybrid(IEnumerable<Query> queries, int rankConstant = 60)
    {
        HybridQuery query = new() { RankConstant = rankConstant };
        query.Queries.AddRange(queries);
        return new Query { Hybrid = query };
    }

    /// <summary>Matches geo-point values within <paramref name="distanceMetres"/> of a centre point.</summary>
    public static Query GeoDistance(string field, double latitude, double longitude, double distanceMetres) =>
        new() { GeoDistance = new GeoDistanceQuery { Field = field, Latitude = latitude, Longitude = longitude, DistanceMetres = distanceMetres } };

    /// <summary>Matches geo-point values inside a latitude and longitude box.</summary>
    public static Query GeoBoundingBox(string field, double top, double left, double bottom, double right) =>
        new() { GeoBoundingBox = new GeoBoundingBoxQuery { Field = field, Top = top, Left = left, Bottom = bottom, Right = right } };

    /// <summary>Matches geo-shape values by their relation to a GeoJSON geometry, for example <c>{"type":"Point","coordinates":[lon,lat]}</c>.</summary>
    public static Query GeoShape(string field, string geoJson, GeoShapeRelation relation = GeoShapeRelation.Intersects) =>
        new() { GeoShape = new GeoShapeQuery { Field = field, ShapeJson = Google.Protobuf.ByteString.CopyFromUtf8(geoJson), Relation = relation } };

    /// <summary>Matches positional interval rules over one text field.</summary>
    public static Query Intervals(string field, IntervalsRule rule) =>
        new() { Intervals = new IntervalsQuery { Field = field, Rule = rule } };
}
