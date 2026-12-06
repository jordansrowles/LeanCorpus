namespace Rowles.LeanCorpus.DevOps.Documentation;

/// <summary>A changelog release stream: one package or product with its own version history.</summary>
/// <param name="Folder">The stream's folder below <c>changelog/</c>, with a trailing slash.</param>
/// <param name="Name">The heading and navigation name.</param>
/// <param name="Parent">The folder of the stream this one is listed under, or <see langword="null"/> for a top-level stream.</param>
internal sealed record ChangelogStream(string Folder, string Name, string? Parent = null);

/// <summary>
/// The changelog release streams, shared by navigation generation and static validation. Each page belongs
/// to exactly one stream: the one with the longest matching folder.
/// </summary>
internal static class ChangelogStreams
{
    /// <summary>The grouping folder for language packs below the Text stream. It is not a stream itself.</summary>
    public const string LanguagePackFolder = "text/langs/";

    /// <summary>The navigation name of the language-pack group within the Text stream.</summary>
    public const string LanguagePackGroupName = "Language packs";

    /// <summary>Every stream, in navigation order.</summary>
    public static IReadOnlyList<ChangelogStream> All { get; } =
    [
        new("engine/", "LeanCorpus"),
        new("di/", "LeanCorpus.DI"),
        new("options/", "LeanCorpus.Options"),
        new("text/", "Rowles.Text"),
        new("text/langs/zh/", "LeanCorpus.Chinese", "text/"),
        new("text/langs/ja/", "LeanCorpus.Japanese", "text/"),
        new("text/langs/ko/", "LeanCorpus.Korean", "text/"),
        new("text/langs/sea/", "LeanCorpus.SouthEastAsian", "text/"),
        new("server/", "Community Server"),
        new("devops/", "LeanCorpus DevOps"),
    ];

    /// <summary>
    /// Finds the stream that owns a page path relative to <c>changelog/</c>. A path below the language-pack
    /// folder that names no known pack has no owner, so it is not published as a Text release by mistake.
    /// </summary>
    public static ChangelogStream? Classify(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var path = relativePath.Replace('\\', '/');
        var owner = All
            .Where(stream => path.StartsWith(stream.Folder, StringComparison.OrdinalIgnoreCase))
            .MaxBy(static stream => stream.Folder.Length);
        if (owner is null) return null;
        var inPackFolder = path.StartsWith(LanguagePackFolder, StringComparison.OrdinalIgnoreCase);
        return inPackFolder && owner.Parent is null ? null : owner;
    }
}
