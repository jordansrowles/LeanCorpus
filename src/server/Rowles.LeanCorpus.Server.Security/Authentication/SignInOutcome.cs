namespace Rowles.LeanCorpus.Server.Security.Authentication;

/// <summary>The outcome of a password sign-in.</summary>
/// <param name="Succeeded">Whether the user is now signed in.</param>
/// <param name="IsLockedOut">Whether the account is locked out after repeated failures.</param>
/// <param name="Role">The signed-in user's role.</param>
public sealed record SignInOutcome(bool Succeeded, bool IsLockedOut, string? Role);
