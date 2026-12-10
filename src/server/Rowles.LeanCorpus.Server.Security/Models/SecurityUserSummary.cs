namespace Rowles.LeanCorpus.Server.Security.Models;

/// <summary>A user as shown to administrators. Never carries secrets.</summary>
public sealed record SecurityUserSummary(string UserName, string Role, DateTimeOffset CreatedUtc, bool IsLockedOut);
