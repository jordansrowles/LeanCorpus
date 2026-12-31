using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.Postings;

/// <summary>
/// Decoded per-term postings metadata for every supported postings version.
/// </summary>
/// <remarks>
/// <para>Versions 1 to 4 store fixed 23-byte term records (version 4 after the term body). Their
/// skip entries are 15 bytes and every document's positions start with an explicit count.</para>
/// <para>Version 5 term records are variable length and follow the term body:</para>
/// <code>
/// [flags:byte]
/// inline singleton: [docId:VarInt] [freq:VarInt if HasFreqs] [positionBytes:VarInt64 if HasPositions]
/// otherwise:        [docFreq:VarInt] [docBytes:VarInt64] [skipBytes:VarInt64 if docFreq >= 128] [positionBytes:VarInt64 if HasPositions]
/// </code>
/// <para>The body is <c>[doc blocks and tail][skip data][positions]</c> and ends where the record
/// starts, so the body start is the record offset minus the three lengths. A version 5 body omits
/// frequencies when the term has none, and omits per-document position counts unless
/// <see cref="ExplicitPositionCounts"/> is set, in which case each count equals the frequency.</para>
/// </remarks>
internal readonly struct PostingsTermMetadata
{
    internal const byte FlagHasFreqs = 1;
    internal const byte FlagHasPositions = 2;
    internal const byte FlagHasPayloads = 4;
    internal const byte FlagExplicitPositionCounts = 8;
    internal const byte FlagInlineSingleton = 16;
    internal const byte KnownFlags = FlagHasFreqs | FlagHasPositions | FlagHasPayloads | FlagExplicitPositionCounts | FlagInlineSingleton;

    /// <summary>Size of a version 1 to 4 skip entry without position offsets.</summary>
    internal const int LegacySkipEntryBytes = 15;

    internal byte Version { get; init; }
    internal int DocFreq { get; init; }
    internal long DocStart { get; init; }
    internal long SkipStart { get; init; }
    /// <summary>Start of the positions stream. For versions 1 to 4 it is resolved by reading the skip count.</summary>
    internal long PositionsStart { get; init; }
    internal long PositionsEnd { get; init; }
    internal bool HasFreqs { get; init; }
    internal bool HasPositions { get; init; }
    internal bool HasPayloads { get; init; }
    /// <summary>Whether each document's positions start with an explicit count. Always true before version 5.</summary>
    internal bool ExplicitPositionCounts { get; init; }
    /// <summary>Whether the term's only posting is stored in the record (version 5).</summary>
    internal bool IsInlineSingleton { get; init; }
    internal int InlineDocId { get; init; }
    internal int InlineFreq { get; init; }

    /// <summary>Whether the doc stream stores frequencies. Versions 1 to 4 always store them.</summary>
    internal bool DocStreamHasFreqs => Version < PostingsFileHeader.V5 || HasFreqs;

    internal bool IsV5 => Version >= PostingsFileHeader.V5;

    /// <summary>Gets the file's postings format version.</summary>
    internal static byte ReadFileVersion(IndexInput input) => PostingsFileHeader.GetVersion(input);

    /// <summary>Reads the term record at <paramref name="offset"/>.</summary>
    internal static PostingsTermMetadata Read(IndexInput input, long offset)
        => Read(input, offset, ReadFileVersion(input));

    /// <summary>Reads only the document frequency of the term record at <paramref name="offset"/>.</summary>
    internal static int ReadDocFreq(IndexInput input, long offset)
    {
        byte version = ReadFileVersion(input);
        if (version < PostingsFileHeader.V5)
            return Read(input, offset, version).DocFreq;

        using var reader = input.BeginReadSession();
        long cursor = offset;
        byte flags = reader.ReadByte(ref cursor);
        return (flags & FlagInlineSingleton) != 0 ? 1 : reader.ReadVarInt(ref cursor);
    }

    /// <summary>Reads the term record at <paramref name="offset"/> for a known file version.</summary>
    internal static PostingsTermMetadata Read(IndexInput input, long offset, byte version)
    {
        if (version >= PostingsFileHeader.V5)
            return ReadV5(input, offset, version);

        using var reader = input.BeginReadSession();
        long cursor = offset;
        long docStartOffset = version >= PostingsFileHeader.V4 ? reader.ReadInt64(ref cursor) : cursor;
        int docFreq = reader.ReadInt32(ref cursor);
        long skipOffset = reader.ReadInt64(ref cursor);
        bool hasFreqs = reader.ReadByte(ref cursor) != 0;
        bool hasPositions = reader.ReadByte(ref cursor) != 0;
        bool hasPayloads = reader.ReadByte(ref cursor) != 0;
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

        long positionsStart = 0;
        if (hasPositions && docFreq > 0)
        {
            long skipCursor = skipOffset;
            int skipCount = reader.ReadInt32(ref skipCursor);
            if (skipCount < 0)
                throw new InvalidDataException("Postings data is corrupt: negative skip count.");
            positionsStart = skipCursor + (long)skipCount * LegacySkipEntryBytes;
            if (positionsStart >= input.Length)
                throw new InvalidDataException("Postings data is corrupt: the positions of a term are damaged.");
        }

        return new PostingsTermMetadata
        {
            Version = version,
            DocFreq = docFreq,
            DocStart = docStartOffset,
            SkipStart = skipOffset,
            PositionsStart = positionsStart,
            PositionsEnd = input.Length,
            HasFreqs = hasFreqs,
            HasPositions = hasPositions,
            HasPayloads = hasPayloads,
            ExplicitPositionCounts = true,
            InlineDocId = -1,
        };
    }

    private static PostingsTermMetadata ReadV5(IndexInput input, long offset, byte version)
    {
        using var reader = input.BeginReadSession();
        long cursor = offset;
        byte flags = reader.ReadByte(ref cursor);
        if ((flags & ~KnownFlags) != 0)
            throw new InvalidDataException($"Postings data is corrupt: unknown term flags 0x{flags:X2}.");

        bool hasFreqs = (flags & FlagHasFreqs) != 0;
        bool hasPositions = (flags & FlagHasPositions) != 0;
        bool hasPayloads = (flags & FlagHasPayloads) != 0;
        bool explicitCounts = (flags & FlagExplicitPositionCounts) != 0;
        if ((hasPayloads || explicitCounts) && !hasPositions)
            throw new InvalidDataException("Postings data is corrupt: payload or position-count flags without positions.");

        if ((flags & FlagInlineSingleton) != 0)
        {
            int docId = reader.ReadVarInt(ref cursor);
            int freq = hasFreqs ? reader.ReadVarInt(ref cursor) : 1;
            if (freq <= 0)
                throw new InvalidDataException("Postings data is corrupt: inline frequency is not positive.");
            long positionBytes = hasPositions ? ReadLength(reader, ref cursor) : 0;
            long positionsStart = offset - positionBytes;
            if (positionsStart < 0)
                throw new InvalidDataException("Postings data is corrupt: inline position bytes precede the file.");
            return new PostingsTermMetadata
            {
                Version = version,
                DocFreq = 1,
                DocStart = positionsStart,
                SkipStart = positionsStart,
                PositionsStart = positionsStart,
                PositionsEnd = offset,
                HasFreqs = hasFreqs,
                HasPositions = hasPositions,
                HasPayloads = hasPayloads,
                ExplicitPositionCounts = explicitCounts,
                IsInlineSingleton = true,
                InlineDocId = docId,
                InlineFreq = freq,
            };
        }

        int docFreq = reader.ReadVarInt(ref cursor);
        if (docFreq <= 0)
            throw new InvalidDataException("Postings data is corrupt: document frequency is not positive.");
        long docBytes = ReadLength(reader, ref cursor);
        long skipBytes = docFreq >= PackedIntCodec.BlockSize ? ReadLength(reader, ref cursor) : 0;
        long positionBytesTotal = hasPositions ? ReadLength(reader, ref cursor) : 0;
        long bodyLength = docBytes + skipBytes + positionBytesTotal;
        long docStart = offset - bodyLength;
        if (bodyLength < 0 || docStart < 0)
            throw new InvalidDataException("Postings data is corrupt: term body lengths exceed the record offset.");

        return new PostingsTermMetadata
        {
            Version = version,
            DocFreq = docFreq,
            DocStart = docStart,
            SkipStart = docStart + docBytes,
            PositionsStart = docStart + docBytes + skipBytes,
            PositionsEnd = offset,
            HasFreqs = hasFreqs,
            HasPositions = hasPositions,
            HasPayloads = hasPayloads,
            ExplicitPositionCounts = explicitCounts,
            InlineDocId = -1,
        };
    }

    private static long ReadLength(IndexInput.ReadSession reader, ref long cursor)
        => reader.ReadVarInt64(ref cursor);
}
