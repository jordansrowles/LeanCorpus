using Rowles.LeanCorpus.Analysis.Analysers;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// Describes the expected type and behaviour of a single field in an <see cref="IndexSchema"/>.
/// </summary>
public sealed class FieldMapping
{
    /// <summary>The field name this mapping applies to.</summary>
    public string Name { get; }

    /// <summary>The expected field type.</summary>
    public FieldType FieldType { get; }

    /// <summary>
    /// Optional analyser for this field. Null means the writer's default. An entry in
    /// <see cref="IndexWriterConfig.FieldAnalysers"/> for the same field wins.
    /// </summary>
    public IAnalyser? Analyser { get; init; }

    /// <summary>Describes whether the field value is stored. Default: false. The field that is added decides, not this value.</summary>
    public bool IsStored { get; init; }

    /// <summary>Describes whether the field is indexed. Default: true. The field that is added decides, not this value.</summary>
    public bool IsIndexed { get; init; } = true;

    /// <summary>Whether the field is required on every document. Default: false.</summary>
    public bool IsRequired { get; init; }

    /// <summary>
    /// What the index uses the field for beyond matching, which decides the sort and facet structures
    /// the writer builds for it. Default: <see cref="FieldUsage.None"/>.
    /// </summary>
    public FieldUsage Usage
    {
        get => _usage;
        init
        {
            if ((value & ~FieldUsages.All) != 0)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown field usage.");
            _usage = value;
        }
    }

    private readonly FieldUsage _usage;

    /// <summary>
    /// Required dimension for a vector field. Null leaves dimension ownership to the
    /// writer and any committed segment metadata.
    /// </summary>
    public int? VectorDimension { get; init; }

    /// <summary>
    /// Initialises a new <see cref="FieldMapping"/> for the specified field name and type.
    /// </summary>
    /// <param name="name">The field name this mapping applies to. Must not be null or empty.</param>
    /// <param name="fieldType">The expected field type for validation.</param>
    /// <exception cref="ArgumentException">Thrown if <paramref name="name"/> is null or empty.</exception>
    public FieldMapping(string name, FieldType fieldType)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
        FieldType = fieldType;
    }
}
