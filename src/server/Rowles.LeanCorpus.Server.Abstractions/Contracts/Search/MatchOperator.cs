using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Combines the analysed terms of a match query.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MatchOperator>))]
public enum MatchOperator
{
    /// <summary>A document matches when any term matches.</summary>
    Or,

    /// <summary>A document matches only when every term matches.</summary>
    And,
}
