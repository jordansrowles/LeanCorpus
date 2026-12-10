namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Opens a point-in-time search session.</summary>
/// <param name="KeepAlive">How long the session stays open after each use; the server default when omitted.</param>
public sealed record OpenSearchSessionRequest(TimeSpan? KeepAlive = null);
