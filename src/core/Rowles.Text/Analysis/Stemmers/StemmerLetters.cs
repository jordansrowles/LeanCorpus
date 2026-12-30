using System.Collections.Frozen;
using System.Text;

namespace Rowles.LeanCorpus.Analysis.Stemmers;

/// <summary>
/// The letter changes that the Snowball stemmers make anywhere in a word, without removing endings.
/// A wildcard literal needs them, because the index holds stems and half a word cannot be stemmed.
/// </summary>
/// <remarks>All methods expect lower-cased input, as the stemmers do.</remarks>
internal static class StemmerLetters
{
    private const string GermanVowels = "aeiouyäöü";

    /// <summary>Follows <c>prelude</c> and <c>postlude</c> of <c>german.sbl</c>.</summary>
    internal static string German(ReadOnlySpan<char> word)
    {
        // Snowball marks u and y between vowels in upper case, so that "neue" does not count as "ne" + "ue".
        char[] marked = word.ToArray();
        for (int i = 1; i < marked.Length - 1; i++)
        {
            if (marked[i] is 'u' or 'y' && GermanVowels.Contains(marked[i - 1]) && GermanVowels.Contains(marked[i + 1]))
                marked[i] = char.ToUpperInvariant(marked[i]);
        }

        var folded = new StringBuilder(marked.Length + 2);
        for (int i = 0; i < marked.Length; i++)
        {
            char next = i + 1 < marked.Length ? marked[i + 1] : '\0';
            switch (marked[i])
            {
                case 'ß':
                    folded.Append("ss");
                    break;
                case 'a' or 'o' or 'u' when next == 'e':
                    folded.Append(marked[i]);
                    i++;
                    break;
                case 'q' when next == 'u':
                    folded.Append("qu");
                    i++;
                    break;
                case 'ä':
                    folded.Append('a');
                    break;
                case 'ö':
                    folded.Append('o');
                    break;
                case 'ü' or 'U':
                    folded.Append('u');
                    break;
                case 'Y':
                    folded.Append('y');
                    break;
                default:
                    folded.Append(marked[i]);
                    break;
            }
        }
        return folded.ToString();
    }

    /// <summary>Follows <c>postlude</c> of <c>spanish.sbl</c>, which keeps <c>ü</c> and <c>ñ</c>.</summary>
    internal static string Spanish(ReadOnlySpan<char> word) => Replace(word, "áéíóú", "aeiou");

    /// <summary>Follows <c>prelude</c> of <c>italian.sbl</c>, which turns acute accents into grave ones.</summary>
    internal static string Italian(ReadOnlySpan<char> word) => Replace(word, "áéíóú", "àèìòù");

    /// <summary>Follows the first step of <c>russian.sbl</c>.</summary>
    internal static string Russian(ReadOnlySpan<char> word) => Replace(word, "ё", "е");

    /// <summary>
    /// Follows <c>tolower</c> of <c>greek.sbl</c>. Snowball 3.2.0 makes <c>η</c> of <c>ϊ</c> and <c>ΐ</c>, a known mistake
    /// (snowballstem/snowball#340). Folded text has neither letter.
    /// </summary>
    internal static string Greek(ReadOnlySpan<char> word) => Replace(word, "άέήίόύώΐΰϊϋς", "αεηιουωηυηυσ");

    /// <summary>Follows <c>norm</c> of <c>romanian.sbl</c>, which writes the older cedilla letters with a comma.</summary>
    internal static string Romanian(ReadOnlySpan<char> word) => Replace(word, "şţ", "șț");

    /// <summary>
    /// Follows <c>Normalize_pre</c> and <c>Normalize_post</c> of <c>arabic.sbl</c>. A hamza at the end of a stem
    /// becomes a bare hamza there, but the end of a literal is seldom the end of a stem, so it is treated
    /// like every other hamza here.
    /// </summary>
    internal static string Arabic(ReadOnlySpan<char> word)
    {
        var normalised = new StringBuilder(word.Length + 2);
        foreach (char letter in word)
        {
            if (letter is (>= '\u064B' and <= '\u0652') or '\u0640')
                continue; // Vowel marks and the stretching character.
            if (letter is >= '\u0660' and <= '\u0669')
                normalised.Append((char)('0' + (letter - '\u0660')));
            else if (letter is >= '\uFE80' and <= '\uFEFC')
                normalised.Append(ArabicShapes[letter]);
            else
                normalised.Append(letter);
        }

        return normalised
            .Replace('\u0623', '\u0627') // Alef with hamza above, with hamza below and with madda.
            .Replace('\u0625', '\u0627')
            .Replace('\u0622', '\u0627')
            .Replace('\u0624', '\u0648') // Waw with hamza.
            .Replace('\u0626', '\u064A') // Yeh with hamza.
            .ToString();
    }

    /// <summary>The letters behind the position-dependent shapes U+FE80 to U+FEFC.</summary>
    private static readonly FrozenDictionary<char, string> ArabicShapes = BuildArabicShapes();

    private static FrozenDictionary<char, string> BuildArabicShapes()
    {
        var shapes = new Dictionary<char, string>();
        char shape = '\uFE80';
        // Each letter with its number of shapes, in code point order.
        foreach (var (letter, count) in new (string Letter, int Count)[]
        {
            ("\u0621", 1), ("\u0622", 2), ("\u0623", 2), ("\u0624", 2), ("\u0625", 2), ("\u0626", 4), ("\u0627", 2),
            ("\u0628", 4), ("\u0629", 2), ("\u062A", 4), ("\u062B", 4), ("\u062C", 4), ("\u062D", 4), ("\u062E", 4),
            ("\u062F", 2), ("\u0630", 2), ("\u0631", 2), ("\u0632", 2), ("\u0633", 4), ("\u0634", 4), ("\u0635", 4),
            ("\u0636", 4), ("\u0637", 4), ("\u0638", 4), ("\u0639", 4), ("\u063A", 4), ("\u0641", 4), ("\u0642", 4),
            ("\u0643", 4), ("\u0644", 4), ("\u0645", 4), ("\u0646", 4), ("\u0647", 4), ("\u0648", 2), ("\u0649", 2),
            ("\u064A", 4), ("\u0644\u0622", 2), ("\u0644\u0623", 2), ("\u0644\u0625", 2), ("\u0644\u0627", 2),
        })
        {
            for (int i = 0; i < count; i++)
                shapes.Add(shape++, letter);
        }
        return shapes.ToFrozenDictionary();
    }

    private static string Replace(ReadOnlySpan<char> word, string from, string to) =>
        string.Create(word.Length, new LetterChange(word, from, to), static (output, change) =>
        {
            change.Word.CopyTo(output);
            for (int i = 0; i < change.From.Length; i++)
                output.Replace(change.From[i], change.To[i]);
        });

    private readonly ref struct LetterChange(ReadOnlySpan<char> word, string from, string to)
    {
        public ReadOnlySpan<char> Word { get; } = word;
        public string From { get; } = from;
        public string To { get; } = to;
    }
}
