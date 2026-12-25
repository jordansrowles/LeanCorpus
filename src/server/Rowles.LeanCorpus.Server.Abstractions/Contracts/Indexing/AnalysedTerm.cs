namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>One token produced by analysis.</summary>
/// <param name="Term">The indexed term text.</param>
/// <param name="Position">The token position; tokens at one position are synonyms of each other.</param>
/// <param name="StartOffset">The first character of the token in the original text.</param>
/// <param name="EndOffset">The character after the token in the original text.</param>
/// <param name="Type">The token type the tokeniser assigned.</param>
/// <param name="PositionLength">How many positions the token spans.</param>
public sealed record AnalysedTerm(string Term, int Position, int StartOffset, int EndOffset, string Type, int PositionLength = 1);
