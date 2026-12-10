namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>Engine statistics for one field of the latest commit, including any vector graph.</summary>
/// <param name="Name">The engine field name.</param>
/// <param name="SchemaType">The schema type, or <see langword="null"/> for a field the server maintains internally.</param>
public sealed record InspectedField(
    string Name,
    string? SchemaType,
    bool Indexed,
    bool Stored,
    bool HasDocValues,
    bool HasTermVectors,
    int DocumentCount,
    long? UniqueTermCount,
    long? TotalTermFrequency,
    int? VectorDimension,
    string? VectorQuantisation,
    bool? HasVectorGraph,
    int? VectorGraphNodeCount,
    string? SpatialKind);
