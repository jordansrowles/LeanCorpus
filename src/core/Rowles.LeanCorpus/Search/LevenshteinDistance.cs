using System.Text;

namespace Rowles.LeanCorpus.Search;

/// <summary>
/// Counts the edits between two strings or spans of ASCII bytes. An edit adds, removes or changes one letter, or swaps two
/// that are next to each other, and no letter is edited twice (the optimal string alignment distance). In strings a letter
/// is a Unicode character (a scalar value), so one that takes two UTF-16 characters, such as an emoji, counts once.
/// </summary>
public static class LevenshteinDistance
{
    /// <summary>Counts the edits between two strings.</summary>
    /// <param name="a">The first string as a span.</param>
    /// <param name="b">The second string as a span.</param>
    /// <returns>The smallest number of edits that turns <paramref name="a"/> into <paramref name="b"/>.</returns>
    public static int Compute(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
        => ComputeBounded(a, b, NoLimit);

    /// <summary>
    /// Returns the number of edits if it is at most <paramref name="maxEdits"/>, and otherwise
    /// <paramref name="maxEdits"/> + 1. It stops as soon as there are too many.
    /// </summary>
    /// <param name="a">The first string as a span.</param>
    /// <param name="b">The second string as a span.</param>
    /// <param name="maxEdits">The largest number of edits that matters.</param>
    public static int ComputeBounded(ReadOnlySpan<char> a, ReadOnlySpan<char> b, int maxEdits)
        => HasSurrogates(a) || HasSurrogates(b)
            ? Count<int>(ReadLetters(a), ReadLetters(b), maxEdits)
            : Count(a, b, maxEdits);

    /// <summary>
    /// Counts the edits between two spans of ASCII bytes. Returns -1 when one of them has another byte, unless the other
    /// span is empty: the result is then the length.
    /// </summary>
    /// <param name="a">The first text.</param>
    /// <param name="b">The second text.</param>
    public static int ComputeAscii(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
        => ComputeAsciiBounded(a, b, NoLimit);

    /// <summary>
    /// Returns the number of edits between two spans of ASCII bytes if it is at most <paramref name="maxEdits"/>, and
    /// otherwise <paramref name="maxEdits"/> + 1. Returns -1 when one of them has another byte, unless the lengths alone
    /// give the result: when one span is empty, or they differ by more than <paramref name="maxEdits"/>.
    /// </summary>
    /// <param name="a">The first text.</param>
    /// <param name="b">The second text.</param>
    /// <param name="maxEdits">The largest number of edits that matters.</param>
    public static int ComputeAsciiBounded(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int maxEdits)
    {
        bool lengthsDecide = a.IsEmpty || b.IsEmpty || Math.Abs(a.Length - b.Length) > maxEdits;
        return lengthsDecide || (Ascii.IsValid(a) && Ascii.IsValid(b)) ? Count(a, b, maxEdits) : -1;
    }

    /// <summary>Whether a string may hold a letter that takes two characters.</summary>
    internal static bool HasSurrogates(ReadOnlySpan<char> text) => text.ContainsAnyInRange('\uD800', '\uDFFF');

    // One more must still fit.
    private const int NoLimit = int.MaxValue - 1;

    private static int[] ReadLetters(ReadOnlySpan<char> text)
    {
        var letters = new int[text.Length];
        int count = 0;
        foreach (Rune letter in text.EnumerateRunes())
            letters[count++] = letter.Value;
        return letters[..count];
    }

    /// <summary>Fills the edit distance table row by row. A swap looks back two rows, so the last three are kept.</summary>
    private static int Count<T>(ReadOnlySpan<T> a, ReadOnlySpan<T> b, int maxEdits) where T : unmanaged, IEquatable<T>
    {
        // The rows are as long as the shorter one.
        if (a.Length > b.Length)
        {
            var longer = a;
            a = b;
            b = longer;
        }

        if (b.Length - a.Length > maxEdits)
            return maxEdits + 1;

        int width = a.Length + 1;
        Span<int> rows = width <= 128 ? stackalloc int[3 * width] : new int[3 * width];
        var beforeLast = rows[..width];
        var last = rows.Slice(width, width);
        var row = rows[(2 * width)..];
        for (int i = 0; i < width; i++)
            last[i] = i;

        for (int j = 1; j <= b.Length; j++)
        {
            T letter = b[j - 1];
            row[0] = j;
            int fewest = j;
            for (int i = 1; i < width; i++)
            {
                int edits = Math.Min(Math.Min(last[i], row[i - 1]) + 1, last[i - 1] + (a[i - 1].Equals(letter) ? 0 : 1));
                if (i > 1 && j > 1 && a[i - 2].Equals(letter) && a[i - 1].Equals(b[j - 2]))
                    edits = Math.Min(edits, beforeLast[i - 2] + 1);
                row[i] = edits;
                fewest = Math.Min(fewest, edits);
            }

            // No later row has fewer, not even after a swap: its first letter costs as much on its own.
            if (fewest > maxEdits)
                return maxEdits + 1;
            var next = beforeLast;
            beforeLast = last;
            last = row;
            row = next;
        }

        return Math.Min(last[^1], maxEdits + 1);
    }
}
