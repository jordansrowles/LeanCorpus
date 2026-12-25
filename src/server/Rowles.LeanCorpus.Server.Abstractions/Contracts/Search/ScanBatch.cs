namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>One batch of a scan.</summary>
/// <param name="Hits">Hits in scan order.</param>
/// <param name="Cursor">Resume cursor after the last hit of this batch.</param>
public sealed record ScanBatch(IReadOnlyList<SearchHit> Hits, IReadOnlyList<object?> Cursor);
