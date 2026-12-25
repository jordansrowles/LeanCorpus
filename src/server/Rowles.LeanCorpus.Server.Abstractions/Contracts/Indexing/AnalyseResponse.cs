namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>The result of analysing text.</summary>
/// <param name="Analyser">The analyser that ran: a built-in name, a custom chain name, <c>normaliser:{name}</c> or <c>inline</c>.</param>
/// <param name="Tokens">The final tokens in stream order.</param>
/// <param name="IsTruncated">Whether analysis produced more tokens than the configured limit.</param>
/// <param name="Stages">The tokens after each stage, when requested for a custom chain.</param>
public sealed record AnalyseResponse(string Analyser, IReadOnlyList<AnalysedTerm> Tokens, bool IsTruncated, IReadOnlyList<AnalysisStage>? Stages = null);
