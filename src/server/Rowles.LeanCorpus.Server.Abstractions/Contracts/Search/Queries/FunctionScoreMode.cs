using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Combines a query score with a numeric field value.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FunctionScoreMode>))]
public enum FunctionScoreMode
{
    /// <summary>Multiplies the query score by the field value.</summary>
    Multiply,

    /// <summary>Uses the field value as the score.</summary>
    Replace,

    /// <summary>Adds the field value to the query score.</summary>
    Sum,

    /// <summary>Uses the larger of the query score and the field value.</summary>
    Max,
}
