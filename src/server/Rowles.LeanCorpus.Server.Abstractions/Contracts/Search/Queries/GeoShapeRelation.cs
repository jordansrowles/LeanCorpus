using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>How an indexed shape must relate to a query shape.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GeoShapeRelation>))]
public enum GeoShapeRelation
{
    /// <summary>The shapes share at least one point.</summary>
    Intersects,
    /// <summary>The indexed shape lies within the query shape.</summary>
    Within,
    /// <summary>The indexed shape contains the query shape.</summary>
    Contains,
    /// <summary>The shapes share no point.</summary>
    Disjoint,
}
