namespace Rowles.LeanCorpus.Document.Fields;

/// <summary>Defines the contract for a document field.</summary>
public interface IField
{
    /// <summary>Field name used for indexing and retrieval.</summary>
    string Name { get; }

    /// <summary>The kind of data this field holds.</summary>
    FieldType FieldType { get; }

    /// <summary>Whether the raw value is persisted in stored fields.</summary>
    bool IsStored { get; }

    /// <summary>Whether the field is included in the inverted index.</summary>
    bool IsIndexed { get; }

    /// <summary>Index-time boost applied to queries that score this field.</summary>
    float Boost { get; }

    /// <summary>
    /// Whether the field writes doc values that belong to the field type itself, whatever the index
    /// schema declares: <see langword="true"/> for <see cref="BinaryField"/>, <see cref="InetAddressField"/>
    /// and the point fields, and as requested for the shape fields.
    /// </summary>
    /// <remarks>
    /// <see cref="StringField"/>, <see cref="Int64Field"/>, <see cref="NumericField"/>, <see cref="TextField"/>
    /// and <see cref="StoredField"/> return <see langword="false"/>: their sort and facet doc values follow the
    /// <see cref="Rowles.LeanCorpus.Index.Indexer.FieldUsage"/> the index schema declares for the field.
    /// </remarks>
    bool StoreDocValues { get; }

    /// <summary>
    /// Controls which postings data (doc IDs, frequencies, positions, offsets)
    /// is written to the inverted index. Lower levels reduce disk usage and
    /// indexing time but disable phrase queries and scoring features.
    /// Default: <see cref="FieldIndexOptions.DocsAndFreqsAndPositions"/>
    /// for <see cref="TextField"/>;
    /// <see cref="FieldIndexOptions.DocsAndFreqs"/> for <see cref="StringField"/>;
    /// <see cref="FieldIndexOptions.DocsOnly"/> for <see cref="NumericField"/>.
    /// </summary>
    FieldIndexOptions IndexOptions { get; }
}
