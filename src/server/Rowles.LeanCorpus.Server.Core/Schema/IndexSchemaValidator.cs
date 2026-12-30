using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using System.Collections.Frozen;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Server.Core.Analysis;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Relevance;

namespace Rowles.LeanCorpus.Server.Core.Schema;

internal static class IndexSchemaValidator
{
    private static readonly FrozenSet<string> s_builtInAnalysers = new[]
    {
        "standard", "keyword", "en", "fr", "de", "es", "it", "pt", "nl", "ru", "ar", "ko", "sk",
        "el", "cs", "pl", "hu", "ro", "sv", "da", "no", "nb", "nn", "fi"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // Written without spaces between words. Korean has spaces, so it also works without its lexicon.
    private static readonly FrozenSet<string> s_lexiconAnalysers =
        new[] { "zh", "ja", "th", "lo", "my", "km" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The analysers this host can use: the built-in ones, and those it registered with <see cref="AnalyserFactory.Register"/>.
    /// The languages that need a lexicon count once theirs is registered.
    /// </summary>
    internal static IEnumerable<string> HostAnalysers =>
        s_builtInAnalysers.Concat(s_lexiconAnalysers.Where(HasLexicon)).Concat(AnalyserFactory.RegisteredAnalysers);

    internal static bool IsHostAnalyser(string name) =>
        s_builtInAnalysers.Contains(name)
        || (s_lexiconAnalysers.Contains(name) && HasLexicon(name))
        || AnalyserFactory.RegisteredAnalysers.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Explains why this host cannot use an analyser that is not in the schema either.</summary>
    internal static string MissingAnalyser(string name) => s_lexiconAnalysers.Contains(name)
        ? $"Analyser '{name}' needs a lexicon, and this host has none for it. Add the LeanCorpus language pack and register it with AddLeanCorpusLexicon."
        : $"Analyser '{name}' is neither defined by the index schema nor known to this host. The host adds its own with AnalyserFactory.Register before it starts.";

    private static bool HasLexicon(string code) => AnalyserFactory.GetLexicon(code) is not null;

    internal static void Validate(IndexSchema schema, IndexTopologySettings topology, MutableIndexSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(topology);
        if (!topology.IsStructurallyValid())
            throw new ArgumentException("Topology requires at least one shard and no negative replica count.", nameof(topology));
        if (schema.Fields is null || schema.Fields.Count == 0 || schema.Analysis is null)
            throw new ArgumentException("An index schema must contain at least one field.", nameof(schema));

        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (IndexFieldDefinition field in schema.Fields)
        {
            if (string.IsNullOrWhiteSpace(field.Name) || field.Name.Length > 256 || field.Name.Any(char.IsControl))
                throw new ArgumentException($"Field name '{field.Name}' is invalid.", nameof(schema));
            if (field.Name is ServerDocumentMapper.DocumentIdField or ServerDocumentMapper.RawDocumentField)
                throw new ArgumentException($"Field name '{field.Name}' is reserved by the server.", nameof(schema));
            if (!names.Add(field.Name))
                throw new ArgumentException($"Field '{field.Name}' is defined more than once.", nameof(schema));
            ValidateFieldType(field, schema);
            ValidateFieldCapabilities(field, schema);
        }

        ValidateAnalysis(schema);
        ValidateSettings(schema, names, settings);
    }

    private static void ValidateFieldType(IndexFieldDefinition field, IndexSchema schema)
    {
        if (!Enum.IsDefined(field.Type))
            throw new ArgumentException($"Field '{field.Name}' has an unknown type.", nameof(schema));
        if (field.Type == IndexFieldType.Binary && field.Indexed)
            throw new ArgumentException($"Binary field '{field.Name}' cannot be indexed.", nameof(schema));
        if (field.Type == IndexFieldType.Vector && (field.VectorDimensions is not > 0))
            throw new ArgumentException($"Vector field '{field.Name}' must define positive dimensions.", nameof(schema));
        if (field.Type == IndexFieldType.Vector && field.MultiValued)
            throw new ArgumentException($"Vector field '{field.Name}' cannot be multi-valued.", nameof(schema));
        if (field.Type == IndexFieldType.Vector && !field.Indexed)
            throw new ArgumentException($"Vector field '{field.Name}' must be indexed.", nameof(schema));
        if (field.Type != IndexFieldType.Vector && field.VectorDimensions is not null)
            throw new ArgumentException($"Only vector field '{field.Name}' may define dimensions.", nameof(schema));
        if (field.Type is IndexFieldType.GeoPoint or IndexFieldType.GeoShape or IndexFieldType.Ip && field.MultiValued)
            throw new ArgumentException($"{field.Type} field '{field.Name}' cannot be multi-valued.", nameof(schema));
        if (field.Type != IndexFieldType.DateTime && (field.DateFormat is not null || field.DateResolution != DateResolution.Milliseconds))
            throw new ArgumentException($"Only DateTime field '{field.Name}' may define a date format or resolution.", nameof(schema));
        if (!Enum.IsDefined(field.DateResolution))
            throw new ArgumentException($"Field '{field.Name}' has an unknown date resolution.", nameof(schema));
        if (FieldValueCodec.ValidateDateFormat(field.DateFormat) is { } dateError)
            throw new ArgumentException($"Field '{field.Name}': {dateError}", nameof(schema));
        if (field.Normaliser is not null)
            ValidateNormaliser(field, schema);
    }

    private static void ValidateFieldCapabilities(IndexFieldDefinition field, IndexSchema schema)
    {
        if (field.DocValues is not null && !FieldCapabilityRules.SupportsDocValuesSetting(field.Type))
            throw new ArgumentException($"{field.Type} field '{field.Name}' does not accept a doc values setting.", nameof(schema));
        if (field.DocValues == true && !field.Indexed)
            throw new ArgumentException($"Field '{field.Name}' must be indexed to keep doc values.", nameof(schema));
        if (field.Similarity is not null && (field.Type != IndexFieldType.Text || !field.Indexed))
            throw new ArgumentException($"Only indexed text field '{field.Name}' may select a similarity.", nameof(schema));
        if (field.Similarity is not null && !SimilarityCatalogue.Contains(field.Similarity))
            throw new ArgumentException($"Similarity '{field.Similarity}' for field '{field.Name}' is not known.", nameof(schema));
        if (field.TermVectors && (field.Type != IndexFieldType.Text || !field.Indexed))
            throw new ArgumentException($"Only indexed text field '{field.Name}' may keep term vectors.", nameof(schema));
        if (field.Type != IndexFieldType.Text && field.Analyser is not null)
            throw new ArgumentException($"Only text field '{field.Name}' may define an analyser.", nameof(schema));
        if (field.Analyser is not null && !IsHostAnalyser(field.Analyser) && !schema.Analysis.ContainsKey(field.Analyser))
            throw new ArgumentException($"Field '{field.Name}': {MissingAnalyser(field.Analyser)}", nameof(schema));
    }

    private static void ValidateAnalysis(IndexSchema schema)
    {
        foreach ((string name, AnalysisDefinition definition) in schema.Analysis)
        {
            if (string.IsNullOrWhiteSpace(name) || definition is null || string.IsNullOrWhiteSpace(definition.Tokeniser))
                throw new ArgumentException("Analysis definitions require a name and tokeniser.", nameof(schema));
            if (name.Length > 128 || name.Any(char.IsControl) || name is ServerDocumentMapper.DocumentIdField or ServerDocumentMapper.RawDocumentField)
                throw new ArgumentException($"Analysis name '{name}' is invalid.", nameof(schema));
            if (AnalysisComponentRegistry.Validate(name, definition) is { } problem)
                throw new ArgumentException(problem, nameof(schema));
        }
    }

    private static void ValidateSettings(IndexSchema schema, HashSet<string> names, MutableIndexSettings? settings)
    {
        if (settings?.DefaultField is { } defaultField)
        {
            if (!names.Contains(defaultField))
                throw new ArgumentException($"Default field '{defaultField}' is not present in the schema.", nameof(settings));
            IndexFieldDefinition defaultDefinition = schema.Fields.First(field => string.Equals(field.Name, defaultField, StringComparison.Ordinal));
            if (!defaultDefinition.Indexed || defaultDefinition.Type != IndexFieldType.Text)
                throw new ArgumentException($"Default field '{defaultField}' must be an indexed text field.", nameof(settings));
        }
        if (settings?.MaximumQueryClauses is <= 0)
            throw new ArgumentOutOfRangeException(nameof(settings), "Maximum query clauses must be positive.");
        if (settings?.CommitInterval is { } commit && ServerCoreOptions.IntervalProblem(commit) is { } commitProblem)
            throw new ArgumentOutOfRangeException(nameof(settings), $"Commit interval {commitProblem}");
        if (settings?.RefreshInterval is { } refresh && ServerCoreOptions.IntervalProblem(refresh) is { } refreshProblem)
            throw new ArgumentOutOfRangeException(nameof(settings), $"Refresh interval {refreshProblem}");
    }

    private static void ValidateNormaliser(IndexFieldDefinition field, IndexSchema schema)
    {
        if (field.Type != IndexFieldType.Keyword)
            throw new ArgumentException($"Only keyword field '{field.Name}' may define a normaliser.", nameof(schema));
        if (schema.Analysis.TryGetValue(field.Normaliser!, out AnalysisDefinition? custom))
        {
            // A normaliser must keep the whole value as one term, so a custom chain must use the keyword tokeniser.
            if (!string.Equals(custom.Tokeniser, "keyword", StringComparison.Ordinal))
                throw new ArgumentException($"Normaliser '{field.Normaliser}' for field '{field.Name}' must use the keyword tokeniser.", nameof(schema));
        }
        else if (!FieldValueCodec.BuiltInNormalisers.ContainsKey(field.Normaliser!))
        {
            throw new ArgumentException($"Normaliser '{field.Normaliser}' for field '{field.Name}' is not defined.", nameof(schema));
        }
    }
}
