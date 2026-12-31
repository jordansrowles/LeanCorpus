using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rowles.LeanCorpus.Store;

public sealed unsafe partial class IndexInput // NOSONAR: S6640, reads mapped memory in place, without a copy.
{
    /// <summary>Reads and returns the next byte, advancing the position by one.</summary>
    /// <returns>The next byte in the stream.</returns>
    /// <exception cref="EndOfStreamException">Thrown if the end of the file has been reached.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte ReadByte()
    {
        using var operation = EnterReadScope();
        EnsureAvailable(_position, sizeof(byte));
        byte value = _ptr[_position];
        _position++;
        return value;
    }

    /// <summary>Reads and returns the next byte using a caller-supplied cursor, leaving <see cref="_position"/> untouched.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte ReadByte(ref long position)
    {
        using var operation = EnterReadScope();
        EnsureAvailable(position, sizeof(byte));
        byte value = _ptr[position];
        position++;
        return value;
    }

    /// <summary>Reads one little-endian packed integer without changing the shared cursor.</summary>
    internal ulong ReadPackedUnsigned(long packedDataOffset, int valueIndex, int bitsPerValue)
    {
        using var operation = EnterReadScope();
        return ReadPackedUnsignedUnderLease(packedDataOffset, valueIndex, bitsPerValue);
    }

    /// <summary>
    /// As <see cref="ReadPackedUnsigned"/>, for a caller that already owns a containing input, segment or query lease.
    /// </summary>
    internal ulong ReadPackedUnsignedUnderLease(long packedDataOffset, int valueIndex, int bitsPerValue)
    {
        if (packedDataOffset < 0)
            throw new ArgumentOutOfRangeException(nameof(packedDataOffset));
        if (valueIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(valueIndex));
        if ((uint)bitsPerValue > 64)
            throw new ArgumentOutOfRangeException(nameof(bitsPerValue));
        if (bitsPerValue == 0)
            return 0;

        long firstBit = checked((long)valueIndex * bitsPerValue);
        long byteOffset = checked(packedDataOffset + (firstBit >> 3));
        int bitOffset = (int)(firstBit & 7);
        int byteCount = (bitOffset + bitsPerValue + 7) >> 3;
        EnsureAvailable(byteOffset, byteCount);

        byte* start = _ptr + byteOffset;
        if (_length - byteOffset >= sizeof(ulong))
        {
            ulong value = BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(start, sizeof(ulong))) >> bitOffset;
            // A value of more than 56 bits can end in a ninth byte.
            if (byteCount > sizeof(ulong))
                value |= (ulong)start[sizeof(ulong)] << (64 - bitOffset);
            return bitsPerValue == 64 ? value : value & ((1UL << bitsPerValue) - 1);
        }

        // Too near the end of the file to read eight bytes.
        ulong last = 0;
        for (int i = 0; i < byteCount; i++)
            last |= (ulong)start[i] << (i * 8);
        return (last >> bitOffset) & ((1UL << bitsPerValue) - 1);
    }

    /// <summary>Copies bytes at an absolute input position into a caller-owned buffer without changing the shared cursor.</summary>
    internal void ReadBytesAt(long position, Span<byte> destination)
    {
        using var operation = EnterReadScope();
        EnsureAvailable(position, destination.Length);
        new ReadOnlySpan<byte>(_ptr + position, destination.Length).CopyTo(destination);
    }

    /// <summary>Copies bytes at an absolute input position without changing the shared cursor.</summary>
    internal byte[] ReadBytesAt(long position, int count)
    {
        using var operation = EnterReadScope();
        EnsureAvailable(position, count);
        var result = new byte[count];
        new ReadOnlySpan<byte>(_ptr + position, count).CopyTo(result);
        return result;
    }

    /// <summary>Reads the next byte and returns <see langword="true"/> if it is non-zero.</summary>
    /// <returns><see langword="true"/> if the byte is non-zero; otherwise, <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadBoolean()
    {
        return ReadByte() != 0;
    }

    /// <summary>Reads the next byte using a caller-supplied cursor and returns <see langword="true"/> if it is non-zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadBoolean(ref long position) => ReadByte(ref position) != 0;

    /// <summary>Reads exactly <paramref name="count"/> bytes and returns them as a new array.</summary>
    /// <param name="count">The number of bytes to read.</param>
    /// <returns>A new byte array containing the read bytes.</returns>
    /// <exception cref="EndOfStreamException">Thrown if fewer than <paramref name="count"/> bytes remain.</exception>
    public byte[] ReadBytes(int count)
    {
        using var operation = EnterReadScope();
        EnsureAvailable(_position, count);
        var result = new byte[count];
        new ReadOnlySpan<byte>(_ptr + _position, count).CopyTo(result);
        _position += count;
        return result;
    }

    /// <summary>Copies bytes into a caller-owned buffer without exposing mapped memory.</summary>
    internal void ReadBytes(Span<byte> destination)
    {
        using var operation = EnterReadScope();
        EnsureAvailable(_position, destination.Length);
        new ReadOnlySpan<byte>(_ptr + _position, destination.Length).CopyTo(destination);
        _position += destination.Length;
    }

    /// <summary>
    /// Returns a stable read-only span containing bytes from the current position.
    /// Advances the position by <paramref name="count"/> bytes. The returned data
    /// remains valid after this input is disposed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> ReadSpan(int count)
    {
        using var operation = EnterReadScope();
        EnsureAvailable(_position, count);
        var bytes = new byte[count];
        new ReadOnlySpan<byte>(_ptr + _position, count).CopyTo(bytes);
        _position += count;
        return bytes;
    }

    /// <summary>Copies bytes into <paramref name="destination"/> using a caller-supplied cursor.</summary>
    internal void ReadBytes(Span<byte> destination, scoped ref long position)
    {
        using var operation = EnterReadScope();
        EnsureAvailable(position, destination.Length);
        new ReadOnlySpan<byte>(_ptr + position, destination.Length).CopyTo(destination);
        position += destination.Length;
    }

    /// <summary>Stateless variant of <see cref="ReadSpan(int)"/> using a caller-supplied cursor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> ReadSpan(int count, scoped ref long position)
    {
        using var operation = EnterReadScope();
        EnsureAvailable(position, count);
        var bytes = new byte[count];
        new ReadOnlySpan<byte>(_ptr + position, count).CopyTo(bytes);
        position += count;
        return bytes;
    }

    /// <summary>
    /// Borrows a zero-copy span while the caller owns a containing input, segment or
    /// query lifetime lease. The span must not escape that operation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> BorrowSpan(int count)
    {
        EnsureAvailable(_position, count);
        var span = new ReadOnlySpan<byte>(_ptr + _position, count);
        _position += count;
        return span;
    }

    /// <summary>Stateless zero-copy borrowed-span variant.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> BorrowSpan(int count, scoped ref long position)
    {
        EnsureAvailable(position, count);
        var span = new ReadOnlySpan<byte>(_ptr + position, count);
        position += count;
        return span;
    }

    /// <summary>Reads a 32-bit signed integer written in little-endian byte order.</summary>
    /// <returns>The decoded <see cref="int"/> value.</returns>
    /// <exception cref="EndOfStreamException">Thrown if fewer than 4 bytes remain.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadInt32()
    {
        using var operation = EnterReadScope();
        EnsureAvailable(_position, sizeof(int));
        int value = Unsafe.ReadUnaligned<int>(_ptr + _position);
        _position += sizeof(int);
        return value;
    }

    /// <summary>Stateless variant of <see cref="ReadInt32()"/> using a caller-supplied cursor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadInt32(ref long position)
    {
        using var operation = EnterReadScope();
        EnsureAvailable(position, sizeof(int));
        int value = Unsafe.ReadUnaligned<int>(_ptr + position);
        position += sizeof(int);
        return value;
    }

    /// <summary>
    /// Bulk-reads <paramref name="count"/> int32 values into the destination span.
    /// Single bounds check for the entire block. Much faster than N × ReadInt32().
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ReadInt32Array(Span<int> dest, int count)
    {
        using var operation = EnterReadScope();
        int byteCount = EnsureArrayAvailable(_position, count, dest.Length, sizeof(int));

        new ReadOnlySpan<byte>(_ptr + _position, byteCount)
            .CopyTo(MemoryMarshal.AsBytes(dest[..count]));
        _position += byteCount;
    }

    /// <summary>Stateless variant of <see cref="ReadInt32Array(Span{int},int)"/> using a caller-supplied cursor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ReadInt32Array(Span<int> dest, int count, ref long position)
    {
        using var operation = EnterReadScope();
        int byteCount = EnsureArrayAvailable(position, count, dest.Length, sizeof(int));

        new ReadOnlySpan<byte>(_ptr + position, byteCount)
            .CopyTo(MemoryMarshal.AsBytes(dest[..count]));
        position += byteCount;
    }

    /// <summary>Reads a 64-bit signed integer written in little-endian byte order.</summary>
    /// <returns>The decoded <see cref="long"/> value.</returns>
    /// <exception cref="EndOfStreamException">Thrown if fewer than 8 bytes remain.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ReadInt64()
    {
        using var operation = EnterReadScope();
        EnsureAvailable(_position, sizeof(long));
        long value = Unsafe.ReadUnaligned<long>(_ptr + _position);
        _position += sizeof(long);
        return value;
    }

    /// <summary>Stateless variant of <see cref="ReadInt64()"/> using a caller-supplied cursor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ReadInt64(ref long position)
    {
        using var operation = EnterReadScope();
        EnsureAvailable(position, sizeof(long));
        long value = Unsafe.ReadUnaligned<long>(_ptr + position);
        position += sizeof(long);
        return value;
    }

    /// <summary>Reads a 32-bit single-precision floating-point value.</summary>
    /// <returns>The decoded <see cref="float"/> value.</returns>
    /// <exception cref="EndOfStreamException">Thrown if fewer than 4 bytes remain.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float ReadSingle()
    {
        using var operation = EnterReadScope();
        EnsureAvailable(_position, sizeof(float));
        float value = Unsafe.ReadUnaligned<float>(_ptr + _position);
        _position += sizeof(float);
        return value;
    }

    /// <summary>Stateless variant of <see cref="ReadSingle()"/> using a caller-supplied cursor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float ReadSingle(ref long position)
    {
        using var operation = EnterReadScope();
        EnsureAvailable(position, sizeof(float));
        float value = Unsafe.ReadUnaligned<float>(_ptr + position);
        position += sizeof(float);
        return value;
    }

    /// <summary>Bulk-reads single-precision values using a caller-supplied cursor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ReadSingleArray(Span<float> destination, int count, ref long position)
    {
        using var operation = EnterReadScope();
        int byteCount = EnsureArrayAvailable(position, count, destination.Length, sizeof(float));

        new ReadOnlySpan<byte>(_ptr + position, byteCount)
            .CopyTo(MemoryMarshal.AsBytes(destination[..count]));
        position += byteCount;
    }

    /// <summary>Reads a 64-bit double-precision floating-point value.</summary>
    /// <returns>The decoded <see cref="double"/> value.</returns>
    /// <exception cref="EndOfStreamException">Thrown if fewer than 8 bytes remain.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double ReadDouble()
    {
        using var operation = EnterReadScope();
        EnsureAvailable(_position, sizeof(double));
        double value = Unsafe.ReadUnaligned<double>(_ptr + _position);
        _position += sizeof(double);
        return value;
    }

    /// <summary>
    /// Reads a length-prefixed UTF-8 string as written by <see cref="BinaryWriter.Write(string)"/>.
    /// The length prefix uses 7-bit encoded integer format.
    /// </summary>
    public string ReadLengthPrefixedString()
    {
        using var operation = EnterReadScope();
        int byteLength = Read7BitEncodedInt();
        if (byteLength == 0) return string.Empty;
        EnsureAvailable(_position, byteLength);
        var span = new ReadOnlySpan<byte>(_ptr + _position, byteLength);
        _position += byteLength;
        return System.Text.Encoding.UTF8.GetString(span);
    }

    /// <summary>
    /// Stateless variant of <see cref="ReadLengthPrefixedString()"/> using a caller-supplied cursor.
    /// </summary>
    public string ReadLengthPrefixedString(ref long position)
    {
        using var operation = EnterReadScope();
        int byteLength = Read7BitEncodedInt(ref position);
        if (byteLength == 0) return string.Empty;
        EnsureAvailable(position, byteLength);
        var span = new ReadOnlySpan<byte>(_ptr + position, byteLength);
        position += byteLength;
        return System.Text.Encoding.UTF8.GetString(span);
    }

    private int Read7BitEncodedInt()
    {
        int result = 0;
        int shift = 0;
        byte b;
        do
        {
            EnsureAvailable(_position, sizeof(byte));
            b = _ptr[_position++];
            if (shift >= 35)
                throw new InvalidDataException("7-bit encoded integer is too large or malformed.");
            result |= (b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        return result;
    }

    private int Read7BitEncodedInt(ref long position)
    {
        int result = 0;
        int shift = 0;
        byte b;
        do
        {
            EnsureAvailable(position, sizeof(byte));
            b = _ptr[position++];
            if (shift >= 35)
                throw new InvalidDataException("7-bit encoded integer is too large or malformed.");
            result |= (b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        return result;
    }

    /// <summary>
    /// Reads <paramref name="charCount"/> chars encoded as UTF-8 (as written by BinaryWriter.Write(char[])).
    /// Returns a newly allocated string. Used for one-time skip index loading.
    /// </summary>
    public string ReadUtf8String(int charCount)
    {
        using var operation = EnterReadScope();
        EnsureCursor(_position);
        if (charCount < 0)
            ThrowNegativeCount();
        byte* start = _ptr + _position;
        int remaining = (int)Math.Min(_length - _position, int.MaxValue);
        int byteCount = Utf8ByteCount(start, charCount, remaining);
        EnsureAvailable(_position, byteCount);

        Span<char> buf = charCount <= 256 ? stackalloc char[charCount] : new char[charCount];
        DecodeUtf8(new ReadOnlySpan<byte>(start, byteCount), buf);
        _position += byteCount;
        return new string(buf);
    }

    /// <summary>
    /// Compares <paramref name="charCount"/> UTF-8-encoded chars at the current position
    /// against <paramref name="termUtf8"/> raw UTF-8 bytes. Advances position past the bytes.
    /// Zero-allocation, no char decoding needed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CompareUtf8BytesAndAdvance(int charCount, ReadOnlySpan<byte> termUtf8)
    {
        using var operation = EnterReadScope();
        EnsureCursor(_position);
        if (charCount < 0)
            ThrowNegativeCount();
        byte* start = _ptr + _position;
        int remaining = (int)Math.Min(_length - _position, int.MaxValue);
        int byteCount = Utf8ByteCount(start, charCount, remaining);
        EnsureAvailable(_position, byteCount);

        var fileBytes = new ReadOnlySpan<byte>(start, byteCount);
        _position += byteCount;
        return fileBytes.SequenceCompareTo(termUtf8);
    }

    /// <summary>
    /// Compares <paramref name="charCount"/> UTF-8-encoded chars at the current position
    /// against <paramref name="term"/> using ordinal comparison. Advances position past the bytes.
    /// Zero-allocation (stackalloc for decode buffer).
    /// </summary>
    public int CompareCharsAndAdvance(int charCount, ReadOnlySpan<char> term)
    {
        using var operation = EnterReadScope();
        EnsureCursor(_position);
        if (charCount < 0)
            ThrowNegativeCount();
        byte* start = _ptr + _position;
        int remaining = (int)Math.Min(_length - _position, int.MaxValue);
        int byteCount = Utf8ByteCount(start, charCount, remaining);
        EnsureAvailable(_position, byteCount);

        Span<char> buf = charCount <= 256 ? stackalloc char[charCount] : new char[charCount];
        DecodeUtf8(new ReadOnlySpan<byte>(start, byteCount), buf);
        _position += byteCount;
        return buf.SequenceCompareTo(term);
    }

    /// <summary>
    /// Counts the number of UTF-8 bytes needed to encode <paramref name="charCount"/> characters.
    /// <paramref name="maxBytes"/> limits how far we read to prevent out-of-bounds access on
    /// truncated or malformed data.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Utf8ByteCount(byte* p, int charCount, int maxBytes)
    {
        // Fast path: check if the first charCount bytes are all ASCII.
        // Guard against reading beyond the mapped region.
        if (charCount <= maxBytes)
        {
            bool allAscii = true;
            for (int i = 0; i < charCount; i++)
            {
                if (p[i] >= 0x80) { allAscii = false; break; }
            }
            if (allAscii) return charCount;
        }

        // Slow path: variable-width UTF-8 with bounds enforcement.
        int bytes = 0;
        int chars = 0;
        while (chars < charCount)
        {
            if (bytes >= maxBytes)
                ThrowCorruptUtf8();

            byte b = p[bytes];
            int seqLen;
            int charLen;
            if (b < 0x80) { seqLen = 1; charLen = 1; }
            else if ((b & 0xE0) == 0xC0) { seqLen = 2; charLen = 1; }
            else if ((b & 0xF0) == 0xE0) { seqLen = 3; charLen = 1; }
            else { seqLen = 4; charLen = 2; }

            if (seqLen > maxBytes - bytes)
                ThrowCorruptUtf8();

            bytes += seqLen;
            if (charLen > charCount - chars)
                ThrowCorruptUtf8();
            chars += charLen;
        }
        return bytes;
    }

    // Damaged text can decode to another number of characters than the first bytes of its characters promise.
    private static void DecodeUtf8(ReadOnlySpan<byte> bytes, Span<char> characters)
    {
        if (!System.Text.Encoding.UTF8.TryGetChars(bytes, characters, out int written) || written != characters.Length)
            ThrowCorruptUtf8();
    }

    [DoesNotReturn]
    private static void ThrowCorruptUtf8()
        => throw new InvalidDataException("Truncated or malformed UTF-8 data in index file.");

    /// <summary>
    /// Reads a variable-length encoded non-negative integer (LEB128).
    /// Small values (0–127) consume a single byte.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadVarInt()
    {
        using var operation = EnterReadScope();
        return ReadVarIntCore(ref _position);
    }

    /// <summary>Stateless variant of <see cref="ReadVarInt()"/> using a caller-supplied cursor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadVarInt(ref long position)
    {
        using var operation = EnterReadScope();
        return ReadVarIntCore(ref position);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadVarIntCore(ref long position)
    {
        uint result = 0;
        int shift = 0;
        byte b;
        do
        {
            EnsureAvailable(position, sizeof(byte));
            b = _ptr[position++];
            if (shift >= 35)
                throw new InvalidDataException("VarInt is too large or malformed.");
            result |= (uint)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);

        if (result > int.MaxValue)
            throw new InvalidDataException("VarInt exceeds Int32 range.");
        return (int)result;
    }

    /// <summary>Reads a non-negative 64-bit unsigned LEB128 integer at a caller-supplied cursor.</summary>
    /// <exception cref="InvalidDataException">The value is malformed or exceeds <see cref="long.MaxValue"/>.</exception>
    public long ReadVarInt64(ref long position)
    {
        using var operation = EnterReadScope();
        return ReadVarInt64Core(ref position);
    }

    private long ReadVarInt64Core(ref long position)
    {
        ulong result = 0;
        int shift = 0;
        byte b;
        do
        {
            EnsureAvailable(position, sizeof(byte));
            b = _ptr[position++];
            if (shift > 63 || (shift == 63 && (b & 0x7E) != 0))
                throw new InvalidDataException("VarInt64 is too large or malformed.");
            result |= (ulong)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);

        if (result > long.MaxValue)
            throw new InvalidDataException("VarInt64 exceeds Int64 range.");
        return (long)result;
    }

    /// <summary>
    /// Unrolled VarInt decoder with a single per-value bounds check. If at least 5 bytes
    /// remain, uses the branchless unrolled path. Otherwise falls back to the safe
    /// per-byte checked path. This eliminates up to 4 bounds checks per VarInt value
    /// compared to <see cref="ReadVarInt()"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ReadVarIntFast()
    {
        using var operation = EnterReadScope();
        return ReadVarIntFastCore(ref _position);
    }

    /// <summary>Stateless variant of <see cref="ReadVarIntFast()"/> using a caller-supplied cursor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ReadVarIntFast(ref long position)
    {
        using var operation = EnterReadScope();
        return ReadVarIntFastCore(ref position);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadVarIntFastCore(ref long position)
    {
        EnsureCursor(position);
        if (position <= _length - 5)
        {
            byte* p = _ptr + position;
            uint result = (uint)(p[0] & 0x7F);
            if (p[0] < 0x80) { position += 1; return (int)result; }
            result |= (uint)(p[1] & 0x7F) << 7;
            if (p[1] < 0x80) { position += 2; return (int)result; }
            result |= (uint)(p[2] & 0x7F) << 14;
            if (p[2] < 0x80) { position += 3; return (int)result; }
            result |= (uint)(p[3] & 0x7F) << 21;
            if (p[3] < 0x80) { position += 4; return (int)result; }
            if (p[4] > 7)
                return ReadVarIntCore(ref position); // Too large, so this reports it.
            result |= (uint)p[4] << 28;
            position += 5;
            return (int)result;
        }
        return ReadVarIntCore(ref position);
    }
}
