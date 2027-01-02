using System.Buffers;

namespace Rowles.LeanCorpus.Analysis.Folding;

/// <summary>A list of characters that starts on the stack and moves to a pooled array when it outgrows it.</summary>
internal ref struct FoldingBuffer(Span<char> initial)
{
    private Span<char> _characters = initial;
    private char[]? _rented;

    public int Length { get; private set; }

    public readonly ReadOnlySpan<char> Written => _characters[..Length];

    public void Append(char value)
    {
        if (Length == _characters.Length)
            Grow(1);
        _characters[Length++] = value;
    }

    public void Append(scoped ReadOnlySpan<char> values)
    {
        if (values.Length > _characters.Length - Length)
            Grow(values.Length);
        values.CopyTo(_characters[Length..]);
        Length += values.Length;
    }

    public void AppendCodePoint(int codePoint)
    {
        if (codePoint < 0x10000)
        {
            Append((char)codePoint);
            return;
        }
        Append((char)(0xD800 + ((codePoint - 0x10000) >> 10)));
        Append((char)(0xDC00 + ((codePoint - 0x10000) & 0x3FF)));
    }

    public void Clear() => Length = 0;

    public void Dispose()
    {
        if (_rented is not null)
            ArrayPool<char>.Shared.Return(_rented);
        _rented = null;
    }

    private void Grow(int more)
    {
        char[] larger = ArrayPool<char>.Shared.Rent(Math.Max(checked(Length + more), _characters.Length * 2));
        Written.CopyTo(larger);
        if (_rented is not null)
            ArrayPool<char>.Shared.Return(_rented);
        _characters = _rented = larger;
    }
}
