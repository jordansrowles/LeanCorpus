using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>Classifies one difference between an index schema and a proposed schema.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SchemaChangeKind>))]
public enum SchemaChangeKind
{
    /// <summary>A field is new.</summary>
    FieldAdded,
    /// <summary>A field was removed.</summary>
    FieldRemoved,
    /// <summary>A field's definition changed.</summary>
    FieldChanged,
    /// <summary>A named analysis chain is new.</summary>
    AnalysisAdded,
    /// <summary>A named analysis chain was removed.</summary>
    AnalysisRemoved,
    /// <summary>A named analysis chain changed.</summary>
    AnalysisChanged,
}
