namespace Rowles.LeanCorpus.AdminUI.Models;

/// <summary>One row of the index list.</summary>
public sealed record IndexRow(string Name, long DocumentCount, long DeletedDocumentCount, int SegmentCount, long StorageBytes, long CommitGeneration, DateTimeOffset CreatedUtc);
