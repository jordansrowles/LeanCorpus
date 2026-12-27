using System.Buffers;
using Google.Protobuf.WellKnownTypes;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc;

internal static partial class GrpcContractMapper
{
    #region Schema and settings

    /// <summary>
    /// Maps a schema, or returns <see langword="null"/> when the request has none. The core authorises the call before
    /// it validates the request, so an unprivileged caller is refused as forbidden rather than told the schema is missing,
    /// as over REST.
    /// </summary>
    internal static IndexSchema? ToContract(V1.IndexSchema? schema)
    {
        if (schema is null)
            return null;
        IndexFieldDefinition[] fields = schema.Fields.Select(field => new IndexFieldDefinition(
            field.Name,
            ToContract(field.Type),
            field.Indexed,
            field.Stored,
            field.MultiValued,
            field.HasAnalyser ? field.Analyser : null,
            field.HasVectorDimensions ? field.VectorDimensions : null,
            field.TermVectors,
            field.HasDateFormat ? field.DateFormat : null,
            ToContract(field.DateResolution),
            field.HasNormaliser ? field.Normaliser : null,
            field.HasDocValues ? field.DocValues : null,
            field.HasSimilarity ? field.Similarity : null)).ToArray();
        Dictionary<string, AnalysisDefinition> analysis = schema.Analysis.ToDictionary(
            pair => pair.Key,
            pair => new AnalysisDefinition(pair.Value.Tokeniser, pair.Value.CharacterFilters.ToArray(), pair.Value.TokenFilters.ToArray()),
            StringComparer.Ordinal);
        return new IndexSchema(fields, analysis);
    }

    internal static MutableIndexSettings ToContract(V1.IndexSettings? settings) => settings is null
        ? new MutableIndexSettings(null, null, null, null)
        : new MutableIndexSettings(
            ToTimeSpan(settings.RefreshInterval, "refresh_interval"),
            ToTimeSpan(settings.CommitInterval, "commit_interval"),
            settings.HasDefaultField ? settings.DefaultField : null,
            settings.HasMaximumQueryClauses ? settings.MaximumQueryClauses : null);

    private static TimeSpan? ToTimeSpan(Duration? value, string name)
    {
        try
        {
            return value?.ToTimeSpan();
        }
        catch (Exception exception) when (exception is InvalidOperationException or OverflowException)
        {
            throw InvalidArgument($"{name} is not a duration the server can hold.");
        }
    }

    private static DateResolution ToContract(V1.DateResolution resolution) => resolution switch
    {
        V1.DateResolution.Milliseconds => DateResolution.Milliseconds,
        V1.DateResolution.Seconds => DateResolution.Seconds,
        V1.DateResolution.Minutes => DateResolution.Minutes,
        V1.DateResolution.Hours => DateResolution.Hours,
        V1.DateResolution.Days => DateResolution.Days,
        _ => throw InvalidArgument($"'{resolution}' is not a date resolution."),
    };

    private static V1.DateResolution ToGrpc(DateResolution resolution) => resolution switch
    {
        DateResolution.Seconds => V1.DateResolution.Seconds,
        DateResolution.Minutes => V1.DateResolution.Minutes,
        DateResolution.Hours => V1.DateResolution.Hours,
        DateResolution.Days => V1.DateResolution.Days,
        _ => V1.DateResolution.Milliseconds,
    };

    internal static V1.FieldCapabilities ToGrpc(IndexFieldCapabilities capabilities) => new()
    {
        Searchable = capabilities.Searchable,
        Retrievable = capabilities.Retrievable,
        Sortable = capabilities.Sortable,
        Aggregatable = capabilities.Aggregatable,
        Highlightable = capabilities.Highlightable,
        MoreLikeThis = capabilities.MoreLikeThis,
    };

    internal static V1.SchemaCompatibilityResponse ToGrpc(ResponseMetadata metadata, SchemaCompatibilityResponse value)
    {
        V1.SchemaCompatibilityResponse mapped = new()
        {
            Metadata = ToGrpc(metadata),
            IndexName = value.IndexName,
            Compatible = value.Compatible,
            CurrentSchemaHash = value.CurrentSchemaHash,
            ProposedSchemaHash = value.ProposedSchemaHash,
            Applied = value.Applied,
        };
        mapped.Changes.AddRange(value.Changes.Select(change => new V1.SchemaChange
        {
            Kind = change.Kind switch
            {
                SchemaChangeKind.FieldRemoved => V1.SchemaChangeKind.FieldRemoved,
                SchemaChangeKind.FieldChanged => V1.SchemaChangeKind.FieldChanged,
                SchemaChangeKind.AnalysisAdded => V1.SchemaChangeKind.AnalysisAdded,
                SchemaChangeKind.AnalysisRemoved => V1.SchemaChangeKind.AnalysisRemoved,
                SchemaChangeKind.AnalysisChanged => V1.SchemaChangeKind.AnalysisChanged,
                _ => V1.SchemaChangeKind.FieldAdded,
            },
            Name = change.Name,
            RequiresReindex = change.RequiresReindex,
            Description = change.Description,
        }));
        return mapped;
    }

    internal static V1.ServerCapabilitiesResponse ToGrpc(ResponseMetadata metadata, ServerCapabilities value)
    {
        V1.ServerCapabilitiesResponse mapped = new() { Metadata = ToGrpc(metadata) };
        mapped.FieldTypes.AddRange(value.FieldTypes.Select(ToGrpc));
        mapped.QueryKinds.AddRange(value.QueryKinds.Select(kind => kind.ToString()));
        mapped.FacetKinds.AddRange(value.FacetKinds.Select(kind => kind.ToString()));
        mapped.Analysers.AddRange(value.Analysers);
        mapped.Tokenisers.AddRange(value.Tokenisers);
        mapped.CharacterFilters.AddRange(value.CharacterFilters);
        mapped.TokenFilters.AddRange(value.TokenFilters);
        mapped.Normalisers.AddRange(value.Normalisers);
        mapped.Similarities.AddRange(value.Similarities);
        mapped.DateFormats.AddRange(value.DateFormats);
        foreach ((string name, long limit) in value.Limits)
            mapped.Limits.Add(name, limit);
        if (value.AggregationKinds is not null)
            mapped.AggregationKinds.AddRange(value.AggregationKinds.Select(kind => kind.ToString()));
        return mapped;
    }

    private static IndexFieldType ToContract(V1.FieldType type) => type switch
    {
        V1.FieldType.Text => IndexFieldType.Text,
        V1.FieldType.Keyword => IndexFieldType.Keyword,
        V1.FieldType.Int64 => IndexFieldType.Int64,
        V1.FieldType.Double => IndexFieldType.Double,
        V1.FieldType.Boolean => IndexFieldType.Boolean,
        V1.FieldType.DateTime => IndexFieldType.DateTime,
        V1.FieldType.Binary => IndexFieldType.Binary,
        V1.FieldType.Vector => IndexFieldType.Vector,
        V1.FieldType.GeoPoint => IndexFieldType.GeoPoint,
        V1.FieldType.GeoShape => IndexFieldType.GeoShape,
        V1.FieldType.Ip => IndexFieldType.Ip,
        _ => throw InvalidArgument($"'{type}' is not a valid field type."),
    };

    private static V1.FieldType ToGrpc(IndexFieldType type) => type switch
    {
        IndexFieldType.Text => V1.FieldType.Text,
        IndexFieldType.Keyword => V1.FieldType.Keyword,
        IndexFieldType.Int64 => V1.FieldType.Int64,
        IndexFieldType.Double => V1.FieldType.Double,
        IndexFieldType.Boolean => V1.FieldType.Boolean,
        IndexFieldType.DateTime => V1.FieldType.DateTime,
        IndexFieldType.Binary => V1.FieldType.Binary,
        IndexFieldType.Vector => V1.FieldType.Vector,
        IndexFieldType.GeoPoint => V1.FieldType.GeoPoint,
        IndexFieldType.GeoShape => V1.FieldType.GeoShape,
        IndexFieldType.Ip => V1.FieldType.Ip,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    internal static V1.IndexSchema ToGrpc(IndexSchema schema)
    {
        V1.IndexSchema mapped = new();
        foreach (IndexFieldDefinition field in schema.Fields)
        {
            V1.FieldDefinition definition = new()
            {
                Name = field.Name,
                Type = ToGrpc(field.Type),
                Indexed = field.Indexed,
                Stored = field.Stored,
                MultiValued = field.MultiValued,
                TermVectors = field.TermVectors,
                DateResolution = ToGrpc(field.DateResolution),
            };
            if (field.Analyser is not null) definition.Analyser = field.Analyser;
            if (field.DateFormat is not null) definition.DateFormat = field.DateFormat;
            if (field.Normaliser is not null) definition.Normaliser = field.Normaliser;
            if (field.DocValues is { } docValues) definition.DocValues = docValues;
            if (field.Similarity is not null) definition.Similarity = field.Similarity;
            if (field.VectorDimensions is { } dimensions) definition.VectorDimensions = dimensions;
            mapped.Fields.Add(definition);
        }
        foreach ((string name, AnalysisDefinition analysis) in schema.Analysis)
        {
            V1.AnalysisDefinition definition = new() { Tokeniser = analysis.Tokeniser };
            definition.CharacterFilters.AddRange(analysis.CharacterFilters);
            definition.TokenFilters.AddRange(analysis.TokenFilters);
            mapped.Analysis.Add(name, definition);
        }
        return mapped;
    }

    internal static V1.IndexSettings ToGrpc(MutableIndexSettings settings)
    {
        V1.IndexSettings mapped = new()
        {
            RefreshInterval = settings.RefreshInterval is { } refresh ? Duration.FromTimeSpan(refresh) : null,
            CommitInterval = settings.CommitInterval is { } commit ? Duration.FromTimeSpan(commit) : null,
        };
        if (settings.DefaultField is not null) mapped.DefaultField = settings.DefaultField;
        if (settings.MaximumQueryClauses is { } clauses) mapped.MaximumQueryClauses = clauses;
        return mapped;
    }

    #endregion
}
