using Rowles.LeanCorpus.Document;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// Defines per-field type expectations and validation rules for an index.
/// When set on <see cref="IndexWriterConfig.Schema"/>, documents are validated at
/// <see cref="IndexWriter.AddDocument"/> time.
/// </summary>
public sealed class IndexSchema
{
    private readonly Dictionary<string, FieldMapping> _mappings = new(StringComparer.Ordinal);

    /// <summary>All registered field mappings.</summary>
    public IReadOnlyDictionary<string, FieldMapping> Mappings => _mappings;

    /// <summary>
    /// When true, documents containing fields not defined in the schema are rejected.
    /// When false, unknown fields are silently accepted. Default: false.
    /// </summary>
    public bool StrictMode { get; init; }

    /// <summary>
    /// The usage of a field the schema does not map and the index has not recorded. Default:
    /// <see cref="FieldUsage.None"/>, so undeclared fields cannot be sorted or faceted. Set it to
    /// <c>FieldUsage.Sort | FieldUsage.Facet</c> to build those structures for every field, as 4.x did.
    /// </summary>
    public FieldUsage DefaultUsage
    {
        get => _defaultUsage;
        init
        {
            if ((value & ~FieldUsages.All) != 0)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown field usage.");
            _defaultUsage = value;
        }
    }

    private readonly FieldUsage _defaultUsage;

    /// <summary>Adds a field mapping to the schema. Returns <c>this</c> for fluent chaining.</summary>
    public IndexSchema Add(FieldMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        _mappings[mapping.Name] = mapping;
        return this;
    }

    /// <summary>
    /// Validates a document against this schema.
    /// Throws <see cref="SchemaValidationException"/> on the first violation found.
    /// </summary>
    public void Validate(LeanDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        // Check for required fields
        foreach (var (name, mapping) in _mappings)
        {
            if (!mapping.IsRequired)
                continue;
            if (document.GetField(name) is null)
                throw new SchemaValidationException($"Required field '{name}' is missing.");
            // A stored copy alone cannot be searched.
            if (mapping.IsIndexed && mapping.FieldType != FieldType.Stored
                && !document.Fields.Any(field => field.Name == name && field.FieldType != FieldType.Stored))
                throw new SchemaValidationException($"Required field '{name}' only has a stored copy, and the schema says that it is indexed.");
        }

        // Check each field in the document
        foreach (var field in document.Fields)
        {
            if (_mappings.TryGetValue(field.Name, out var mapping))
            {
                // Type check. A stored field may carry the stored copy of a mapped field that is stored.
                if (field.FieldType != mapping.FieldType
                    && !(field.FieldType == FieldType.Stored && mapping.IsStored))
                    throw new SchemaValidationException(
                        $"Field '{field.Name}' has type {field.FieldType} but schema expects {mapping.FieldType}.");
                if (mapping.VectorDimension is { } dimension && field is Rowles.LeanCorpus.Document.Fields.VectorField vector
                    && vector.Value.Length != dimension)
                {
                    throw new SchemaValidationException(
                        $"Vector field '{field.Name}' has dimension {vector.Value.Length} but schema requires {dimension}.");
                }
            }
            else if (StrictMode)
            {
                throw new SchemaValidationException(
                    $"Field '{field.Name}' is not defined in the schema (strict mode).");
            }
        }
    }
}
