using System.Runtime.CompilerServices;
using System.Text;

namespace Rowles.LeanCorpus.Search;

/// <summary>
/// Computes Levenshtein edit distance between two strings or UTF-8 byte spans.
/// Uses a single-row DP approach with stackalloc for short strings. In strings a letter is a Unicode character (a scalar
/// value), so one that takes two UTF-16 characters, such as an emoji, counts once.
/// </summary>
public static class LevenshteinDistance
{
    /// <summary>Computes the Levenshtein edit distance between two character spans.</summary>
    /// <param name="a">The first string as a span.</param>
    /// <param name="b">The second string as a span.</param>
    /// <returns>The minimum number of single-letter edits (insertions, deletions, substitutions) to transform <paramref name="a"/> into <paramref name="b"/>.</returns>
    public static int Compute(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
        => HasSurrogates(a) || HasSurrogates(b)
            ? Compute<int>(ReadLetters(a), ReadLetters(b))
            : Compute<char>(a, b);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Compute<T>(ReadOnlySpan<T> a, ReadOnlySpan<T> b) where T : unmanaged, IEquatable<T>
    {
        if (a.IsEmpty) return b.Length;
        if (b.IsEmpty) return a.Length;

        // Ensure a is the shorter one to minimise buffer size
        if (a.Length > b.Length)
        {
            var tmp = a;
            a = b;
            b = tmp;
        }

        int aLen = a.Length;
        int bLen = b.Length;

        Span<int> row = aLen + 1 <= 256
            ? stackalloc int[aLen + 1]
            : new int[aLen + 1];

        for (int i = 0; i <= aLen; i++)
            row[i] = i;

        for (int j = 1; j <= bLen; j++)
        {
            int prev = row[0];
            row[0] = j;

            for (int i = 1; i <= aLen; i++)
            {
                int cost = a[i - 1].Equals(b[j - 1]) ? 0 : 1;
                int current = Math.Min(
                    Math.Min(row[i] + 1, row[i - 1] + 1),
                    prev + cost);
                prev = row[i];
                row[i] = current;
            }
        }

        return row[aLen];
    }

    /// <summary>
    /// Bounded Levenshtein: returns the edit distance if ≤ maxEdits, otherwise returns maxEdits + 1.
    /// Early-terminates rows where the minimum value exceeds the threshold.
    /// </summary>
    public static int ComputeBounded(ReadOnlySpan<char> a, ReadOnlySpan<char> b, int maxEdits)
        => HasSurrogates(a) || HasSurrogates(b)
            ? ComputeBounded<int>(ReadLetters(a), ReadLetters(b), maxEdits)
            : ComputeBounded<char>(a, b, maxEdits);

    /// <summary>Whether a string may hold a letter that takes two characters.</summary>
    internal static bool HasSurrogates(ReadOnlySpan<char> text) => text.ContainsAnyInRange('\uD800', '\uDFFF');

    private static int[] ReadLetters(ReadOnlySpan<char> text)
    {
        var letters = new int[text.Length];
        int count = 0;
        foreach (Rune letter in text.EnumerateRunes())
            letters[count++] = letter.Value;
        return letters[..count];
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ComputeBounded<T>(ReadOnlySpan<T> a, ReadOnlySpan<T> b, int maxEdits) where T : unmanaged, IEquatable<T>
    {
        if (a.IsEmpty) return b.Length <= maxEdits ? b.Length : maxEdits + 1;
        if (b.IsEmpty) return a.Length <= maxEdits ? a.Length : maxEdits + 1;
        if (Math.Abs(a.Length - b.Length) > maxEdits) return maxEdits + 1;

        if (a.Length > b.Length)
        {
            var tmp = a;
            a = b;
            b = tmp;
        }

        int aLen = a.Length;
        int bLen = b.Length;

        Span<int> row = aLen + 1 <= 256
            ? stackalloc int[aLen + 1]
            : new int[aLen + 1];

        for (int i = 0; i <= aLen; i++)
            row[i] = i;

        for (int j = 1; j <= bLen; j++)
        {
            int prev = row[0];
            row[0] = j;
            int rowMin = j;

            for (int i = 1; i <= aLen; i++)
            {
                int cost = a[i - 1].Equals(b[j - 1]) ? 0 : 1;
                int current = Math.Min(
                    Math.Min(row[i] + 1, row[i - 1] + 1),
                    prev + cost);
                prev = row[i];
                row[i] = current;
                if (current < rowMin) rowMin = current;
            }

            if (rowMin > maxEdits) return maxEdits + 1;
        }

        return row[aLen] <= maxEdits ? row[aLen] : maxEdits + 1;
    }

    /// <summary>
    /// Computes Levenshtein edit distance on raw byte spans. Only valid for ASCII text
    /// where each byte is one character.
    /// Returns -1 when it meets a byte that is not ASCII. It does not look at every byte: when one span is empty, the
    /// result is the length of the other.
    /// </summary>
    public static int ComputeAscii(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.IsEmpty) return b.Length;
        if (b.IsEmpty) return a.Length;

        if (a.Length > b.Length)
        {
            var tmp = a;
            a = b;
            b = tmp;
        }

        int aLen = a.Length;
        int bLen = b.Length;

        Span<int> row = aLen + 1 <= 256
            ? stackalloc int[aLen + 1]
            : new int[aLen + 1];

        for (int i = 0; i <= aLen; i++)
            row[i] = i;

        for (int j = 1; j <= bLen; j++)
        {
            int prev = row[0];
            row[0] = j;
            byte bj = b[j - 1];
            if (bj >= 0x80) return -1;

            for (int i = 1; i <= aLen; i++)
            {
                byte ai = a[i - 1];
                if (ai >= 0x80) return -1;
                int cost = ai == bj ? 0 : 1;
                int current = Math.Min(
                    Math.Min(row[i] + 1, row[i - 1] + 1),
                    prev + cost);
                prev = row[i];
                row[i] = current;
            }
        }

        return row[aLen];
    }

    /// <summary>
    /// Bounded ASCII Levenshtein: returns the edit distance if ≤ maxEdits, otherwise returns maxEdits + 1.
    /// Returns -1 when it meets a byte that is not ASCII. It does not look at every byte: it can stop earlier when one span
    /// is empty, or the distance is already over <paramref name="maxEdits"/>.
    /// </summary>
    public static int ComputeAsciiBounded(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int maxEdits)
    {
        if (a.IsEmpty) return b.Length <= maxEdits ? b.Length : maxEdits + 1;
        if (b.IsEmpty) return a.Length <= maxEdits ? a.Length : maxEdits + 1;
        if (Math.Abs(a.Length - b.Length) > maxEdits) return maxEdits + 1;

        if (a.Length > b.Length)
        {
            var tmp = a;
            a = b;
            b = tmp;
        }

        int aLen = a.Length;
        int bLen = b.Length;

        Span<int> row = aLen + 1 <= 256
            ? stackalloc int[aLen + 1]
            : new int[aLen + 1];

        for (int i = 0; i <= aLen; i++)
            row[i] = i;

        for (int j = 1; j <= bLen; j++)
        {
            int prev = row[0];
            row[0] = j;
            byte bj = b[j - 1];
            if (bj >= 0x80) return -1;
            int rowMin = j;

            for (int i = 1; i <= aLen; i++)
            {
                byte ai = a[i - 1];
                if (ai >= 0x80) return -1;
                int cost = ai == bj ? 0 : 1;
                int current = Math.Min(
                    Math.Min(row[i] + 1, row[i - 1] + 1),
                    prev + cost);
                prev = row[i];
                row[i] = current;
                if (current < rowMin) rowMin = current;
            }

            if (rowMin > maxEdits) return maxEdits + 1;
        }

        return row[aLen] <= maxEdits ? row[aLen] : maxEdits + 1;
    }
}
