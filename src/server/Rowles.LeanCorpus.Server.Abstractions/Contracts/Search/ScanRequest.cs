namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Requests every match of a query from one point-in-time snapshot, delivered in batches.</summary>
/// <param name="Query">Query to match.</param>
/// <param name="BatchSize">Hits per batch, bounded by the server's maximum scan batch size.</param>
/// <param name="Sort">Stable sort order. Defaults to <c>_id</c> ascending; <c>_id</c> is always appended as the tiebreaker.</param>
/// <param name="SearchAfter">Cursor from a previous batch to resume after. A resumed scan reads a fresh snapshot.</param>
/// <param name="IncludeDocuments">Whether hits carry their stored source document.</param>
public sealed record ScanRequest(
    QueryDefinition Query,
    int BatchSize = 500,
    IReadOnlyList<SortDefinition>? Sort = null,
    IReadOnlyList<object?>? SearchAfter = null,
    bool IncludeDocuments = true);
