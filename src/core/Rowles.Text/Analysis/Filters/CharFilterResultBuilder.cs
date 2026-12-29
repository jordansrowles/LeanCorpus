using System.Text;

namespace Rowles.LeanCorpus.Analysis.Filters;

internal sealed class CharFilterResultBuilder
{
    private readonly int _inputLength;

    // Bit i is set when offset i is between the two halves of a character outside the basic plane. Null if there is none.
    private readonly System.Collections.BitArray? _insideCharacter;
    private readonly StringBuilder _text;
    private List<int>? _sourceStartOffsets;
    private List<int>? _sourceEndOffsets;

    public CharFilterResultBuilder(ReadOnlySpan<char> input)
    {
        _inputLength = input.Length;
        _text = new StringBuilder(input.Length);
        if (!input.ContainsAnyInRange('\uD800', '\uDFFF'))
            return;

        _insideCharacter = new System.Collections.BitArray(input.Length + 1);
        for (int i = 1; i < input.Length; i++)
        {
            if (char.IsSurrogatePair(input[i - 1], input[i]))
                _insideCharacter[i] = true;
        }
    }

    public void AppendUnchanged(ReadOnlySpan<char> text, int sourceStart)
    {
        ValidateSourceRange(sourceStart, text.Length);
        _text.Append(text);
        if (_sourceStartOffsets is null)
            return;

        for (int i = 0; i < text.Length; i++)
        {
            _sourceStartOffsets.Add(sourceStart + i);
            _sourceEndOffsets!.Add(sourceStart + i + 1);
        }
    }

    public void AppendReplacement(ReadOnlySpan<char> replacement, int sourceStart, int sourceLength)
    {
        ValidateSourceRange(sourceStart, sourceLength);
        // Replaced text with a character of two halves needs its own offsets, even when the length stays the same.
        if (_sourceStartOffsets is null && (replacement.Length != sourceLength || HoldsPairedHalf(sourceStart, sourceLength)))
            InitialiseIdentityPrefix(replacement.Length);

        _text.Append(replacement);
        if (_sourceStartOffsets is null)
            return;

        for (int i = 0; i < replacement.Length; i++)
        {
            int start = sourceStart + (int)((long)i * sourceLength / replacement.Length);
            int end = sourceStart + (int)((long)(i + 1) * sourceLength / replacement.Length);
            // Every part of the replacement comes from at least one whole character.
            if (sourceLength > 0)
                end = Math.Max(end, start + 1);
            if (_insideCharacter?[start] == true)
                start--;
            if (_insideCharacter?[end] == true)
                end++;
            _sourceStartOffsets.Add(start);
            _sourceEndOffsets!.Add(end);
        }
    }

    private bool HoldsPairedHalf(int sourceStart, int sourceLength)
    {
        if (_insideCharacter is null)
            return false;
        for (int offset = sourceStart; offset <= sourceStart + sourceLength; offset++)
        {
            if (_insideCharacter[offset])
                return true;
        }

        return false;
    }

    public CharFilterResult Build()
    {
        string text = _text.ToString();
        if (_sourceStartOffsets is null)
        {
            if (text.Length != _inputLength)
                throw new InvalidOperationException("An unchanged char-filter result must preserve the input length.");
            return new CharFilterResult(text, OffsetCorrectionMap.Identity(_inputLength));
        }

        if (_sourceStartOffsets.Count != text.Length || _sourceEndOffsets!.Count != text.Length)
            throw new InvalidOperationException("The char-filter correction map does not cover every output code unit.");

        return new CharFilterResult(
            text,
            OffsetCorrectionMap.CreateOwned(_inputLength, _sourceStartOffsets.ToArray(), _sourceEndOffsets.ToArray()));
    }

    private void InitialiseIdentityPrefix(int replacementLength)
    {
        int prefixLength = _text.Length;
        _sourceStartOffsets = new List<int>(prefixLength + replacementLength);
        _sourceEndOffsets = new List<int>(prefixLength + replacementLength);
        for (int i = 0; i < prefixLength; i++)
        {
            _sourceStartOffsets.Add(i);
            _sourceEndOffsets.Add(i + 1);
        }
    }

    private void ValidateSourceRange(int sourceStart, int sourceLength)
    {
        if (sourceStart < 0 || sourceLength < 0 || sourceStart > _inputLength - sourceLength)
            throw new ArgumentOutOfRangeException(nameof(sourceStart));
    }
}
