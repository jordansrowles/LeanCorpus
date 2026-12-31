namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>One doc-values column of a document.</summary>
public sealed record InspectedDocValue(string Field, string Kind, IReadOnlyList<string> Values);
