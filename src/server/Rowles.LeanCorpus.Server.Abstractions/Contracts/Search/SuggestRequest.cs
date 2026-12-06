namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Requests suggestions from one text or keyword field.</summary>
/// <param name="Text">The input, analysed with the field's analyser.</param>
/// <param name="Field">An indexed text or keyword field.</param>
/// <param name="Mode">Spelling corrections or prefix completions.</param>
/// <param name="Size">The most options per token.</param>
/// <param name="MaxEdits">The largest edit distance for spelling corrections, from 1 to 2.</param>
public sealed record SuggestRequest(string Text, string Field, SuggestMode Mode = SuggestMode.Term, int Size = 5, int MaxEdits = 2);
