namespace Rowles.LeanCorpus.DevOps.Documentation;

/// <summary>A changelog release stream: one package or product with its own version history.</summary>
/// <param name="Folder">The stream's folder below <c>changelog/</c>, with a trailing slash.</param>
/// <param name="Name">The heading and navigation name.</param>
/// <param name="Parent">The folder of the stream this one is listed under, or <see langword="null"/> for a top-level stream.</param>
internal sealed record ChangelogStream(string Folder, string Name, string? Parent = null);
