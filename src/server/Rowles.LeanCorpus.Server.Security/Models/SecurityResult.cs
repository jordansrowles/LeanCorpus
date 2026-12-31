namespace Rowles.LeanCorpus.Server.Security.Models;

/// <summary>The outcome of a security operation.</summary>
public sealed record SecurityResult(bool Succeeded, string? Error = null)
{
    internal static SecurityResult Ok { get; } = new(true);

    internal static SecurityResult Fail(string error) => new(false, error);
}
