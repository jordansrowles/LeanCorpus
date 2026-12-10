namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>One indexed term and its statistics over live documents.</summary>
public sealed record InspectedTerm(string Term, int DocumentFrequency, long TotalTermFrequency);
