namespace Rowles.LeanCorpus.AdminUI.Models;

/// <summary>One on-disk segment.</summary>
public sealed record SegmentRow(string Name, long TotalSizeBytes, IReadOnlyDictionary<string, long> FileSizes);
