namespace Rowles.LeanCorpus.Server.Security.Storage;

/// <summary>The persisted security state. Secrets are stored only as hashes.</summary>
internal sealed record SecurityDocument(int Version, IReadOnlyList<StoredUser> Users, IReadOnlyList<StoredApiKey> ApiKeys)
{
    internal const int CurrentVersion = 2;

    internal static SecurityDocument Empty { get; } = new(CurrentVersion, [], []);
}
