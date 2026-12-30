using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Schema;

namespace Rowles.LeanCorpus.Server.Core.Analysis;

/// <summary>
/// Runs the analyse API. Every request builds its own analyser from the same names and definitions that indexing uses,
/// so the output matches indexing without sharing an analyser instance across threads.
/// </summary>
internal static class ServerAnalysis
{
    private static readonly IndexSchema EmptySchema = new([], new Dictionary<string, AnalysisDefinition>());

    /// <summary>Analyses a request against an index schema, or against built-in analysis when <paramref name="schema"/> is null.</summary>
    internal static AnalyseResponse Analyse(AnalyseRequest request, CompiledIndexSchema? schema, ServerCoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Text is null)
            throw Invalid("A text to analyse is required.");
        if (request.Text.Length > options.MaximumAnalyseTextChars)
            throw Invalid($"The text is longer than the configured limit of {options.MaximumAnalyseTextChars} characters.");
        if ((request.Field is null ? 0 : 1) + (request.Analyser is null ? 0 : 1) + (request.Definition is null ? 0 : 1) > 1)
            throw Invalid("Name at most one of a field, an analyser or an inline definition.");

        (string label, IAnalyser analyser, NamedChain? chain) = Resolve(request, schema);
        TokenCollector final = TokenCollector.Analyse(analyser, request.Text, options.MaximumAnalyseTokens);
        IReadOnlyList<AnalysisStage>? stages = null;
        if (request.IncludeStages && chain is { } named)
        {
            List<AnalysisStage> list = [];
            IReadOnlyList<string> filters = named.Definition.TokenFilters ?? [];
            for (int count = 0; count <= filters.Count; count++)
            {
                AnalysisDefinition partial = named.Definition with { TokenFilters = filters.Take(count).ToArray() };
                TokenCollector stage = TokenCollector.Analyse(AnalysisComponentRegistry.Create(named.Name, partial), request.Text, options.MaximumAnalyseTokens);
                string name = count == 0 ? $"tokeniser:{named.Definition.Tokeniser}" : $"filter:{filters[count - 1]}";
                list.Add(new AnalysisStage(name, Map(stage)));
            }
            stages = list;
        }
        return new AnalyseResponse(label, Map(final), final.LimitExceeded, stages);
    }

    private static (string Label, IAnalyser Analyser, NamedChain? Chain) Resolve(AnalyseRequest request, CompiledIndexSchema? schema)
    {
        IndexSchema source = schema?.Source ?? EmptySchema;
        if (request.Field is { } fieldName)
        {
            if (schema is null)
                throw Invalid("Analysing a field needs an index.");
            if (!schema.Fields.TryGetValue(fieldName, out CompiledFieldDefinition? field))
                throw Invalid($"Field '{fieldName}' is not part of the index schema.");
            switch (field.Source.Type)
            {
                case IndexFieldType.Text:
                    return ResolveNamed(field.Source.Analyser ?? "standard", source);
                case IndexFieldType.Keyword when field.Source.Normaliser is { } normaliser:
                    AnalysisDefinition definition = source.Analysis.TryGetValue(normaliser, out AnalysisDefinition? custom)
                        ? custom
                        : new AnalysisDefinition("keyword", [], FieldValueCodec.BuiltInNormalisers[normaliser]);
                    return Chain($"normaliser:{normaliser}", new NamedChain(normaliser, definition));
                case IndexFieldType.Keyword:
                    return ("keyword", new KeywordAnalyser(), null);
                default:
                    throw Invalid($"Field '{fieldName}' is {field.Source.Type}; only text and keyword fields are analysed.");
            }
        }
        if (request.Analyser is { } analyserName)
        {
            if (!source.Analysis.ContainsKey(analyserName) && !IndexSchemaValidator.IsBuiltInAnalyser(analyserName))
                throw Invalid(IndexSchemaValidator.MissingLexicon(analyserName) ?? (schema is null
                    ? $"Analyser '{analyserName}' is not built in. Analyse a custom chain through its index, or send it inline."
                    : $"Analyser '{analyserName}' is neither built in nor defined by the index schema."));
            return ResolveNamed(analyserName, source);
        }
        if (request.Definition is { } inline)
        {
            if (AnalysisComponentRegistry.Validate("inline", inline) is { } problem)
                throw Invalid(problem);
            return Chain("inline", new NamedChain("inline", inline));
        }
        return ("standard", new StandardAnalyser(), null);
    }

    private static (string, IAnalyser, NamedChain?) ResolveNamed(string name, IndexSchema source) =>
        source.Analysis.TryGetValue(name, out AnalysisDefinition? definition)
            ? Chain(name, new NamedChain(name, definition))
            : (name.ToLowerInvariant(), CompiledIndexSchema.ResolveAnalyser(name, source), null);

    private static (string, IAnalyser, NamedChain?) Chain(string label, NamedChain chain) =>
        (label, AnalysisComponentRegistry.Create(chain.Name, chain.Definition), chain);

    private static AnalysedTerm[] Map(TokenCollector collector) =>
        collector.Tokens.Select(token => new AnalysedTerm(token.Term, token.Position, token.StartOffset, token.EndOffset, token.Type, token.PositionLength)).ToArray();

    private static LocalExecutionException Invalid(string message) => new(new ApiFailure("invalid_analyse_request", message));

    private sealed record NamedChain(string Name, AnalysisDefinition Definition);
}
