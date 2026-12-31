using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.Postings;

/// <summary>
/// Block-at-a-time postings iterator. Reads packed blocks of 128 doc IDs
/// written by <see cref="BlockPostingsWriter"/>. Only the current block is decoded,
/// keeping memory at a constant ~1 KB (2 × 128 ints) regardless of postings list length.
/// </summary>
public struct BlockPostingsEnum : IDisposable
{
    private const int BlockSize = PackedIntCodec.BlockSize;
    /// <summary>Sentinel returned by <see cref="DocId"/> once the iterator is exhausted.</summary>
    public const int NoMoreDocs = int.MaxValue;

    // Doc file
    private readonly IndexInput _docInput;
    private readonly long _docStartOffset;
    private readonly int _docFreq;

    // Skip data
    private readonly SkipEntry[] _skipEntries;
    private readonly int _skipCount;

    // Layout
    private readonly bool _streamHasFreqs;   // false only for version 5 terms without frequencies
    private readonly bool _tailHasCount;     // version 4 tails start with their count
    private readonly int _inlineDocId;       // >= 0 for a version 5 inline singleton
    private readonly int _inlineFreq;

    // Current block state
    private readonly int[] _docIdBlock;
    private readonly int[] _freqBlock;
    private int _blockStart;        // index in overall posting list of first doc in current block
    private int _blockCount;        // number of docs in current block (128 or tail)
    private int _indexInBlock;      // position within current block
    private int _currentBlockIndex; // which block we decoded (-1 = none yet)
    private bool _exhausted;
    private long _nextBlockOffset; // absolute file offset of the next block to decode
    private long _cursorPosition;  // per-call read cursor; never shared with callers

    /// <summary>Current doc ID, or <see cref="NoMoreDocs"/> if exhausted.</summary>
    public int DocId => !_exhausted && _indexInBlock >= 0 && _indexInBlock < _blockCount
        ? _docIdBlock[_indexInBlock] : NoMoreDocs;

    /// <summary>Frequency of current doc (freq-1 stored, we add 1 back).</summary>
    public int Freq => !_exhausted && _indexInBlock >= 0 && _indexInBlock < _blockCount
        ? _freqBlock[_indexInBlock] + 1 : 0;

    /// <summary>Total number of documents in this posting list.</summary>
    public int DocFreqCount => _docFreq;

    /// <summary>True once every block has been consumed and no further docs are available.</summary>
    public bool IsExhausted => _exhausted;

    /// <summary>Returns the skip entries for WAND scoring. Each entry has MaxFreqInBlock and MaxNormInBlock.</summary>
    internal ReadOnlySpan<SkipEntry> SkipEntries => _skipEntries.AsSpan(0, _skipCount);

    /// <summary>Returns the current block index (0-based). -1 if no block decoded yet.</summary>
    public int CurrentBlockIndex => _currentBlockIndex;

    /// <summary>Returns the current zero-based index in the overall postings list.</summary>
    public int CurrentGlobalIndex => _blockStart + _indexInBlock;

    /// <summary>
    /// Creates a BlockPostingsEnum positioned before the first document.
    /// Call <see cref="NextDoc"/> to advance to the first document.
    /// </summary>
    /// <remarks>Reads the current postings layout with frequencies, as written by a default <see cref="BlockPostingsWriter"/>.</remarks>
    /// <param name="docInput">The file with the postings.</param>
    /// <param name="docStartOffset">Where the first block starts.</param>
    /// <param name="skipOffset">Where the number of skip entries is, which come after it.</param>
    /// <param name="docFreq">How many documents the list has.</param>
    /// <param name="hasPositions">Whether each skip entry also has an offset in a file of positions, which is passed over. No index is written that way.</param>
    public static BlockPostingsEnum Create(IndexInput docInput, long docStartOffset,
        long skipOffset, int docFreq, bool hasPositions = false)
        => Create(docInput, docStartOffset, skipOffset, docFreq, hasPositions,
            CodecConstants.PostingsVersion, streamHasFreqs: true);

    /// <summary>Creates an iterator over one term described by decoded term metadata.</summary>
    internal static BlockPostingsEnum Create(IndexInput docInput, in PostingsTermMetadata metadata)
    {
        if (metadata.IsInlineSingleton)
            return CreateInline(docInput, metadata.InlineDocId, metadata.InlineFreq);
        return Create(docInput, metadata.DocStart, metadata.SkipStart, metadata.DocFreq,
            hasPositions: false, metadata.Version, metadata.DocStreamHasFreqs);
    }

    /// <summary>Creates an iterator for an explicit layout version.</summary>
    internal static BlockPostingsEnum Create(IndexInput docInput, long docStartOffset,
        long skipOffset, int docFreq, bool hasPositions, byte version, bool streamHasFreqs)
    {
        if (docFreq < 0)
            throw new InvalidDataException("Postings data is corrupt: negative document frequency.");

        bool compact = version >= PostingsFileHeader.V5;
        // Use a local cursor so we do not mutate the shared docInput._position.
        long cursor = skipOffset;
        using var reader = docInput.BeginReadSession();
        int skipCount;
        if (compact)
        {
            skipCount = docFreq >= BlockSize ? reader.ReadVarInt(ref cursor) : 0;
            if (skipCount != docFreq / BlockSize)
                throw new InvalidDataException("Postings data is corrupt: skip count does not match the document frequency.");
            // Callers reserve memory for every document next, so the entries must be there.
            if (skipCount > (docInput.Length - cursor) / (3 + (hasPositions ? 1 : 0) + (streamHasFreqs ? 1 : 0)))
                throw new InvalidDataException("Postings data is corrupt: the skip entries do not fit in the file.");
        }
        else
        {
            skipCount = reader.ReadInt32(ref cursor);
            if (skipCount < 0)
                throw new InvalidDataException("Postings data is corrupt: negative skip count.");
            // Every full block has an entry, and decoding needs all of them: a block without one is read as a tail.
            if (skipCount != docFreq / BlockSize)
                throw new InvalidDataException("Postings data is corrupt: skip count does not match the document frequency.");
            if (skipCount > (docInput.Length - cursor) / (hasPositions ? 23 : 15))
                throw new InvalidDataException("Postings data is corrupt: the skip entries do not fit in the file.");
        }

        var skipEntries = ArrayPool<SkipEntry>.Shared.Rent(Math.Max(skipCount, 1));
        try
        {
            int lastDocId = 0;
            long byteOffset = 0;
            for (int i = 0; i < skipCount; i++)
            {
                if (compact)
                {
                    lastDocId += reader.ReadVarInt(ref cursor);
                    byteOffset += reader.ReadVarInt64(ref cursor);
                    if (hasPositions)
                        _ = reader.ReadVarInt64(ref cursor);
                    int maxFreq = streamHasFreqs ? reader.ReadVarInt(ref cursor) : 1;
                    if (lastDocId < 0 || maxFreq > ushort.MaxValue)
                        throw new InvalidDataException("Postings data is corrupt: skip entry out of range.");
                    skipEntries[i] = new SkipEntry
                    {
                        LastDocId = lastDocId,
                        DocByteOffset = byteOffset,
                        MaxFreqInBlock = (ushort)maxFreq,
                        MaxNormInBlock = reader.ReadByte(ref cursor)
                    };
                }
                else
                {
                    int entryLastDocId = reader.ReadInt32(ref cursor);
                    long docByteOffset = reader.ReadInt64(ref cursor);
                    if (hasPositions)
                        cursor += sizeof(long);
                    skipEntries[i] = new SkipEntry
                    {
                        LastDocId = entryLastDocId,
                        DocByteOffset = docByteOffset,
                        MaxFreqInBlock = (ushort)(reader.ReadByte(ref cursor) | (reader.ReadByte(ref cursor) << 8)),
                        MaxNormInBlock = reader.ReadByte(ref cursor)
                    };
                }
            }
        }
        catch
        {
            ArrayPool<SkipEntry>.Shared.Return(skipEntries);
            throw;
        }

        return new BlockPostingsEnum(docInput, docStartOffset, docFreq,
            skipEntries, skipCount, streamHasFreqs || !compact, tailHasCount: !compact,
            inlineDocId: -1, inlineFreq: 0);
    }

    /// <summary>Creates an iterator over a single posting stored in a version 5 term record.</summary>
    internal static BlockPostingsEnum CreateInline(IndexInput docInput, int docId, int freq)
    {
        if (docId < 0 || freq <= 0)
            throw new InvalidDataException("Postings data is corrupt: invalid inline posting.");
        var skipEntries = ArrayPool<SkipEntry>.Shared.Rent(1);
        return new BlockPostingsEnum(docInput, 0, 1, skipEntries, 0,
            streamHasFreqs: true, tailHasCount: false, inlineDocId: docId, inlineFreq: freq);
    }

    private BlockPostingsEnum(IndexInput docInput, long docStartOffset, int docFreq,
        SkipEntry[] skipEntries, int skipCount, bool streamHasFreqs,
        bool tailHasCount, int inlineDocId, int inlineFreq)
    {
        _docInput = docInput;
        _docStartOffset = docStartOffset;
        _docFreq = docFreq;
        _skipEntries = skipEntries;
        _skipCount = skipCount;
        _streamHasFreqs = streamHasFreqs;
        _tailHasCount = tailHasCount;
        _inlineDocId = inlineDocId;
        _inlineFreq = inlineFreq;

        _docIdBlock = ArrayPool<int>.Shared.Rent(BlockSize);
        _freqBlock = ArrayPool<int>.Shared.Rent(BlockSize);

        _blockStart = 0;
        _blockCount = 0;
        _indexInBlock = -1;
        _currentBlockIndex = -1;
        _exhausted = docFreq == 0;
        _nextBlockOffset = docStartOffset;
        _cursorPosition = docStartOffset;
    }

    /// <summary>Resets the cursor to before the first document, allowing the list to be re-iterated.</summary>
    public void Reset()
    {
        _blockStart = 0;
        _blockCount = 0;
        _indexInBlock = -1;
        _currentBlockIndex = -1;
        _exhausted = _docFreq == 0;
        _nextBlockOffset = _docStartOffset;
        _cursorPosition = _docStartOffset;
    }

    /// <summary>
    /// Advances to the next document. Returns the doc ID, or <see cref="NoMoreDocs"/>.
    /// </summary>
    public int NextDoc()
    {
        if (_exhausted) return NoMoreDocs;

        _indexInBlock++;

        if (_indexInBlock >= _blockCount)
        {
            // Decode the next block once the current block is finished.
            int consumed = _blockStart + _blockCount;
            if (consumed >= _docFreq)
            {
                _exhausted = true;
                return NoMoreDocs;
            }
            _blockStart = consumed;
            DecodeBlockAt(_blockStart);
            _indexInBlock = 0;
        }

        return DocId;
    }

    /// <summary>
    /// The decoded documents from the current one on, and their frequencies less one. There must be a current document.
    /// </summary>
    internal readonly void GetRun(out ReadOnlySpan<int> docIds, out ReadOnlySpan<int> frequenciesLessOne)
    {
        docIds = _docIdBlock.AsSpan(_indexInBlock, _blockCount - _indexInBlock);
        frequenciesLessOne = _freqBlock.AsSpan(_indexInBlock, _blockCount - _indexInBlock);
    }

    /// <summary>Moves on by fewer documents than <see cref="GetRun"/> gave.</summary>
    internal void SkipInRun(int count) => _indexInBlock += count;

    /// <summary>Moves to the first document after those that <see cref="GetRun"/> gave. Returns false if there is none.</summary>
    internal bool MoveToNextRun()
    {
        _indexInBlock = _blockCount;
        return NextDoc() != NoMoreDocs;
    }

    /// <summary>Reads every document and its frequency, from the first on.</summary>
    internal void ReadAll(Span<int> docIds, Span<int> frequencies)
    {
        Reset();
        while (_blockStart + _blockCount < _docFreq)
        {
            _blockStart += _blockCount;
            DecodeBlockAt(_blockStart);
            _docIdBlock.AsSpan(0, _blockCount).CopyTo(docIds[_blockStart..]);
            var target = frequencies.Slice(_blockStart, _blockCount);
            for (int i = 0; i < target.Length; i++)
                target[i] = _freqBlock[i] + 1;
        }

        _exhausted = true;
    }

    /// <summary>
    /// Gets the frequency of the document at an index in the whole list. It moves this cursor, and may go back to any
    /// full block, but reaches the last, shorter block only from the block before it.
    /// </summary>
    internal int FrequencyAt(int index)
    {
        if (index < _blockStart || index >= _blockStart + _blockCount)
        {
            // If decoding fails, the block decoded before must not pass for this one.
            _blockCount = 0;
            _blockStart = index / BlockSize * BlockSize;
            DecodeBlockAt(_blockStart);
        }

        return _freqBlock[index - _blockStart] + 1;
    }

    /// <summary>
    /// Advances to the first document with ID ≥ <paramref name="target"/>.
    /// Uses skip data for O(log N) seeking across blocks and branchless
    /// SIMD scanning within blocks.
    /// </summary>
    public int Advance(int target)
    {
        if (_exhausted) return NoMoreDocs;

        // If target is within the already-decoded current block, scan forward
        if (_blockCount > 0 && _indexInBlock < _blockCount &&
            _docIdBlock[_blockCount - 1] >= target)
        {
            _indexInBlock = BranchlessAdvanceInBlock(target, _indexInBlock, _blockCount);
            if (_indexInBlock < _blockCount)
                return DocId;
        }

        // Use skip data to find the right block
        int targetBlockIdx = FindSkipBlock(target);

        if (targetBlockIdx >= 0)
        {
            int blockStart = targetBlockIdx * BlockSize;
            if (blockStart != _blockStart || _blockCount == 0)
            {
                _cursorPosition = _docStartOffset + _skipEntries[targetBlockIdx].DocByteOffset;
                _blockStart = blockStart;
                _currentBlockIndex = targetBlockIdx;
                DecodeFullBlockAtCurrentPosition();
                _nextBlockOffset = _cursorPosition;
                _indexInBlock = 0;
            }

            // Branchless scan within block
            _indexInBlock = BranchlessAdvanceInBlock(target, _indexInBlock, _blockCount);
            if (_indexInBlock < _blockCount)
                return DocId;
        }

        // Fall back to linear NextDoc scan (for tail or if skip data didn't help)
        while (true)
        {
            int doc = NextDoc();
            if (doc >= target || doc == NoMoreDocs)
                return doc;
        }
    }

    /// <summary>
    /// Branchless advance within a decoded block: finds the first index where
    /// <c>_docIdBlock[index] &gt;= target</c> using SIMD or conditional-move patterns.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int BranchlessAdvanceInBlock(int target, int start, int count)
    {
#if NET11_0_OR_GREATER
        return BranchlessAdvanceSimd(target, start, count);
#else
        if (Vector128.IsHardwareAccelerated)
            return BranchlessAdvanceSimd(target, start, count);
        return BranchlessAdvanceScalar(target, start, count);
#endif
    }

    /// <summary>
    /// SIMD branchless advance: loads 4 doc IDs at a time, compares against target,
    /// uses ExtractMostSignificantBits + TrailingZeroCount to find first match.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private int BranchlessAdvanceSimd(int target, int start, int count)
    {
        var targetVec = Vector128.Create(target);
        int i = start;

        // Process 4 elements at a time
        int simdLimit = count - 3;
        while (i < simdLimit)
        {
            var block = Vector128.Create(
                _docIdBlock[i], _docIdBlock[i + 1],
                _docIdBlock[i + 2], _docIdBlock[i + 3]);

            // Compare: each lane becomes -1 (0xFFFFFFFF) if block[lane] >= target
            // GreaterThanOrEqual is (block >= target), mask bits set where true
            var geq = Vector128.GreaterThanOrEqual(block, targetVec);
            uint bits = geq.ExtractMostSignificantBits();

            if (bits != 0)
                return i + System.Numerics.BitOperations.TrailingZeroCount(bits);

            i += 4;
        }

        // Scalar tail
        while (i < count && _docIdBlock[i] < target)
            i++;
        return i;
    }

    /// <summary>
    /// Scalar branchless advance using conditional-move-friendly pattern.
    /// The JIT emits cmov for <c>x = condition ? a : b</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int BranchlessAdvanceScalar(int target, int start, int count)
    {
        int i = start;
        while (i < count && _docIdBlock[i] < target)
            i++;
        return i;
    }

    /// <summary>Finds the first skip entry whose LastDocId ≥ target using binary search.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FindSkipBlock(int target)
    {
        if (_skipCount == 0) return -1;

        int lo = 0, hi = _skipCount - 1;

        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_skipEntries[mid].LastDocId < target)
                lo = mid + 1;
            else
                hi = mid - 1;
        }

        // lo is the first index where LastDocId >= target, or _skipCount if none
        return lo < _skipCount ? lo : -1;
    }

    private void DecodeBlockAt(int blockStart)
    {
        if (_inlineDocId >= 0)
        {
            _docIdBlock[0] = _inlineDocId;
            _freqBlock[0] = _inlineFreq - 1;
            _blockCount = 1;
            _currentBlockIndex = 0;
            return;
        }

        int blockIndex = blockStart / BlockSize;
        int remaining = _docFreq - blockStart;

        if (blockIndex < _skipCount)
            _cursorPosition = _docStartOffset + _skipEntries[blockIndex].DocByteOffset;
        else
            _cursorPosition = _nextBlockOffset;

        _currentBlockIndex = blockIndex;

        if (remaining >= BlockSize && blockIndex < _skipCount)
            DecodeFullBlockAtCurrentPosition();
        else
            DecodeTailAtCurrentPosition(remaining);

        _nextBlockOffset = _cursorPosition;
    }

    private void DecodeFullBlockAtCurrentPosition()
    {
        // On-disk format per block:
        // DocIDs: [numBits:1byte][packed data: numBits*16 bytes]
        // Freqs:  [numBits:1byte][packed data: numBits*16 bytes]

        // Decode doc IDs (delta-encoded)
        using var reader = _docInput.BeginReadSession();
        int docNumBits = reader.ReadByte(ref _cursorPosition);
        if (docNumBits > 32)
            throw new InvalidDataException(
                $"Postings data is corrupt: docNumBits={docNumBits} exceeds 32.");
        int docPackedBytes = docNumBits * 16;
        int prevDocId = _currentBlockIndex > 0
            ? _skipEntries[_currentBlockIndex - 1].LastDocId : 0;

        if (docNumBits == 0)
        {
            // All deltas are zero, so fill with prevDocId (this should not happen in practice).
            Array.Fill(_docIdBlock, prevDocId, 0, BlockSize);
        }
        else
        {
            var docData = reader.BorrowSpan(docPackedBytes, ref _cursorPosition);
            PackedIntCodec.UnpackDelta(docData, docNumBits, prevDocId, _docIdBlock);
        }

        _blockCount = BlockSize;
        if (!_streamHasFreqs)
        {
            Array.Fill(_freqBlock, 0, 0, BlockSize);
            return;
        }

        // Decode frequencies (stored as freq-1, bit-packed with embedded numBits header)
        int freqNumBits = reader.ReadByte(ref _cursorPosition);
        if (freqNumBits > 32)
            throw new InvalidDataException(
                $"Postings data is corrupt: freqNumBits={freqNumBits} exceeds 32.");
        if (freqNumBits == 0)
        {
            Array.Fill(_freqBlock, 0, 0, BlockSize); // all freq-1 = 0, i.e. freq = 1
        }
        else
        {
            int freqPackedBytes = freqNumBits * 16;
            var freqData = reader.BorrowSpan(freqPackedBytes, ref _cursorPosition);
            PackedIntCodec.Unpack(freqData, freqNumBits, _freqBlock);
        }
    }

    private void DecodeTailAtCurrentPosition(int remaining)
    {
        using var reader = _docInput.BeginReadSession();
        int tailCount = _tailHasCount
            ? reader.ReadVarInt(ref _cursorPosition)
            : _docFreq - _blockStart;
        if (tailCount <= 0)
            throw new InvalidDataException(
                "Postings data is corrupt: tail block has zero or negative count.");
        if (tailCount > BlockSize)
            throw new InvalidDataException(
                $"Postings data is corrupt: tailCount={tailCount} exceeds BlockSize={BlockSize}.");
        if (tailCount != remaining)
            throw new InvalidDataException(
                $"Postings data is corrupt: the last block has {tailCount} documents instead of {remaining}.");
        int prevDocId = _currentBlockIndex > 0 && _currentBlockIndex <= _skipCount
            ? _skipEntries[_currentBlockIndex - 1].LastDocId : 0;

        int signs = 0;
        for (int i = 0; i < tailCount; i++)
        {
            int delta = reader.ReadVarIntFast(ref _cursorPosition);
            prevDocId += delta;
            signs |= prevDocId;
            _docIdBlock[i] = prevDocId;
        }

        // The numbers overflowed if any sum is negative, even if later ones have wrapped back.
        if (signs < 0)
            throw new InvalidDataException(
                "Postings data is corrupt: doc ID delta overflow in tail block.");

        if (_streamHasFreqs)
        {
            for (int i = 0; i < tailCount; i++)
                _freqBlock[i] = reader.ReadVarIntFast(ref _cursorPosition);
        }
        else
        {
            Array.Fill(_freqBlock, 0, 0, tailCount);
        }

        _blockCount = tailCount;
    }

    /// <summary>Returns all rented buffers back to <see cref="System.Buffers.ArrayPool{T}"/>.</summary>
    public void Dispose()
    {
        if (_docIdBlock is not null)
            ArrayPool<int>.Shared.Return(_docIdBlock);
        if (_freqBlock is not null)
            ArrayPool<int>.Shared.Return(_freqBlock);
        if (_skipEntries is not null)
            ArrayPool<SkipEntry>.Shared.Return(_skipEntries);
    }
}
