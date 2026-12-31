namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>The number of matching documents and the commit generation that was counted.</summary>
public sealed record CountResponse(long Count, long CommitGeneration);
