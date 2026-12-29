using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.Postings;

/// <summary>
/// Writes postings in packed block format.
/// Doc IDs and frequencies are written in 128-int delta-encoded packed blocks,
/// with VarInt encoding for the tail (remaining &lt; 128 values).
/// Skip data is emitted after every block for efficient <c>Advance()</c>.
/// </summary>
/// <remarks>
/// <para>Version 4 layout: full blocks <c>[docNumBits][deltas][freqNumBits][freq-1]</c>, tail
/// <c>[count:VarInt][deltas][freq-1]</c>, skip data <c>[count:Int32]</c> then fixed 15-byte entries.</para>
/// <para>Version 5 layout: frequencies are omitted when the term has none, the tail has no count
/// (it is <c>docFreq % 128</c>), and skip data is written only when at least one full block exists:
/// <c>[count:VarInt]</c> then per block <c>[lastDocDelta:VarInt][byteOffsetDelta:VarInt64]
/// [posOffsetDelta:VarInt64 if a position stream is attached][maxFreq:VarInt if freqs][maxNorm:byte]</c>.</para>
/// </remarks>
internal sealed class BlockPostingsWriter : IDisposable
{
    private const int BlockSize = PackedIntCodec.BlockSize; // 128
    private const int MaxVarIntBytes = 5;

    private readonly ISequentialIndexOutput _docOut;

    // Buffered values for the current block
    private readonly int[] _docBuffer = new int[BlockSize];
    private readonly int[] _freqBuffer = new int[BlockSize];
    private int _bufferCount;

    // Skip data: one entry per block
    private readonly List<SkipEntry> _skipEntries = [];

    // State
    private int _lastDocId;
    private int _lastAddedDocId;
    private int _totalDocCount;
    private long _docStartOffset;
    private bool _writeFreqs = true;
    private readonly byte _version;

    // Per-doc norm values for impact metadata (optional)
    private readonly byte[] _normBuffer = new byte[BlockSize];

    // Scratch space for bit-packing
    private readonly byte[] _packScratch = new byte[1 + 32 * 16]; // max output of Pack

    public BlockPostingsWriter(ISequentialIndexOutput docOut)
        : this(docOut, PostingsFileHeader.V5)
    {
    }

    /// <summary>Creates a writer for an explicit postings layout version (4 or 5).</summary>
    internal BlockPostingsWriter(ISequentialIndexOutput docOut, byte version)
    {
        if (version is not (PostingsFileHeader.V4 or PostingsFileHeader.V5))
            throw new ArgumentOutOfRangeException(nameof(version), version, "Only postings versions 4 and 5 can be written.");
        _docOut = docOut;
        _version = version;
    }

    /// <summary>The layout version this writer produces.</summary>
    internal byte Version => _version;

    /// <summary>
    /// Begins a new term's posting list. Records the file offset for the skip index.
    /// </summary>
    public void StartTerm() => StartTerm(writeFreqs: true);

    /// <summary>
    /// Begins a new term's posting list. Version 5 omits frequencies when <paramref name="writeFreqs"/>
    /// is <see langword="false"/>; version 4 always writes them.
    /// </summary>
    internal void StartTerm(bool writeFreqs)
    {
        _writeFreqs = writeFreqs || _version < PostingsFileHeader.V5;
        _bufferCount = 0;
        _lastDocId = 0;
        _lastAddedDocId = -1;
        _totalDocCount = 0;
        _skipEntries.Clear();
        _docStartOffset = _docOut.Position;
    }

    /// <summary>
    /// Adds a posting (doc ID + frequency). Call once per doc per term.
    /// </summary>
    public void AddPosting(int docId, int freq, byte norm = 0)
    {
        if (docId <= _lastAddedDocId)
            throw new InvalidDataException(
                $"Postings doc IDs must be strictly increasing, but {docId} followed {_lastAddedDocId}.");
        _lastAddedDocId = docId;
        _docBuffer[_bufferCount] = docId;
        _freqBuffer[_bufferCount] = freq;
        _normBuffer[_bufferCount] = norm;
        _bufferCount++;
        _totalDocCount++;

        if (_bufferCount == BlockSize)
            FlushBlock();
    }

    /// <summary>
    /// Finishes the current term's posting list. Writes any remaining tail
    /// (less than a full block) as VarInt-encoded values, then the skip index.
    /// Returns a <see cref="TermPostingMetadata"/> with the byte offsets needed
    /// for the term dictionary entry.
    /// </summary>
    public TermPostingMetadata FinishTerm()
    {
        long docBytesStart = _docStartOffset;
        int skipCount = _skipEntries.Count;

        // Write tail (remaining docs < 128)
        if (_bufferCount > 0)
            WriteTail();

        // Write skip data at the end
        long skipOffset = _docOut.Position;
        if (_version >= PostingsFileHeader.V5)
        {
            WriteCompactSkipData(skipCount);
            return new TermPostingMetadata
            {
                DocFreq = _totalDocCount,
                DocStartOffset = docBytesStart,
                SkipOffset = skipOffset,
                SingletonDocId = _totalDocCount == 1 ? _docBuffer[0] : -1
            };
        }

        _docOut.WriteInt32(skipCount);
        foreach (var skip in _skipEntries)
        {
            _docOut.WriteInt32(skip.LastDocId);
            _docOut.WriteInt64(skip.DocByteOffset);
            // Impact metadata
            _docOut.WriteByte((byte)(skip.MaxFreqInBlock & 0xFF));
            _docOut.WriteByte((byte)(skip.MaxFreqInBlock >> 8));
            _docOut.WriteByte(skip.MaxNormInBlock);
        }

        return new TermPostingMetadata
        {
            DocFreq = _totalDocCount,
            DocStartOffset = docBytesStart,
            SkipOffset = skipOffset,
            SingletonDocId = _totalDocCount == 1 ? _docBuffer[0] : -1
        };
    }

    private void WriteCompactSkipData(int skipCount)
    {
        if (skipCount == 0)
            return;

        _docOut.WriteVarInt(skipCount);
        int previousLastDocId = 0;
        long previousByteOffset = 0;
        foreach (var skip in _skipEntries)
        {
            _docOut.WriteVarInt(skip.LastDocId - previousLastDocId);
            _docOut.WriteVarInt64(skip.DocByteOffset - previousByteOffset);
            if (_writeFreqs)
                _docOut.WriteVarInt(skip.MaxFreqInBlock);
            _docOut.WriteByte(skip.MaxNormInBlock);
            previousLastDocId = skip.LastDocId;
            previousByteOffset = skip.DocByteOffset;
        }
    }

    private void FlushBlock()
    {
        // Compute impact metadata
        ushort maxFreq = 0;
        byte maxNorm = 0;
        for (int i = 0; i < BlockSize; i++)
        {
            ushort f = (ushort)Math.Min(_freqBuffer[i], ushort.MaxValue);
            if (f > maxFreq) maxFreq = f;
            if (_normBuffer[i] > maxNorm) maxNorm = _normBuffer[i];
        }

        // Record skip entry before writing block
        _skipEntries.Add(new SkipEntry
        {
            LastDocId = _docBuffer[BlockSize - 1],
            DocByteOffset = _docOut.Position - _docStartOffset,
            MaxFreqInBlock = maxFreq,
            MaxNormInBlock = maxNorm
        });

        // Delta-encode doc IDs and pack
        var (numBits, bytesWritten) = PackedIntCodec.PackDelta(
            _docBuffer.AsSpan(0, BlockSize), _lastDocId, _packScratch);
        // PackDelta writes [numBits:1][data] into scratch; write numBits explicitly
        // then only the packed data (skip the embedded numBits byte in scratch)
        _docOut.WriteByte((byte)numBits);
        if (bytesWritten > 1)
            _docOut.WriteBytes(_packScratch.AsSpan(1, bytesWritten - 1));

        // Pack frequencies (minus-one encoded: freq ≥ 1 → store freq-1)
        if (_writeFreqs)
        {
            Span<int> freqMinusOne = stackalloc int[BlockSize];
            for (int i = 0; i < BlockSize; i++)
                freqMinusOne[i] = _freqBuffer[i] - 1;

            int freqBytes = PackedIntCodec.Pack(freqMinusOne, _packScratch);
            _docOut.WriteBytes(_packScratch.AsSpan(0, freqBytes));
        }

        _lastDocId = _docBuffer[BlockSize - 1];
        _bufferCount = 0;
    }

    private void WriteTail()
    {
        // The count in version 4 only, since version 5 derives it from docFreq, then a delta and a frequency for each document. Gathering them first is much faster than a call for
        // each byte, and most terms are in few documents.
        Span<byte> tail = stackalloc byte[MaxVarIntBytes * (1 + (2 * _bufferCount))];
        int length = _version < PostingsFileHeader.V5 ? AppendVarInt(tail, 0, _bufferCount) : 0;

        int prev = _lastDocId;
        for (int i = 0; i < _bufferCount; i++)
        {
            length = AppendVarInt(tail, length, _docBuffer[i] - prev);
            prev = _docBuffer[i];
        }

        // Frequencies are stored minus one.
        if (_writeFreqs)
        {
            for (int i = 0; i < _bufferCount; i++)
                length = AppendVarInt(tail, length, _freqBuffer[i] - 1);
        }

        _docOut.WriteBytes(tail[..length]);
    }

    private static int AppendVarInt(Span<byte> target, int offset, int value)
    {
        uint remaining = unchecked((uint)value);
        while (remaining >= 0x80)
        {
            target[offset++] = (byte)(remaining | 0x80);
            remaining >>= 7;
        }

        target[offset++] = (byte)remaining;
        return offset;
    }

    public void Dispose()
    {
        // Writer does not own the output streams
    }
}

/// <summary>
/// Metadata returned by <see cref="BlockPostingsWriter.FinishTerm"/>
/// for storage in the term dictionary.
/// </summary>
internal struct TermPostingMetadata
{
    public int DocFreq;
    public long DocStartOffset;
    public long SkipOffset;
    /// <summary>If docFreq == 1, the single doc ID (avoid posting file seek). Otherwise -1.</summary>
    public int SingletonDocId;
}

internal struct SkipEntry
{
    public int LastDocId;
    public long DocByteOffset;
    /// <summary>Highest term frequency in the block (for WAND scoring). 0 if not available.</summary>
    public ushort MaxFreqInBlock;
    /// <summary>Highest quantised norm in the block (for WAND scoring). 0 if not available.</summary>
    public byte MaxNormInBlock;
}
