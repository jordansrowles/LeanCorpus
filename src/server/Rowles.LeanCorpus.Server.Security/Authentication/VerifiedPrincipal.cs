namespace Rowles.LeanCorpus.Server.Security.Authentication;

/// <summary>A verified API key.</summary>
public sealed record VerifiedPrincipal(string SubjectId, string DisplayName, string Role);
