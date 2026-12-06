namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>A format or integrity issue found in the inspected commit.</summary>
public sealed record InspectedIssue(string Severity, string Code, string Message, string? FileName);
