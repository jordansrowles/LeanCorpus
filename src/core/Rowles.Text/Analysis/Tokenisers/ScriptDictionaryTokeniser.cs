using System.Globalization;
using System.Text;

namespace Rowles.LeanCorpus.Analysis.Tokenisers;

/// <summary>A script written without spaces between words, segmented with a word list.</summary>
public enum DictionaryScript
{
    /// <summary>Thai (U+0E00 to U+0E7F).</summary>
    Thai,

    /// <summary>Lao (U+0E80 to U+0EFF).</summary>
    Lao,

    /// <summary>Myanmar, used for Burmese (U+1000 to U+109F, U+A9E0 to U+A9FF, U+AA60 to U+AA7F).</summary>
    Myanmar,

    /// <summary>Khmer (U+1780 to U+17FF, U+19E0 to U+19FF).</summary>
    Khmer,
}

/// <summary>
/// Segments one script with a word list, choosing the split that leaves the least text outside
/// dictionary words and then uses the fewest words. Text in other scripts is tokenised by word
/// boundaries.
/// </summary>
/// <remarks>
/// <para>Words never split a grapheme cluster: a boundary is not placed before a combining mark,
/// or after a Burmese virama or Khmer coeng. Consecutive characters that start no dictionary word
/// form one token. Digits of the script stay with the run; its punctuation separates runs.</para>
/// <para>The lexicon format is a UTF-8 word list, one word per line, with <c>#</c> comments, as
/// in the ICU break-iterator dictionaries the <c>Rowles.LeanCorpus.SouthEastAsian</c> pack
/// carries.</para>
/// </remarks>
public sealed class ScriptDictionaryTokeniser : IShareableSpanTokeniser
{
    private const int UnknownCost = 1 << 16;

    [ThreadStatic]
    private static Scratch? _scratch;

    private readonly ScriptWordList _words;

    /// <summary>Initialises a tokeniser for a script with the supplied words.</summary>
    /// <param name="script">The script to segment.</param>
    /// <param name="words">The script's words. Must contain at least one word.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="words"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="words"/> is empty.</exception>
    public ScriptDictionaryTokeniser(DictionaryScript script, IEnumerable<string> words)
        : this(ScriptWordList.Build(script, words))
    {
    }

    internal ScriptDictionaryTokeniser(ScriptWordList words)
    {
        _words = words;
    }

    /// <summary>Gets the script this tokeniser segments.</summary>
    public DictionaryScript Script => _words.Script;

    /// <summary>Gets the token type emitted for words of a script: <c>thai</c>, <c>lao</c>, <c>myanmar</c> or <c>khmer</c>.</summary>
    /// <param name="script">The script.</param>
    /// <returns>The token type.</returns>
    public static string GetTokenType(DictionaryScript script) => script switch
    {
        DictionaryScript.Thai => ThaiTokeniser.ThaiType,
        DictionaryScript.Lao => "lao",
        DictionaryScript.Myanmar => "myanmar",
        DictionaryScript.Khmer => "khmer",
        _ => throw new ArgumentOutOfRangeException(nameof(script)),
    };

    /// <summary>Loads a UTF-8 word list from a stream. The stream is not disposed.</summary>
    /// <param name="script">The script to segment.</param>
    /// <param name="stream">A readable stream containing the word list.</param>
    /// <returns>A tokeniser over the word list.</returns>
    public static ScriptDictionaryTokeniser FromStream(DictionaryScript script, Stream stream)
        => new(ScriptWordList.Load(script, stream));

    /// <summary>Loads a UTF-8 word list from a file.</summary>
    /// <param name="script">The script to segment.</param>
    /// <param name="path">Path to the word list.</param>
    /// <returns>A tokeniser over the word list.</returns>
    public static ScriptDictionaryTokeniser FromFile(DictionaryScript script, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = LexiconFiles.OpenRead(path);
        return FromStream(script, stream);
    }

    /// <summary>Returns whether a character belongs to a script's words (letters, marks and digits).</summary>
    internal static bool IsScriptLetter(DictionaryScript script, char value)
    {
        bool inRange = script switch
        {
            DictionaryScript.Thai => value is >= '฀' and <= '๿',
            DictionaryScript.Lao => value is >= '຀' and <= '໿',
            DictionaryScript.Myanmar => value is >= 'က' and <= '႟' or >= 'ꧠ' and <= '꧿' or >= 'ꩠ' and <= 'ꩿ',
            DictionaryScript.Khmer => value is >= 'ក' and <= '៿' or >= '᧠' and <= '᧿',
            _ => false,
        };

        return inRange && CharUnicodeInfo.GetUnicodeCategory(value) is
            UnicodeCategory.OtherLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.NonSpacingMark or
            UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or UnicodeCategory.DecimalDigitNumber or
            UnicodeCategory.Format;
    }

    /// <inheritdoc/>
    public void Tokenise(ReadOnlySpan<char> input, ISpanTokenSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var script = _words.Script;
        int i = 0;
        while (i < input.Length)
        {
            if (IsScriptLetter(script, input[i]))
            {
                int end = i + 1;
                while (end < input.Length && IsScriptLetter(script, input[end]))
                    end++;

                TokeniseRun(input, i, end, sink);
                i = end;
                continue;
            }

            int limit = i + 1;
            while (limit < input.Length && !IsScriptLetter(script, input[limit]))
                limit++;

            var other = input[..limit];
            while (i < limit)
                UnicodeTokenisation.TokeniseNonThaiSpan(other, sink, ref i);
        }
    }

    private void TokeniseRun(ReadOnlySpan<char> input, int start, int end, ISpanTokenSink sink)
    {
        int length = end - start;
        var scratch = _scratch ??= new Scratch();
        scratch.Ensure(length + 1);
        var unknown = scratch.Unknown;
        var count = scratch.Count;
        var next = scratch.Next;
        var known = scratch.Known;
        var table = _words.Words.Table;
        string type = GetTokenType(_words.Script);

        unknown[length] = 0;
        count[length] = 0;
        for (int position = length - 1; position >= 0; position--)
        {
            next[position] = -1;
            if (!IsBoundary(input, start, end, start + position))
                continue;

            long bestUnknown = long.MaxValue;
            int bestCount = int.MaxValue;
            int bestEnd = -1;
            bool bestKnown = false;

            var cursor = table.CreateCursor();
            for (int offset = position; offset < length; offset++)
            {
                if (!cursor.Move(input[start + offset]))
                    break;

                int wordEnd = offset + 1;
                if (!cursor.TryGetMatch(out _) || next[wordEnd] < 0 && wordEnd < length)
                    continue;

                Consider(unknown[wordEnd], count[wordEnd] + 1, wordEnd, known: true,
                    ref bestUnknown, ref bestCount, ref bestEnd, ref bestKnown);
            }

            int cluster = position + 1;
            while (cluster < length && !IsBoundary(input, start, end, start + cluster))
                cluster++;

            // An unknown cluster joins a following unknown token, so it adds no extra token then.
            int clusterCount = count[cluster] + (cluster < length && !known[cluster] ? 0 : 1);
            Consider(unknown[cluster] + (UnknownCost * (long)(cluster - position)), clusterCount, cluster, known: false,
                ref bestUnknown, ref bestCount, ref bestEnd, ref bestKnown);

            unknown[position] = bestUnknown;
            count[position] = bestCount;
            next[position] = bestEnd;
            known[position] = bestKnown;
        }

        int tokenStart = 0;
        for (int position = 0; position < length;)
        {
            int following = next[position];
            if (!known[position] && following < length && !known[following])
            {
                position = following;
                continue;
            }

            sink.Add(input.Slice(start + tokenStart, following - tokenStart), start + tokenStart, start + following, type);
            position = following;
            tokenStart = following;
        }
    }

    private static void Consider(
        long candidateUnknown,
        int candidateCount,
        int candidateEnd,
        bool known,
        ref long bestUnknown,
        ref int bestCount,
        ref int bestEnd,
        ref bool bestKnown)
    {
        if (candidateUnknown < bestUnknown
            || candidateUnknown == bestUnknown && candidateCount < bestCount
            || candidateUnknown == bestUnknown && candidateCount == bestCount && candidateEnd > bestEnd)
        {
            bestUnknown = candidateUnknown;
            bestCount = candidateCount;
            bestEnd = candidateEnd;
            bestKnown = known;
        }
    }

    private static bool IsBoundary(ReadOnlySpan<char> input, int start, int end, int position)
    {
        if (position <= start || position >= end)
            return true;

        char current = input[position];
        char previous = input[position - 1];
        if (previous is '္' or '្')
            return false;

        return CharUnicodeInfo.GetUnicodeCategory(current) is not
            (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format);
    }

    private sealed class Scratch
    {
        internal long[] Unknown = [];
        internal int[] Count = [];
        internal int[] Next = [];
        internal bool[] Known = [];

        internal void Ensure(int length)
        {
            if (Unknown.Length >= length)
                return;

            int size = Math.Max(64, Unknown.Length);
            while (size < length)
                size = checked(size * 2);
            Unknown = new long[size];
            Count = new int[size];
            Next = new int[size];
            Known = new bool[size];
        }
    }
}

/// <summary>A loaded word list for one script.</summary>
internal sealed class ScriptWordList
{
    private ScriptWordList(DictionaryScript script, LexiconWordTable<bool> words)
    {
        Script = script;
        Words = words;
    }

    internal DictionaryScript Script { get; }

    internal LexiconWordTable<bool> Words { get; }

    internal static ScriptWordList Load(DictionaryScript script, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var words = new List<string>(1 << 15);
        using var reader = LexiconFiles.OpenText(stream, new UTF8Encoding(false, true), leaveOpen: true);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var text = line.AsSpan().Trim().TrimStart('﻿').Trim();
            if (!text.IsEmpty && text[0] != '#')
                words.Add(text.ToString());
        }

        if (words.Count == 0)
            throw new InvalidDataException("The script word list contains no words.");
        return Build(script, words);
    }

    internal static ScriptWordList Build(DictionaryScript script, IEnumerable<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        if (!Enum.IsDefined(script))
            throw new ArgumentOutOfRangeException(nameof(script));

        var entries = new List<KeyValuePair<string, bool>>();
        foreach (string word in words)
        {
            if (!string.IsNullOrWhiteSpace(word))
                entries.Add(new(word.Trim(), true));
        }

        if (entries.Count == 0)
            throw new ArgumentException("The word list must contain at least one word.", nameof(words));

        return new ScriptWordList(script, LexiconWordTable<bool>.Build(entries));
    }
}
