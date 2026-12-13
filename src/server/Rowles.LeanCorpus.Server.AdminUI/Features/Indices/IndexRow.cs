namespace Rowles.LeanCorpus.Server.AdminUI.Features.Indices;

/// <summary>One index in the index list.</summary>
/// <param name="Name">Index name.</param>
/// <param name="DocumentCount">Live documents.</param>
/// <param name="DeletedDocumentCount">Deleted documents not yet merged away.</param>
/// <param name="SegmentCount">Segments.</param>
/// <param name="StorageBytes">Bytes on disk.</param>
/// <param name="CommitGeneration">Latest commit generation.</param>
/// <param name="CreatedUtc">When the index was created.</param>
/// <param name="StatisticsAvailable">Whether the statistics were read; when false the counts come from the summary only.</param>
public sealed record IndexRow(
    string Name,
    long DocumentCount,
    long DeletedDocumentCount,
    int SegmentCount,
    long StorageBytes,
    long CommitGeneration,
    DateTimeOffset CreatedUtc,
    bool StatisticsAvailable);
