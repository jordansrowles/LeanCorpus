namespace Rowles.LeanCorpus.Server.AdminUI.Features.Search;

/// <summary>
/// Delimiters the Admin UI asks the server to put around highlighted terms instead of HTML tags.
/// </summary>
/// <remarks>
/// Highlight fragments are not HTML-encoded, so rendering them as markup would let stored document text inject
/// elements. The UI replaces any requested tags with these private-use characters, splits fragments on them and
/// renders plain text with UI-created <c>mark</c> elements. Text that happens to contain the characters renders as
/// text, never as markup.
/// </remarks>
public static class HighlightMarkers
{
    /// <summary>Inserted before each highlighted term.</summary>
    public const string Open = "";

    /// <summary>Inserted after each highlighted term.</summary>
    public const string Close = "";

    /// <summary>Most segments one fragment is split into.</summary>
    internal const int MaximumSegments = 512;

    /// <summary>Splits a fragment into text segments, each marked as highlighted or not.</summary>
    /// <remarks>Unbalanced markers are treated as plain text; output is bounded by <see cref="MaximumSegments"/>.</remarks>
    public static IReadOnlyList<(string Text, bool Highlighted)> Split(string? fragment)
    {
        if (string.IsNullOrEmpty(fragment))
            return [];
        List<(string, bool)> segments = [];
        int position = 0;
        while (position < fragment.Length && segments.Count < MaximumSegments - 1)
        {
            int open = fragment.IndexOf(Open, position, StringComparison.Ordinal);
            if (open < 0)
                break;
            int close = fragment.IndexOf(Close, open + Open.Length, StringComparison.Ordinal);
            if (close < 0)
                break;
            if (open > position)
                segments.Add((Strip(fragment[position..open]), false));
            segments.Add((Strip(fragment[(open + Open.Length)..close]), true));
            position = close + Close.Length;
        }
        if (position < fragment.Length)
            segments.Add((Strip(fragment[position..]), false));
        return segments;
    }

    private static string Strip(string text) => text.Replace(Open, string.Empty, StringComparison.Ordinal).Replace(Close, string.Empty, StringComparison.Ordinal);
}
