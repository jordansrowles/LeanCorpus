using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.Postings;

public unsafe partial struct PostingsEnum // NOSONAR: S6640, reads postings in mapped memory in place, under a lease on the file.
{
    /// <summary>The positions follow the skip entries of the document blocks.</summary>
    private static long FindPositions(IndexInput input, long skipOffset)
    {
        using var reader = input.BeginReadSession();
        long cursor = skipOffset;
        int skipCount = reader.ReadInt32(ref cursor);
        cursor += (long)skipCount * 15;
        if (skipCount < 0 || cursor >= input.Length)
            throw DamagedPositions();
        return cursor;
    }

    internal static void ReadTermMetadata(IndexInput input, long offset, out long docStartOffset,
        out int docFreq, out long skipOffset, out bool hasFreqs, out bool hasPositions,
        out bool hasPayloads)
    {
        using var reader = input.BeginReadSession();
        long versionCursor = 0;
        byte version = reader.ReadByte(ref versionCursor);
        long cursor = offset;
        docStartOffset = version >= PostingsFileHeader.V4 ? reader.ReadInt64(ref cursor) : cursor;
        docFreq = reader.ReadInt32(ref cursor);
        skipOffset = reader.ReadInt64(ref cursor);
        hasFreqs = reader.ReadByte(ref cursor) != 0;
        hasPositions = reader.ReadByte(ref cursor) != 0;
        hasPayloads = reader.ReadByte(ref cursor) != 0;
        if (version < PostingsFileHeader.V4)
        {
            docStartOffset = cursor;
            if (docFreq <= 0 || skipOffset < docStartOffset || skipOffset >= input.Length)
            {
                // Migration tests and interrupted upgrades may expose v4-shaped data
                // whose version byte still identifies the previous layout.
                cursor = offset;
                docStartOffset = reader.ReadInt64(ref cursor);
                docFreq = reader.ReadInt32(ref cursor);
                skipOffset = reader.ReadInt64(ref cursor);
                hasFreqs = reader.ReadByte(ref cursor) != 0;
                hasPositions = reader.ReadByte(ref cursor) != 0;
                hasPayloads = reader.ReadByte(ref cursor) != 0;
            }
        }

    }

    /// <summary>
    /// Returns positions for the current document. Supports both eager (pre-decoded) and
    /// lazy (on-demand) position data. Returns empty span if positions were not available.
    /// Caches the last decoded result to avoid redundant VarInt decoding when called
    /// multiple times for the same document (common in phrase evaluation).
    /// </summary>
    public ReadOnlySpan<int> GetCurrentPositions()
    {
        if (!TryEnterLease())
            return ReadOnlySpan<int>.Empty;
        try
        {
            return GetCurrentPositionsUnchecked();
        }
        finally
        {
            ExitLease();
        }
    }

    /// <summary>Returns positions without entering the shared disposal guard.</summary>
    /// <remarks>
    /// Internal search loops may use this only while the cursor's containing lifetime
    /// remains pinned for the complete operation.
    /// </remarks>
    internal ReadOnlySpan<int> GetCurrentPositionsUnchecked()
    {
        if (_disposed || _index < 0 || (_lazyMode ? _blockEnum.IsExhausted : _index >= _count))
            return ReadOnlySpan<int>.Empty;

        if (_positionsStart == 0)
            return ReadOnlySpan<int>.Empty;

        SharedState shared = _guard!;
        if (_index == shared.DecodedPositionIndex)
            return new ReadOnlySpan<int>(shared.PositionBuffer, 0, shared.DecodedPositionCount);

        long pos = FindCurrentPositions(shared);
        int posCount = ReadPositionNumber(ref pos);
        // Every position takes at least one byte, so damaged data cannot ask for a huge buffer.
        if (posCount > _posDataEnd - pos)
            throw DamagedPositions();

        // The buffers are about to be overwritten, and damaged data can stop that part way.
        shared.DecodedPositionIndex = -1;
        if (shared.PositionBuffer is null || shared.PositionBuffer.Length < posCount)
        {
            if (shared.PositionBuffer is not null)
                ReturnLazyPosBuffer(shared.PositionBuffer);
            shared.PositionBuffer = null;
            shared.PositionBuffer = RentLazyPosBuffer(posCount);
        }

        if (_hasPayloads)
        {
            if (shared.PayloadByteOffsets is null || shared.PayloadByteOffsets.Length < posCount)
            {
                if (shared.PayloadByteOffsets is not null)
                    ArrayPool<long>.Shared.Return(shared.PayloadByteOffsets);
                shared.PayloadByteOffsets = ArrayPool<long>.Shared.Rent(posCount);
            }
            if (shared.PayloadLengths is null || shared.PayloadLengths.Length < posCount)
            {
                if (shared.PayloadLengths is not null)
                    ArrayPool<int>.Shared.Return(shared.PayloadLengths);
                shared.PayloadLengths = ArrayPool<int>.Shared.Rent(posCount);
            }
        }

        int[] positions = shared.PositionBuffer;
        long[]? payloadByteOffsets = shared.PayloadByteOffsets;
        int[]? payloadLengths = shared.PayloadLengths;
        int previousPosition = 0;
        int read = _hasPayloads ? 0 : ReadShortPositions(ref pos, positions.AsSpan(0, posCount), out previousPosition);
        for (int i = read; i < posCount; i++)
        {
            previousPosition += ReadPositionNumber(ref pos);
            positions[i] = previousPosition;

            if (_hasPayloads)
            {
                int payloadLength = ReadPositionNumber(ref pos);
                payloadLengths![i] = payloadLength;
                payloadByteOffsets![i] = pos;
                SkipPayload(ref pos, payloadLength);
            }
        }

        shared.NextPositionsIndex = _index + 1;
        shared.NextPositions = pos;
        shared.DecodedPositionIndex = _index;
        shared.DecodedPositionCount = posCount;
        return new ReadOnlySpan<int>(positions, 0, posCount);
    }

    /// <summary>Reads positions four at a time while each takes one byte, and returns how many it read.</summary>
    private readonly int ReadShortPositions(ref long pos, Span<int> positions, out int previous)
    {
        previous = 0;
        int read = 0;
        while (positions.Length - read >= Vector128<int>.Count && _posDataEnd - pos >= sizeof(uint))
        {
            uint bytes = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(_posBasePtr + pos, sizeof(uint)));
            if ((bytes & 0x80808080) != 0)
                break;

            // Each byte becomes the sum of itself and those before it, which fits because all are below 128.
            var sums = Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(bytes).AsByte())).AsInt32();
            sums += Vector128.ShiftLeft(sums.AsUInt64(), 32).AsInt32();
            sums += Vector128.Create(0, 0, sums.GetElement(1), sums.GetElement(1));
            sums += Vector128.Create(previous);
            sums.CopyTo(positions[read..]);
            previous = sums.GetElement(3);
            read += Vector128<int>.Count;
            pos += sizeof(uint);
        }

        return read;
    }

    /// <summary>Skips the positions of the documents between the ones read last and the current one.</summary>
    private readonly long FindCurrentPositions(SharedState shared)
    {
        int index = shared.NextPositionsIndex;
        long pos = shared.NextPositions;
        if (_index < index || pos == 0)
        {
            index = 0;
            pos = _positionsStart;
        }

        for (; index < _index; index++)
        {
            int count = ReadPositionNumber(ref pos);
            if (_hasPayloads)
            {
                for (; count > 0; count--)
                {
                    ReadPositionNumber(ref pos);
                    SkipPayload(ref pos, ReadPositionNumber(ref pos));
                }
            }
            else
            {
                SkipPositionNumbers(ref pos, count);
            }
        }

        shared.NextPositionsIndex = index;
        shared.NextPositions = pos;
        return pos;
    }

    private readonly void SkipPayload(ref long pos, int length)
    {
        if (length > _posDataEnd - pos)
            throw DamagedPositions();
        pos += length;
    }

    /// <summary>Skips numbers of one or more bytes. The last byte of each is the one without the highest bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly void SkipPositionNumbers(ref long pos, int count)
    {
        const ulong HighBits = 0x8080808080808080;
        while (count > 0 && _posDataEnd - pos >= sizeof(ulong))
        {
            ulong ends = ~BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(_posBasePtr + pos, sizeof(ulong))) & HighBits;
            int found = BitOperations.PopCount(ends);
            if (found < count)
            {
                count -= found;
                pos += sizeof(ulong);
                continue;
            }

            for (; count > 1; count--)
                ends &= ends - 1;
            pos += (BitOperations.TrailingZeroCount(ends) >> 3) + 1;
            return;
        }

        for (; count > 0; count--)
            ReadPositionNumber(ref pos);
    }

    /// <summary>Reads a number of one to five bytes that is not negative.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly int ReadPositionNumber(ref long pos)
    {
        if (pos < _posDataEnd && _posBasePtr[pos] < 0x80)
            return _posBasePtr[pos++];
        return ReadLongPositionNumber(ref pos);
    }

    private readonly int ReadLongPositionNumber(ref long pos)
    {
        uint result = 0;
        for (int shift = 0; shift < 35 && pos < _posDataEnd; shift += 7)
        {
            byte next = _posBasePtr[pos++];
            result |= (uint)(next & 0x7F) << shift;
            if (next < 0x80)
                return result <= int.MaxValue ? (int)result : throw DamagedPositions();
        }

        throw DamagedPositions();
    }

    private static InvalidDataException DamagedPositions() => new("Postings data is corrupt: the positions of a term are damaged.");

    /// <summary>
    /// Gets the payload for a specific position index of the current document.
    /// Requires <see cref="GetCurrentPositions"/> to have been called first on this document
    /// to populate payload offsets. Returns empty span when no payloads are stored.
    /// </summary>
    public readonly ReadOnlySpan<byte> GetPayload(int positionIndex)
    {
        if (!TryEnterLease())
            return ReadOnlySpan<byte>.Empty;
        if (_disposed)
        {
            ExitLease();
            return ReadOnlySpan<byte>.Empty;
        }
        try
        {
            if (!_hasPayloads || _guard is not { PayloadByteOffsets: { } payloadByteOffsets, PayloadLengths: { } payloadLengths } shared || _posBasePtr == null)
                return ReadOnlySpan<byte>.Empty;

            // Reading a document's positions finds its payloads, so before that they belong to another document.
            if (_index < 0 || _index != shared.DecodedPositionIndex || (_lazyMode ? _blockEnum.IsExhausted : _index >= _count))
                return ReadOnlySpan<byte>.Empty;

            if ((uint)positionIndex >= (uint)shared.DecodedPositionCount)
                return ReadOnlySpan<byte>.Empty;

            int len = payloadLengths[positionIndex];
            if (len <= 0)
                return ReadOnlySpan<byte>.Empty;

            long offset = payloadByteOffsets[positionIndex];
            if ((ulong)offset + (ulong)(uint)len > (ulong)_posDataEnd)
                return ReadOnlySpan<byte>.Empty;

            return new ReadOnlySpan<byte>(_posBasePtr + offset, len);
        }
        finally
        {
            ExitLease();
        }
    }
}
