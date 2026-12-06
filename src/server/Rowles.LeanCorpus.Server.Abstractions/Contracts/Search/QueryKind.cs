namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Identifies the supported transport-neutral query shape.</summary>
public enum QueryKind
{
    /// <summary>Parsed query string.</summary>
    QueryString,
    /// <summary>Exact term.</summary>
    Term,
    /// <summary>Boolean clauses.</summary>
    Boolean,
    /// <summary>Phrase terms.</summary>
    Phrase,
    /// <summary>Prefix.</summary>
    Prefix,
    /// <summary>Wildcard pattern.</summary>
    Wildcard,
    /// <summary>Regular expression.</summary>
    Regexp,
    /// <summary>Proximity clauses.</summary>
    SpanNear,
    /// <summary>Nearest-neighbour vector.</summary>
    Vector,

    /// <summary>Every document.</summary>
    MatchAll,

    /// <summary>No documents.</summary>
    MatchNone,

    /// <summary>Analysed text against one field.</summary>
    Match,

    /// <summary>Analysed text against several fields.</summary>
    MultiMatch,

    /// <summary>Typed range.</summary>
    Range,

    /// <summary>Any of a set of exact values.</summary>
    Terms,

    /// <summary>Field has a value.</summary>
    Exists,

    /// <summary>Terms within an edit distance.</summary>
    Fuzzy,

    /// <summary>Best of several clauses.</summary>
    DisMax,

    /// <summary>Constant score over a filter.</summary>
    ConstantScore,

    /// <summary>Score combined with a numeric field.</summary>
    FunctionScore,

    /// <summary>Documents similar to a document.</summary>
    MoreLikeThis,

    /// <summary>Reciprocal rank fusion of several queries.</summary>
    Hybrid,

    /// <summary>Positional interval rules.</summary>
    Intervals,

    /// <summary>Geo-point distance.</summary>
    GeoDistance,

    /// <summary>Geo-point bounding box.</summary>
    GeoBoundingBox,

    /// <summary>Geo-shape relation.</summary>
    GeoShape,
}
