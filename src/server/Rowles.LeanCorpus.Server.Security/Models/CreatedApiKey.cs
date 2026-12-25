namespace Rowles.LeanCorpus.Server.Security.Models;

/// <summary>A newly created API key. <see cref="Key"/> is shown once and never stored.</summary>
public sealed record CreatedApiKey(ApiKeySummary Summary, string Key);
