using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Selects how a multi-field match scores its fields.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MultiMatchType>))]
public enum MultiMatchType
{
    /// <summary>Scores each field separately and keeps the best field, plus a tie-breaker share of the others.</summary>
    BestFields,

    /// <summary>Scores the fields as one combined field, so a term spread across fields is not over-counted.</summary>
    CombinedFields,
}
