namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>
/// A point-in-time search session. Searches and counts that name it read the same snapshot until it is closed or
/// expires, so search-after pages stay consistent while writes continue.
/// </summary>
/// <param name="SessionId">The opaque session identifier.</param>
/// <param name="IndexName">The index the session reads.</param>
/// <param name="CommitGeneration">The commit generation the session holds.</param>
/// <param name="ExpiresUtc">When the session closes unless it is used again.</param>
public sealed record SearchSessionResponse(string SessionId, string IndexName, long CommitGeneration, DateTimeOffset ExpiresUtc);
