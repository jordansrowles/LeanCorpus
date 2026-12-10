namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

/// <summary>One codec file of a segment and its format version.</summary>
public sealed record InspectedFile(string FileName, string CodecName, int? FormatVersion, int? CurrentFormatVersion);
