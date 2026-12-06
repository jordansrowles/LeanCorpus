namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>
/// Re-ranks the top of a search with a second query. The first query selects and orders a window of hits; each hit's
/// final score is <c>QueryWeight * first score + RescoreQueryWeight * second score</c>, where the second score is zero
/// for hits the rescore query does not match.
/// </summary>
/// <param name="Query">The second-pass query, run only against the window.</param>
/// <param name="WindowSize">How many first-pass hits to re-rank; at least the requested size.</param>
/// <param name="QueryWeight">The weight of the first-pass score.</param>
/// <param name="RescoreQueryWeight">The weight of the second-pass score.</param>
public sealed record RescoreDefinition(QueryDefinition Query, int WindowSize = 50, float QueryWeight = 1f, float RescoreQueryWeight = 1f);
