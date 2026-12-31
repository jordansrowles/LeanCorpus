namespace Rowles.LeanCorpus.Server.AdminUI.Features.Indices;

/// <summary>One segment of the index's current commit.</summary>
/// <param name="Name">Segment identifier.</param>
/// <param name="SizeBytes">Bytes on disk.</param>
/// <param name="DocumentCount">Documents, when the server reports them.</param>
/// <param name="LiveDocumentCount">Documents not deleted, when the server reports them.</param>
/// <param name="FileCount">Files belonging to the segment.</param>
/// <param name="Warnings">Format or codec warnings reported for the segment.</param>
public sealed record SegmentSummary(
    string Name,
    long SizeBytes,
    int? DocumentCount,
    int? LiveDocumentCount,
    int FileCount,
    IReadOnlyList<string> Warnings);
