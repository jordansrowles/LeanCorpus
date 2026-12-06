using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>The kinds of long-running operation the server tracks.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<OperationType>))]
public enum OperationType
{
    /// <summary>Merges an index down to a segment budget.</summary>
    ForceMerge,

    /// <summary>Copies an index's latest commit into a named backup.</summary>
    Backup,

    /// <summary>Creates an index from a named backup.</summary>
    Restore,

    /// <summary>Plans or rewrites an index's files at the current codec format versions.</summary>
    CodecMigration,

    /// <summary>Copies documents from one index into another.</summary>
    Reindex,
}
