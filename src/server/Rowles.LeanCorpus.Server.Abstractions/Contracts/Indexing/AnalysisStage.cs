namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>The tokens after one stage of a custom analysis chain.</summary>
/// <param name="Name">The stage: <c>tokeniser:{name}</c>, then <c>filter:{name}</c> for each token filter in order.</param>
/// <param name="Tokens">The tokens after the stage.</param>
public sealed record AnalysisStage(string Name, IReadOnlyList<AnalysedTerm> Tokens);
