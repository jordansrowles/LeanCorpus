using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>What an alias action does.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AliasActionKind>))]
public enum AliasActionKind
{
    /// <summary>Points an alias at an index. An alias that points elsewhere must be removed earlier in the same request.</summary>
    Add,

    /// <summary>Removes an alias from the index it points at.</summary>
    Remove,
}
