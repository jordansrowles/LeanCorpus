using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Analysis.Analysers;
using System.Collections.Frozen;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Server.Core.Analysis;
using Rowles.LeanCorpus.Server.Core.Relevance;
using ServerFieldType = Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexFieldType;
using ServerIndexSchema = Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexSchema;

namespace Rowles.LeanCorpus.Server.Core.Schema;

internal sealed class CompiledIndexSchema
{
    private CompiledIndexSchema(
        ServerIndexSchema source,
        Rowles.LeanCorpus.Index.Indexer.IndexSchema engineSchema,
        FrozenDictionary<string, CompiledFieldDefinition> fields)
    {
        Source = source;
        EngineSchema = engineSchema;
        Fields = fields;
        Dictionary<string, ISimilarity> similarities = fields
            .Where(pair => pair.Value.Similarity is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Similarity!, StringComparer.Ordinal);
        Similarities = similarities.Count == 0 ? null : similarities;
    }

    /// <summary>Per-field scoring models, or <see langword="null"/> when every field uses the default.</summary>
    internal IReadOnlyDictionary<string, ISimilarity>? Similarities { get; }

    internal ServerIndexSchema Source { get; }

    internal Rowles.LeanCorpus.Index.Indexer.IndexSchema EngineSchema { get; }

    internal FrozenDictionary<string, CompiledFieldDefinition> Fields { get; }

    internal static CompiledIndexSchema Create(ServerIndexSchema schema, Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexTopologySettings topology, Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.MutableIndexSettings settings)
    {
        IndexSchemaValidator.Validate(schema, topology, settings);
        Dictionary<string, CompiledFieldDefinition> fields = new(StringComparer.Ordinal);
        Rowles.LeanCorpus.Index.Indexer.IndexSchema engine = new() { StrictMode = true };
        engine.Add(new FieldMapping(ServerDocumentMapper.DocumentIdField, FieldType.String) { IsStored = true, IsIndexed = true, Usage = FieldUsage.Sort });
        engine.Add(new FieldMapping(ServerDocumentMapper.RawDocumentField, FieldType.Text) { IsStored = true, IsIndexed = true });

        foreach (var definition in schema.Fields)
        {
            IAnalyser? analyser = definition.Type == ServerFieldType.Text ? ResolveAnalyser(definition.Analyser, schema) : null;
            FieldType engineType = !definition.Indexed && definition.Type != ServerFieldType.Binary
                ? FieldType.Stored
                : ToEngineType(definition.Type);
            IAnalyser? normaliser = definition.Type == ServerFieldType.Keyword ? FieldValueCodec.CreateNormaliser(definition.Normaliser, schema) : null;
            ISimilarity? similarity = definition.Similarity is null ? null : SimilarityCatalogue.Create(definition.Similarity);
            CompiledFieldDefinition compiled = new(definition, analyser, normaliser, similarity);
            fields.Add(definition.Name, compiled);
            engine.Add(new FieldMapping(definition.Name, engineType)
            {
                IsStored = definition.Stored,
                IsIndexed = definition.Indexed,
                Analyser = analyser,
                // Doc values serve both sorting and facets or aggregations in the server contract.
                Usage = FieldCapabilityRules.HasDocValues(definition)
                    ? FieldUsage.Sort | FieldUsage.Facet
                    : FieldUsage.None
            });
        }

        return new CompiledIndexSchema(schema, engine, fields.ToFrozenDictionary(StringComparer.Ordinal));
    }

    private static FieldType ToEngineType(ServerFieldType type) => type switch
    {
        ServerFieldType.Text => FieldType.Text,
        ServerFieldType.Keyword => FieldType.String,
        ServerFieldType.Int64 => FieldType.Int64,
        ServerFieldType.Double => FieldType.Numeric,
        ServerFieldType.Boolean => FieldType.String,
        ServerFieldType.DateTime => FieldType.Int64,
        ServerFieldType.Binary => FieldType.Binary,
        ServerFieldType.Vector => FieldType.Vector,
        ServerFieldType.GeoPoint => FieldType.Numeric,
        ServerFieldType.GeoShape => FieldType.Binary,
        ServerFieldType.Ip => FieldType.Binary,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown server field type.")
    };

    internal static IAnalyser ResolveAnalyser(string? name, ServerIndexSchema schema)
    {
        // Custom chains are built from the code-owned component registry. Schema names win over built-in names.
        if (!string.IsNullOrWhiteSpace(name)
            && schema.Analysis.TryGetValue(name, out Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.AnalysisDefinition? definition))
            return AnalysisComponentRegistry.Create(name, definition);
        if (string.IsNullOrWhiteSpace(name) || string.Equals(name, "standard", StringComparison.OrdinalIgnoreCase))
            return new StandardAnalyser();
        if (string.Equals(name, "keyword", StringComparison.OrdinalIgnoreCase))
            return new KeywordAnalyser();
        // An index made on another host can name an analyser this one does not have.
        return IndexSchemaValidator.IsHostAnalyser(name) ? AnalyserFactory.Create(name) : throw new InvalidOperationException(IndexSchemaValidator.MissingAnalyser(name));
    }
}

internal sealed class CompiledFieldDefinition(
    Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexFieldDefinition source,
    IAnalyser? analyser,
    IAnalyser? normaliser = null,
    ISimilarity? similarity = null)
{
    internal Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexFieldDefinition Source { get; } = source;
    internal IAnalyser? Analyser { get; } = analyser;

    /// <summary>The keyword normaliser, applied to indexed values and query terms.</summary>
    internal IAnalyser? Normaliser { get; } = normaliser;

    /// <summary>The field's scoring model, or <see langword="null"/> for the default.</summary>
    internal ISimilarity? Similarity { get; } = similarity;

    /// <summary>Whether the field writes doc values.</summary>
    internal bool DocValues { get; } = FieldCapabilityRules.HasDocValues(source);
}
