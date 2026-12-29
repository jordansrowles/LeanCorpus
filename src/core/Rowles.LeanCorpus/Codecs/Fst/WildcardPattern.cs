using System.Text;

namespace Rowles.LeanCorpus.Codecs.Fst;

/// <summary>
/// The single interpretation of a wildcard pattern shared by every matching route: the FST automaton,
/// literal-prefix narrowing and <c>WildcardQuery.Matches</c>. <c>*</c> matches any sequence of
/// characters, <c>?</c> matches exactly one Unicode scalar value, and a backslash makes the next
/// character literal. A trailing backslash is a literal backslash.
/// </summary>
internal static class WildcardPattern
{
    internal enum TokenKind : byte
    {
        Literal,
        AnyScalar,
        AnySequence,
    }

    /// <summary>One pattern element; <see cref="Literal"/> holds the unescaped text of a literal run.</summary>
    internal readonly record struct Token(TokenKind Kind, string Literal, int RawEnd);

    /// <summary>Splits <paramref name="pattern"/> into literal runs and metacharacters.</summary>
    internal static List<Token> Tokenise(ReadOnlySpan<char> pattern)
    {
        var tokens = new List<Token>();
        var literal = new StringBuilder();
        int i = 0;
        while (i < pattern.Length)
        {
            char c = pattern[i];
            if (c is '*' or '?')
            {
                FlushLiteral(tokens, literal, i);
                tokens.Add(new Token(c == '*' ? TokenKind.AnySequence : TokenKind.AnyScalar, string.Empty, i + 1));
                i++;
                continue;
            }

            if (c == '\\')
            {
                if (i + 1 == pattern.Length)
                {
                    literal.Append('\\');
                    i++;
                    continue;
                }

                i++;
            }

            int width = ScalarWidth(pattern, i);
            literal.Append(pattern.Slice(i, width));
            i += width;
        }

        FlushLiteral(tokens, literal, pattern.Length);
        return tokens;
    }

    /// <summary>
    /// Returns the unescaped literal text every match must start with, and the raw pattern that follows it.
    /// </summary>
    internal static (string Prefix, string RawSuffix) SplitLeadingLiteral(string pattern)
    {
        var tokens = Tokenise(pattern);
        if (tokens.Count == 0 || tokens[0].Kind != TokenKind.Literal)
            return (string.Empty, pattern);
        return (tokens[0].Literal, pattern[tokens[0].RawEnd..]);
    }

    /// <summary>
    /// True when the pattern is a literal followed by one trailing <c>*</c>, so it is exactly a prefix query.
    /// </summary>
    internal static bool TryGetTrailingStarPrefix(string pattern, out string prefix)
    {
        var tokens = Tokenise(pattern);
        if (tokens.Count == 2 && tokens[0].Kind == TokenKind.Literal && tokens[1].Kind == TokenKind.AnySequence)
        {
            prefix = tokens[0].Literal;
            return true;
        }

        if (tokens.Count == 1 && tokens[0].Kind == TokenKind.AnySequence)
        {
            prefix = string.Empty;
            return true;
        }

        prefix = string.Empty;
        return false;
    }

    /// <summary>Returns a pattern that matches <paramref name="text"/> itself.</summary>
    internal static string Escape(string text)
        => text.AsSpan().IndexOfAny('*', '?', '\\') < 0
            ? text
            : text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("*", "\\*", StringComparison.Ordinal).Replace("?", "\\?", StringComparison.Ordinal);

    /// <summary>Encodes literal text as the UTF-8 bytes the term dictionary stores.</summary>
    internal static byte[] EncodeLiteral(string literal) => Encoding.UTF8.GetBytes(literal);

    /// <summary>Width in UTF-16 units of the scalar at <paramref name="index"/>: 2 for a surrogate pair.</summary>
    internal static int ScalarWidth(ReadOnlySpan<char> text, int index)
        => char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;

    private static void FlushLiteral(List<Token> tokens, StringBuilder literal, int rawEnd)
    {
        if (literal.Length == 0)
            return;
        tokens.Add(new Token(TokenKind.Literal, literal.ToString(), rawEnd));
        literal.Clear();
    }

    /// <summary>Tests whether a whole term matches the pattern, without building an automaton.</summary>
    internal static bool Matches(ReadOnlySpan<char> term, ReadOnlySpan<char> pattern)
    {
        int t = 0, p = 0;
        int starT = -1, starP = -1;

        while (t < term.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                starP = ++p;
                starT = t;
                continue;
            }

            if (p < pattern.Length && TryMatchElement(term, t, pattern, p, out int termWidth, out int patternWidth))
            {
                t += termWidth;
                p += patternWidth;
                continue;
            }

            if (starP >= 0)
            {
                // Retry after the star consumes one more whole scalar value.
                p = starP;
                starT += ScalarWidth(term, starT);
                t = starT;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
            p++;

        return p == pattern.Length;
    }

    private static bool TryMatchElement(
        ReadOnlySpan<char> term, int t, ReadOnlySpan<char> pattern, int p, out int termWidth, out int patternWidth)
    {
        termWidth = ScalarWidth(term, t);
        if (pattern[p] == '?')
        {
            patternWidth = 1;
            return true;
        }

        int literalStart = p;
        if (pattern[p] == '\\' && p + 1 < pattern.Length)
            literalStart = p + 1;

        int literalWidth = ScalarWidth(pattern, literalStart);
        patternWidth = literalStart - p + literalWidth;
        return literalWidth == termWidth && pattern.Slice(literalStart, literalWidth).SequenceEqual(term.Slice(t, termWidth));
    }
}
