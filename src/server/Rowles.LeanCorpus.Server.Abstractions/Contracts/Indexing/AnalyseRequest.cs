namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>
/// Shows how text is analysed. Name at most one of <paramref name="Field"/>, <paramref name="Analyser"/> and
/// <paramref name="Definition"/>; the standard analyser is used when none is named.
/// </summary>
/// <param name="Text">The text to analyse.</param>
/// <param name="Field">An index field: a text field's analyser, or a keyword field's normaliser. Needs an index.</param>
/// <param name="Analyser">A built-in analyser, or a custom chain of the index's schema.</param>
/// <param name="Definition">An inline custom chain, analysed without saving it.</param>
/// <param name="IncludeStages">Also return the tokens after the tokeniser and after each token filter of a custom chain.</param>
public sealed record AnalyseRequest(
    string Text,
    string? Field = null,
    string? Analyser = null,
    AnalysisDefinition? Definition = null,
    bool IncludeStages = false);
