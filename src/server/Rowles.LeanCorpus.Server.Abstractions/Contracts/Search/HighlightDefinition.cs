namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Controls highlighted fragments on search hits.</summary>
/// <param name="Fields">Stored text fields to highlight; every stored, indexed text field when omitted.</param>
/// <param name="PreTag">Inserted before each matched term. Fragments are not HTML-encoded.</param>
/// <param name="PostTag">Inserted after each matched term.</param>
/// <param name="FragmentLength">The maximum length of one fragment in characters.</param>
/// <param name="FragmentCount">The maximum number of fragments per field; one per value of a multi-valued field.</param>
public sealed record HighlightDefinition(
    IReadOnlyList<string>? Fields = null,
    string PreTag = "<em>",
    string PostTag = "</em>",
    int FragmentLength = 150,
    int FragmentCount = 3);
