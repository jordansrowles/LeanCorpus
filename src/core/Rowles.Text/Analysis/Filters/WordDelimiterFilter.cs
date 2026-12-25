using System.Text;
using Rowles.LeanCorpus.Analysis.Tokenisers;

namespace Rowles.LeanCorpus.Analysis.Filters;

/// <summary>
/// Splits compound tokens on word delimiters, case transitions, and
/// letter-digit boundaries.
/// </summary>
/// <remarks>
/// <para>For example, <c>"WiFi4Schools_test"</c> splits into
/// <c>"Wi"</c>, <c>"Fi"</c>, <c>"4"</c>, <c>"Schools"</c>, <c>"test"</c>.
/// With <see cref="CatenateWords"/> the filter also emits
/// <c>"WiFi"</c>, <c>"Schools"</c>, and <c>"WiFiSchools"</c>.
/// With <see cref="PreserveOriginal"/> the original token is emitted too.</para>
/// <para>Sub-tokens are emitted at the same position
/// (<c>positionIncrement == 0</c>) so downstream filters see them as
/// alternatives.</para>
/// </remarks>
public sealed class WordDelimiterFilter : ISpanTokenFilter
{
    private static readonly char[] DefaultDelimiters =
        ['-', '_', '.', '/', '\\', '&', '+', '#', ',', ';', ':'];

    private readonly char[] _delimiters;

    /// <summary>
    /// When true, word sub-tokens are emitted.
    /// </summary>
    public bool GenerateWordParts { get; init; } = true;

    /// <summary>
    /// When true, number sub-tokens are emitted.
    /// </summary>
    public bool GenerateNumberParts { get; init; } = true;

    /// <summary>
    /// When true, runs of word parts are concatenated and emitted.
    /// </summary>
    public bool CatenateWords { get; init; }

    /// <summary>
    /// When true, runs of number parts are concatenated and emitted.
    /// </summary>
    public bool CatenateNumbers { get; init; }

    /// <summary>
    /// When true, all word and number parts are concatenated and emitted.
    /// </summary>
    public bool CatenateAll { get; init; }

    /// <summary>
    /// When true, split on lowercase-to-uppercase transitions within a token.
    /// </summary>
    public bool SplitOnCaseChange { get; init; } = true;

    /// <summary>
    /// When true, split between letters and digits.
    /// </summary>
    public bool SplitOnNumerics { get; init; } = true;

    /// <summary>
    /// When true, strip trailing English possessives (<c>'s</c> or <c>'</c>)
    /// before splitting.
    /// </summary>
    public bool StemEnglishPossessive { get; init; } = true;

    /// <summary>
    /// When true, emit the original token text alongside the split parts.
    /// </summary>
    public bool PreserveOriginal { get; init; }

    /// <summary>
    /// Initialises a new <see cref="WordDelimiterFilter"/>.
    /// </summary>
    /// <param name="delimiters">
    /// Characters that act as word delimiters. Defaults to common punctuation.
    /// </param>
    public WordDelimiterFilter(char[]? delimiters = null)
    {
        _delimiters = delimiters ?? DefaultDelimiters;
    }

    /// <inheritdoc/>
    public void Apply(
        ReadOnlySpan<char> text,
        int startOffset,
        int endOffset,
        string type,
        int positionIncrement,
        byte[]? payload,
        ISpanTokenSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);

        var offsets = new PartOffsets(startOffset, endOffset, text.Length);
        ReadOnlySpan<char> working = text;

        // Strip trailing English possessive.
        if (StemEnglishPossessive && working.Length > 1)
        {
            if (working.EndsWith("'s".AsSpan()) || working.EndsWith("'S".AsSpan()))
            {
                working = working[..^2];
            }
            else if (working[^1] == '\'')
            {
                working = working[..^1];
            }
        }

        if (working.IsEmpty)
        {
            sink.Add(text, startOffset, endOffset, type, positionIncrement, payload);
            return;
        }

        // Build sub-token spans.
        var parts = new List<(int RelStart, int RelEnd, bool IsNumber)>();
        SplitIntoParts(working, parts);

        if (parts.Count == 0)
        {
            sink.Add(text, startOffset, endOffset, type, positionIncrement, payload);
            return;
        }

        bool emittedAny = false;
        var wordRunIndices = new List<int>(parts.Count);
        var numberRunIndices = new List<int>(parts.Count);

        for (int i = 0; i < parts.Count; i++)
        {
            var (relStart, relEnd, isNumber) = parts[i];

            if (isNumber)
            {
                if (GenerateNumberParts)
                {
                    EmitPart(working, relStart, relEnd, offsets,
                        emittedAny ? 0 : positionIncrement, sink);
                    emittedAny = true;
                }

                if (CatenateNumbers)
                    numberRunIndices.Add(i);
            }
            else
            {
                if (GenerateWordParts)
                {
                    EmitPart(working, relStart, relEnd, offsets,
                        emittedAny ? 0 : positionIncrement, sink);
                    emittedAny = true;
                }

                if (CatenateWords)
                    wordRunIndices.Add(i);
            }
        }

        // Flush concatenation runs.
        if (CatenateWords && wordRunIndices.Count > 1)
        {
            EmitCatenatedParts(working, parts, wordRunIndices, offsets,
                emittedAny ? 0 : positionIncrement, sink);
            emittedAny = true;
        }

        if (CatenateNumbers && numberRunIndices.Count > 1)
        {
            EmitCatenatedParts(working, parts, numberRunIndices, offsets,
                emittedAny ? 0 : positionIncrement, sink);
            emittedAny = true;
        }

        if (CatenateAll && parts.Count > 0)
        {
            var allIndices = new List<int>(parts.Count);
            for (int i = 0; i < parts.Count; i++)
                allIndices.Add(i);
            EmitCatenatedParts(working, parts, allIndices, offsets,
                emittedAny ? 0 : positionIncrement, sink);
            emittedAny = true;
        }

        if (PreserveOriginal)
        {
            sink.Add(text, startOffset, endOffset, type,
                emittedAny ? 0 : positionIncrement, payload);
            emittedAny = true;
        }

        // If nothing was emitted (all parts filtered), emit original.
        if (!emittedAny)
            sink.Add(text, startOffset, endOffset, type, positionIncrement, payload);
    }

    /// <summary>
    /// Places the parts of a token in the source text. A token that is longer than its place in the text, such as a
    /// synonym or a shingle, is not there character by character, so its parts get the offsets of the whole token.
    /// </summary>
    private readonly struct PartOffsets(int startOffset, int endOffset, int textLength)
    {
        private readonly bool _isSourceText = textLength <= endOffset - startOffset;

        public int Start(int relStart) => _isSourceText ? startOffset + relStart : startOffset;

        public int End(int relEnd) => _isSourceText ? startOffset + relEnd : endOffset;
    }

    private static void EmitPart(
        ReadOnlySpan<char> source, int relStart, int relEnd,
        PartOffsets offsets,
        int posInc, ISpanTokenSink sink)
    {
        sink.Add(source[relStart..relEnd], offsets.Start(relStart), offsets.End(relEnd),
            Token.DefaultType, posInc, null);
    }

    private static void EmitCatenatedParts(
        ReadOnlySpan<char> source,
        List<(int RelStart, int RelEnd, bool IsNumber)> parts,
        List<int> indices,
        PartOffsets offsets,
        int posInc,
        ISpanTokenSink sink)
    {
        if (indices.Count == 0) return;

        if (indices.Count == 1)
        {
            var (relStart, relEnd, _) = parts[indices[0]];
            EmitPart(source, relStart, relEnd, offsets, posInc, sink);
            return;
        }

        // Calculate total character length.
        int totalLen = 0;
        for (int j = 0; j < indices.Count; j++)
        {
            int i = indices[j];
            totalLen += parts[i].RelEnd - parts[i].RelStart;
        }

        char[]? rented = null;
        Span<char> buf = totalLen <= 256
            ? stackalloc char[totalLen]
            : (rented = System.Buffers.ArrayPool<char>.Shared.Rent(totalLen)).AsSpan(0, totalLen);

        int pos = 0;
        for (int j = 0; j < indices.Count; j++)
        {
            int i = indices[j];
            var (relStart, relEnd, _) = parts[i];
            var span = source[relStart..relEnd];
            span.CopyTo(buf[pos..]);
            pos += span.Length;
        }

        int absStart = offsets.Start(parts[indices[0]].RelStart);
        int absEnd = offsets.End(parts[indices[^1]].RelEnd);
        sink.Add(buf, absStart, absEnd, Token.DefaultType, posInc, null);

        if (rented is not null)
            System.Buffers.ArrayPool<char>.Shared.Return(rented);
    }

    private void SplitIntoParts(
        ReadOnlySpan<char> text,
        List<(int RelStart, int RelEnd, bool IsNumber)> parts)
    {
        parts.Clear();

        if (text.IsEmpty) return;

        int runStart = 0;
        int previousStart = 0;
        int uppercaseRun = 0;
        CharKind previousKind = CharKind.Delimiter;
        for (int index = 0; index < text.Length;)
        {
            CharKind kind = ClassifyAt(text, index, out int width);
            if (kind == CharKind.Delimiter)
            {
                if (previousKind != CharKind.Delimiter)
                    AddPart(parts, runStart, index, previousKind == CharKind.Digit);
                runStart = index + width;
            }
            else if (previousKind == CharKind.Delimiter)
            {
                runStart = index;
            }
            else if (kind != previousKind)
            {
                if (SplitOnNumerics && (previousKind == CharKind.Digit || kind == CharKind.Digit) ||
                    SplitOnCaseChange && previousKind == CharKind.Lower && kind == CharKind.Upper)
                {
                    AddPart(parts, runStart, index, previousKind == CharKind.Digit);
                    runStart = index;
                }
                else if (SplitOnCaseChange && previousKind == CharKind.Upper &&
                    kind == CharKind.Lower && uppercaseRun > 1)
                {
                    AddPart(parts, runStart, previousStart, false);
                    runStart = previousStart;
                }
            }

            uppercaseRun = kind == CharKind.Upper
                ? (previousKind == CharKind.Upper ? uppercaseRun + 1 : 1)
                : 0;
            previousStart = index;
            previousKind = kind;
            index += width;
        }
        if (previousKind != CharKind.Delimiter && runStart < text.Length)
            AddPart(parts, runStart, text.Length, previousKind == CharKind.Digit);
    }

    private static void AddPart(
        List<(int, int, bool)> parts, int start, int end, bool isNumber)
    {
        if (end > start)
            parts.Add((start, end, isNumber));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private CharKind ClassifyAt(ReadOnlySpan<char> text, int index, out int width)
    {
        char value = text[index];
        if (value <= 0x7f)
        {
            width = 1;
            if (IsDelimiter(value)) return CharKind.Delimiter;
            if ((uint)(value - '0') <= 9) return CharKind.Digit;
            if ((uint)(value - 'A') <= 'Z' - 'A') return CharKind.Upper;
            return CharKind.Lower;
        }
        bool valid = UnicodeTokenisation.TryDecodeRuneAt(text, index, out Rune rune, out width);
        return Classify(value, valid, rune, width);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private CharKind Classify(char first, bool valid, Rune rune, int width)
    {
        if (width == 1 && IsDelimiter(first)) return CharKind.Delimiter;
        if (!valid) return CharKind.Lower;
        if (Rune.IsDigit(rune)) return CharKind.Digit;
        if (Rune.IsLower(rune)) return CharKind.Lower;
        if (Rune.IsUpper(rune)) return CharKind.Upper;
        return CharKind.Lower;
    }

    private bool IsDelimiter(char c)
    {
        foreach (char d in _delimiters)
            if (c == d) return true;
        return false;
    }

    private enum CharKind : byte
    {
        Delimiter,
        Digit,
        Lower,
        Upper
    }
}