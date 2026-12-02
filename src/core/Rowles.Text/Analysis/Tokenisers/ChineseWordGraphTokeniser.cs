using System.Globalization;
using System.Text;

namespace Rowles.LeanCorpus.Analysis.Tokenisers;

/// <summary>
/// Chinese word segmentation that picks the most probable path through the graph of dictionary
/// words, using word frequencies, as jieba does without its HMM for unknown words.
/// </summary>
/// <remarks>
/// <para>For each run of CJK ideographs, every dictionary word starting at each position is a
/// candidate, and the path whose words have the highest product of probabilities wins. A position
/// where no word starts yields a single character. Non-CJK text is tokenised by word boundaries,
/// as in <see cref="ChineseLexiconTokeniser"/>.</para>
/// <para>The lexicon format is jieba's <c>dict.txt</c>: UTF-8, one word per line, then a
/// frequency and an optional part-of-speech tag, separated by spaces. A missing frequency counts as
/// 1. Lines starting with <c>#</c> are ignored. Register the <c>Rowles.LeanCorpus.Chinese</c> pack
/// with <see cref="Analysers.AnalyserFactory.UseLexicon(string, Func{Stream}, string)"/> to use
/// this tokeniser for <c>zh</c>.</para>
/// </remarks>
public sealed class ChineseWordGraphTokeniser : IShareableSpanTokeniser
{
    /// <summary>Token type emitted for CJK ideograph tokens.</summary>
    public const string CjkType = CJKBigramTokeniser.CjkType;

    [ThreadStatic]
    private static Scratch? _scratch;

    private readonly ChineseWordGraph _graph;

    /// <summary>Initialises a tokeniser with words and their frequencies.</summary>
    /// <param name="words">Each word and its frequency. A word that appears twice keeps its last frequency.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="words"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when there are no words, or a frequency is negative.</exception>
    public ChineseWordGraphTokeniser(IEnumerable<KeyValuePair<string, long>> words)
        : this(ChineseWordGraph.Build(words))
    {
    }

    internal ChineseWordGraphTokeniser(ChineseWordGraph graph)
    {
        _graph = graph;
    }

    /// <summary>Loads a jieba-format dictionary from a stream. The stream is not disposed.</summary>
    /// <param name="stream">A readable stream containing the dictionary.</param>
    /// <returns>A tokeniser over the dictionary.</returns>
    public static ChineseWordGraphTokeniser FromStream(Stream stream)
        => new(ChineseWordGraph.Load(stream));

    /// <summary>Loads a jieba-format dictionary from a file.</summary>
    /// <param name="path">Path to the dictionary.</param>
    /// <returns>A tokeniser over the dictionary.</returns>
    public static ChineseWordGraphTokeniser FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = LexiconFiles.OpenRead(path);
        return FromStream(stream);
    }

    /// <inheritdoc/>
    public void Tokenise(ReadOnlySpan<char> input, ISpanTokenSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        int i = 0;
        while (i < input.Length)
        {
            int codePoint = CjkUnicode.DecodeCodePoint(input, i, out int charsConsumed);
            if (CjkUnicode.IsIdeograph(codePoint))
            {
                int runStart = i;
                i += charsConsumed;
                while (i < input.Length)
                {
                    int next = CjkUnicode.DecodeCodePoint(input, i, out int nextChars);
                    if (!CjkUnicode.IsIdeograph(next))
                        break;
                    i += nextChars;
                }

                TokeniseRun(input, runStart, i, sink);
            }
            else if (UnicodeTokenisation.IsLetterOrDigit(input, i, out int scalarLength))
            {
                int start = i;
                while (i < input.Length && UnicodeTokenisation.IsWordPart(input, i, out scalarLength))
                {
                    if (CjkUnicode.IsIdeograph(CjkUnicode.DecodeCodePoint(input, i, out _)))
                        break;
                    i += scalarLength;
                }

                sink.Add(input[start..i], start, i, UnicodeTokenisation.ClassifyTokenType(input[start..i]));
            }
            else
            {
                i += charsConsumed;
            }
        }
    }

    private void TokeniseRun(ReadOnlySpan<char> input, int start, int end, ISpanTokenSink sink)
    {
        int length = end - start;
        var scratch = _scratch ??= new Scratch();
        scratch.Ensure(length + 1);
        var score = scratch.Score;
        var next = scratch.Next;
        var table = _graph.Words.Table;
        var probabilities = _graph.Words.Values;

        score[length] = 0;
        for (int position = length - 1; position >= 0; position--)
        {
            if (char.IsLowSurrogate(input[start + position]) && position > 0 && char.IsHighSurrogate(input[start + position - 1]))
            {
                // Not a code point boundary, so no path reaches it.
                score[position] = double.NegativeInfinity;
                next[position] = -1;
                continue;
            }

            double best = double.NegativeInfinity;
            int bestEnd = -1;
            var cursor = table.CreateCursor();
            for (int offset = position; offset < length; offset++)
            {
                if (!cursor.Move(input[start + offset]))
                    break;
                if (!cursor.TryGetMatch(out int index))
                    continue;

                double probability = probabilities[index];
                int wordEnd = offset + 1;
                if (double.IsNaN(probability) || IsInsidePair(input, start, wordEnd, length))
                    continue;

                Consider(probability + score[wordEnd], wordEnd, ref best, ref bestEnd);
            }

            if (bestEnd < 0)
            {
                CjkUnicode.DecodeCodePoint(input, start + position, out int width);
                int single = Math.Min(position + width, length);
                Consider(_graph.UnknownProbability + score[single], single, ref best, ref bestEnd);
            }

            score[position] = best;
            next[position] = bestEnd;
        }

        for (int position = 0; position < length; position = next[position])
            sink.Add(input.Slice(start + position, next[position] - position), start + position, start + next[position], CjkType);
    }

    private static void Consider(double candidate, int candidateEnd, ref double best, ref int bestEnd)
    {
        // jieba takes the maximum (score, end) pair, so a tie goes to the longer word.
        if (candidate > best || (candidate == best && candidateEnd > bestEnd)) // NOSONAR: exact tie-break, as in jieba
        {
            best = candidate;
            bestEnd = candidateEnd;
        }
    }

    private static bool IsInsidePair(ReadOnlySpan<char> input, int start, int end, int length)
        => end < length && char.IsLowSurrogate(input[start + end]) && char.IsHighSurrogate(input[start + end - 1]);

    private sealed class Scratch
    {
        internal double[] Score = [];
        internal int[] Next = [];

        internal void Ensure(int length)
        {
            if (Score.Length >= length)
                return;

            int size = Math.Max(64, Score.Length);
            while (size < length)
                size = checked(size * 2);
            Score = new double[size];
            Next = new int[size];
        }
    }
}

/// <summary>A loaded jieba-format dictionary: words with natural-log probabilities.</summary>
internal sealed class ChineseWordGraph
{
    private ChineseWordGraph(LexiconWordTable<double> words, double unknownProbability)
    {
        Words = words;
        UnknownProbability = unknownProbability;
    }

    /// <summary>Each word's log probability, or NaN for a word with frequency 0.</summary>
    internal LexiconWordTable<double> Words { get; }

    /// <summary>The log probability of a character that starts no word (frequency 1).</summary>
    internal double UnknownProbability { get; }

    internal static ChineseWordGraph Load(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var entries = new List<KeyValuePair<string, long>>(1 << 16);
        using var reader = LexiconFiles.OpenText(stream, new UTF8Encoding(false, true), leaveOpen: true);
        string? line;
        int lineNumber = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            var text = line.AsSpan().Trim().TrimStart('﻿');
            if (text.IsEmpty || text[0] == '#')
                continue;

            int space = text.IndexOfAny(' ', '\t');
            if (space < 0)
            {
                entries.Add(new(text.ToString(), 1));
                continue;
            }

            var word = text[..space];
            var rest = text[(space + 1)..].TrimStart();
            int end = rest.IndexOfAny(' ', '\t');
            var frequencyText = end < 0 ? rest : rest[..end];
            if (!long.TryParse(frequencyText, NumberStyles.None, CultureInfo.InvariantCulture, out long frequency))
                throw new InvalidDataException($"Chinese dictionary line {lineNumber} has an invalid frequency.");

            entries.Add(new(word.ToString(), frequency));
        }

        if (entries.Count == 0)
            throw new InvalidDataException("The Chinese dictionary contains no words.");
        return Build(entries);
    }

    internal static ChineseWordGraph Build(IEnumerable<KeyValuePair<string, long>> words)
    {
        ArgumentNullException.ThrowIfNull(words);

        // jieba sums every line's frequency, including a repeated word, and keeps the last.
        long total = 0;
        var entries = new List<KeyValuePair<string, long>>();
        foreach (var (word, frequency) in words)
        {
            if (string.IsNullOrWhiteSpace(word))
                continue;
            if (frequency < 0)
                throw new ArgumentException($"The frequency of '{word}' is negative.", nameof(words));

            entries.Add(new(word.Trim(), frequency));
            total = checked(total + frequency);
        }

        if (entries.Count == 0)
            throw new ArgumentException("The dictionary must contain at least one word.", nameof(words));

        double logTotal = Math.Log(Math.Max(total, 1));
        var table = LexiconWordTable<long>.Build(entries).Map(frequency => frequency == 0 ? double.NaN : Math.Log(frequency) - logTotal);
        return new ChineseWordGraph(table, -logTotal);
    }
}
