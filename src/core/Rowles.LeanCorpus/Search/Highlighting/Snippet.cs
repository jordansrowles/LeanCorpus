using System.Globalization;

namespace Rowles.LeanCorpus.Search.Highlighting;

/// <summary>Cuts a piece from a text and marks the matches in it.</summary>
internal static class Snippet
{
    private const string Ellipsis = "...";

    /// <summary>The start of a text without matches.</summary>
    internal static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        return text.Length <= maxLength ? text : string.Concat(text.AsSpan(0, CharacterStart(text, maxLength)), Ellipsis);
    }

    /// <summary>
    /// Where a piece with this match starts: with some text before the match, but no more than leaves room for all of it.
    /// </summary>
    internal static int WindowStart((int Start, int End) match, int maxLength)
        => Math.Max(0, match.Start - Math.Clamp(maxLength - (match.End - match.Start), 0, maxLength / 4));

    /// <summary>The piece with the most matches. They have to be in the order of their start.</summary>
    internal static (int Start, int End) FindWindow(string text, List<(int Start, int End)> matches, int maxLength)
    {
        int bestStart = 0;
        int bestEnd = Math.Min(text.Length, maxLength);
        int bestScore = 0;

        int right = 0;
        for (int left = 0; left < matches.Count; left++)
        {
            int windowStart = WindowStart(matches[left], maxLength);
            int windowEnd = Math.Min(text.Length, windowStart + maxLength);

            right = Math.Max(right, left);
            while (right < matches.Count && matches[right].Start >= windowStart && matches[right].End <= windowEnd)
                right++;

            int score = right - left;
            if (score > bestScore)
            {
                bestScore = score;
                bestStart = windowStart;
                bestEnd = windowEnd;
            }

            // The remaining matches cannot do better.
            if (matches.Count - left <= bestScore)
                break;
        }

        return (bestStart, bestEnd);
    }

    /// <summary>Copies a piece of the text with tags around the matches that are wholly inside it.</summary>
    internal static string Build(string text, List<(int Start, int End)> matches, (int Start, int End) window, string preTag, string postTag)
    {
        int start = CharacterStart(text, window.Start);
        if (start < window.Start)
            start += StringInfo.GetNextTextElementLength(text.AsSpan(start));
        int end = Math.Max(start, CharacterStart(text, window.End));

        // Room for a few tags. A text can have far more matches than the piece.
        var sb = new System.Text.StringBuilder(end - start + 4 * (preTag.Length + postTag.Length) + 2 * Ellipsis.Length);
        if (start > 0)
            sb.Append(Ellipsis);

        int lastEnd = start;
        foreach (var (matchStart, matchEnd) in matches)
        {
            if (matchStart >= end)
                break;
            if (matchStart < lastEnd || matchEnd > end)
                continue;

            sb.Append(text, lastEnd, matchStart - lastEnd);
            sb.Append(preTag);
            sb.Append(text, matchStart, matchEnd - matchStart);
            sb.Append(postTag);
            lastEnd = matchEnd;
        }

        sb.Append(text, lastEnd, end - lastEnd);
        if (end < text.Length)
            sb.Append(Ellipsis);

        return sb.ToString();
    }

    /// <summary>
    /// The start of the character, as a reader sees it, at an index. An emoji or a letter with accents can take
    /// several places in a string, and no piece starts or ends inside one.
    /// </summary>
    private static int CharacterStart(string text, int index)
    {
        if (index <= 0 || index >= text.Length)
            return Math.Clamp(index, 0, text.Length);

        // Text up to U+02FF never continues a character, apart from a line feed after a carriage return.
        const int LongestLookBack = 64;
        int from = index;
        while (from > 0 && index - from < LongestLookBack && (text[from] >= '\u0300' || text[from] == '\n'))
            from--;
        if (char.IsLowSurrogate(text[from]) && from > 0)
            from--;

        while (true)
        {
            int next = from + StringInfo.GetNextTextElementLength(text.AsSpan(from));
            if (next > index)
                return from;
            from = next;
        }
    }
}
