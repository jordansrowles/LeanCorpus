using System.Buffers;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.Postings;

/// <summary>
/// Forward-only cursor over a postings list. Decodes doc IDs and frequencies
/// once into ArrayPool-rented buffers, then yields (DocId, Freq) pairs via MoveNext().
/// Optionally decodes positions when created via <see cref="CreateWithPositions"/>.
/// 
/// <para><b>Lifetime contract:</b> When using the lazy position path, this struct holds a raw
/// <c>byte*</c> pointer into a memory-mapped <see cref="IndexInput"/>. The cursor retains the
/// input mapping until the cursor is disposed, so disposing the source input or its owning
/// searcher waits for active cursor operations to finish.</para>
/// <para><b>Copies:</b> a copy shares its buffers with the original. Read one of them at a time: a
/// span of positions is valid until any copy reads the positions of another document, and moving a
/// copy past a block of 128 documents changes <see cref="DocId"/> and <see cref="Freq"/> of the
/// original. Create a second cursor to read a list in two places.</para>
/// </summary>
public unsafe partial struct PostingsEnum : IDisposable // NOSONAR: S6640, reads postings in mapped memory in place, under a lease on the file.
{
    private int[]? _docIds;
    private int[]? _freqs;
    private readonly int _count;
    private int _index;
    private bool _disposed;

    // Lazy block-at-a-time mode: delegates to BlockPostingsEnum
    // instead of pre-decoding all doc IDs/frequencies into ArrayPool arrays.
    private BlockPostingsEnum _blockEnum;
    private readonly bool _lazyMode;

    // Where the positions of the first document begin, or 0 without positions. The positions of a document are found
    // by skipping those of the documents before it, and only when a caller asks for them.
    private readonly long _positionsStart;

    /// <summary>Whether the term was written with positions, and they can be read here.</summary>
    internal readonly bool HasPositions => _positionsStart != 0;
    private readonly byte* _posBasePtr;

    // Prevents the IndexInput from being disposed/GC'd while this PostingsEnum holds a raw pointer
    private readonly IndexInput? _sourceInput;
    private readonly long _posDataEnd; // exclusive byte offset bound for _posBasePtr reads

    // Version 5 leaves out the number of positions of each document when every one equals the frequency.
    private readonly bool _countsAreFrequencies;

    // Payload support
    private readonly bool _hasPayloads;

    // All copies of this struct reference the same shared state. When any copy is disposed, all
    // other copies detect it, and each sees which document the decoded positions belong to.
    private readonly SharedState? _guard;

    // Thread-static recycled buffers for decoded positions.
    // A 4-slot pool allows reuse when phrase queries create multiple PostingsEnums
    // on the same thread before any are disposed (typical 3-word phrase = 3 PEs).
    private const int PoolCapacity = 4;
    [ThreadStatic] private static int[]?[]? t_lazyPosPool;

    // Do not recycle arrays larger than 1M entries (4 MB).
    private const int MaxRecycledLength = 1_048_576;
    private const int MaxDecodedDocuments = 65_536;

    private static int[] RentLazyPosBuffer(int minLength)
    {
        var pool = t_lazyPosPool;
        if (pool is not null)
        {
            for (int i = 0; i < PoolCapacity; i++)
            {
                var buf = pool[i];
                if (buf is not null && buf.Length >= minLength)
                {
                    pool[i] = null;
                    return buf;
                }
            }
        }
        return ArrayPool<int>.Shared.Rent(minLength);
    }

    private static void ReturnLazyPosBuffer(int[] buffer)
    {
        if (buffer.Length > MaxRecycledLength)
        {
            ArrayPool<int>.Shared.Return(buffer);
            return;
        }
        var pool = t_lazyPosPool ??= new int[PoolCapacity][];
        for (int i = 0; i < PoolCapacity; i++)
        {
            if (pool[i] is null) { pool[i] = buffer; return; }
        }
        int smallest = 0;
        for (int i = 1; i < PoolCapacity; i++)
            if (pool[i]!.Length < pool[smallest]!.Length) smallest = i;
        ArrayPool<int>.Shared.Return(pool[smallest]!);
        pool[smallest] = buffer;
    }

    /// <summary>Gets the total number of documents in this postings list.</summary>
    public int DocFreq => _lazyMode ? _blockEnum.DocFreqCount : _count;

    /// <summary>Gets the current document ID. Before the first document and after the last it is -1 or <see cref="int.MaxValue"/>.</summary>
    public int DocId
    {
        get
        {
            if (!TryEnterLease())
                return -1;
            try
            {
                if (_lazyMode)
                    return _blockEnum.DocId;
                return _index >= 0 && _index < _count ? _docIds![_index] : -1;
            }
            finally
            {
                ExitLease();
            }
        }
    }

    public int Freq
    {
        get
        {
            if (!TryEnterLease())
                return 1;
            try
            {
                if (_lazyMode)
                    return _blockEnum.IsExhausted ? 1 : _blockEnum.Freq;
                return _index >= 0 && _index < _count && _freqs is not null ? _freqs[_index] : 1;
            }
            finally
            {
                ExitLease();
            }
        }
    }

    /// <summary>Gets a value indicating whether the cursor has passed the last document.</summary>
    public bool IsExhausted => _lazyMode ? _blockEnum.IsExhausted : _index >= _count;

    /// <summary>
    /// Gets the underlying BlockPostingsEnum, or throws if the enum was
    /// eagerly decoded (in which case block-level metadata isn't available).
    /// </summary>
    internal BlockPostingsEnum BlockEnum =>
        _lazyMode ? _blockEnum : throw new InvalidOperationException(
            "Block-level metadata is not available for eagerly-decoded postings.");

    /// <summary>
    /// Returns true if this postings enum was created in lazy mode and supports
    /// block-level metadata access via <see cref="BlockEnum"/>.
    /// </summary>
    internal bool HasBlockMetadata => _lazyMode;

    /// <summary>Documents and frequencies that are decoded already, in rented buffers.</summary>
    private PostingsEnum(int[]? docIds, int[]? freqs, int count, IndexInput? sourceInput = null, in PostingsTermMetadata metadata = default)
    {
        _docIds = docIds;
        _freqs = freqs;
        _count = count;
        _index = -1;
        _positionsStart = sourceInput is null ? 0 : metadata.PositionsStart;
        _posBasePtr = sourceInput is null ? null : sourceInput.BasePointer;
        _sourceInput = sourceInput;
        _posDataEnd = sourceInput is null ? 0 : metadata.PositionsEnd;
        _hasPayloads = sourceInput is not null && metadata.HasPayloads;
        _countsAreFrequencies = sourceInput is not null && !metadata.ExplicitPositionCounts;
        _guard = new SharedState();
    }

    /// <summary>Lazy mode: decodes a block of documents at a time.</summary>
    private PostingsEnum(BlockPostingsEnum blockEnum, IndexInput? sourceInput = null, in PostingsTermMetadata metadata = default)
        : this(null, null, 0, sourceInput, metadata)
    {
        _blockEnum = blockEnum;
        _lazyMode = true;
        if (_countsAreFrequencies)
            _guard!.Counts = new PositionCounts(metadata);
    }

    /// <summary>Creates a PostingsEnum by reading from a memory-mapped IndexInput at the specified offset.</summary>
    /// <remarks>Use <see cref="CreateWithPositions"/> when the caller needs positions or payloads.</remarks>
    public static PostingsEnum Create(IndexInput input, long offset)
    {
        var inputLease = input.AcquireLifetimeLease();
        try
        {
            var postings = CreateCore(input, offset);
            if (postings.DocFreq == 0)
                inputLease.Dispose();
            else
                postings.AttachInputLifetimeLease(inputLease);
            return postings;
        }
        catch
        {
            inputLease.Dispose();
            throw;
        }
    }

    private static PostingsEnum CreateCore(IndexInput input, long offset)
    {
        var metadata = PostingsTermMetadata.Read(input, offset);
        if (metadata.DocFreq <= 0) return Empty;

        var blockEnum = BlockPostingsEnum.Create(input, metadata);
        return new PostingsEnum(blockEnum);
    }

    /// <summary>
    /// Creates a PostingsEnum that lazily decodes position data for phrase queries.
    /// Nothing is read of the positions until <see cref="GetCurrentPositions"/> asks for those of a document.
    /// </summary>
    public static PostingsEnum CreateWithPositions(IndexInput input, long offset)
    {
        var inputLease = input.AcquireLifetimeLease();
        try
        {
            var postings = CreateWithPositionsCore(input, offset);
            if (postings.DocFreq == 0)
                inputLease.Dispose();
            else
                postings.AttachInputLifetimeLease(inputLease);
            return postings;
        }
        catch
        {
            inputLease.Dispose();
            throw;
        }
    }

    private static PostingsEnum CreateWithPositionsCore(IndexInput input, long offset)
    {
        var metadata = PostingsTermMetadata.Read(input, offset);
        int docFreq = metadata.DocFreq;
        if (docFreq <= 0) return Empty;

        var positionsInput = metadata.HasPositions ? input : null;
        var blockEnum = BlockPostingsEnum.Create(input, metadata);
        if (docFreq > MaxDecodedDocuments && metadata.HasPositions)
            return new PostingsEnum(blockEnum, positionsInput, metadata);

        int[]? docIds = null;
        int[]? freqs = null;
        try
        {
            docIds = ArrayPool<int>.Shared.Rent(docFreq);
            freqs = ArrayPool<int>.Shared.Rent(docFreq);
            blockEnum.ReadAll(docIds, freqs);
            if (!metadata.HasFreqs)
                freqs.AsSpan(0, docFreq).Fill(1);
            return new PostingsEnum(docIds, freqs, docFreq, positionsInput, metadata);
        }
        catch
        {
            if (docIds is not null)
                ArrayPool<int>.Shared.Return(docIds);
            if (freqs is not null)
                ArrayPool<int>.Shared.Return(freqs);
            throw;
        }
        finally
        {
            blockEnum.Dispose();
        }
    }

    /// <summary>Advances the cursor to the next document. Returns <see langword="true"/> if a document was found.</summary>
    /// <returns><see langword="true"/> if there is a next document; <see langword="false"/> if the list is exhausted.</returns>
    public bool MoveNext()
    {
        if (!TryEnterLease())
            throw new ObjectDisposedException(nameof(PostingsEnum), "This PostingsEnum is a copy of an already-disposed instance.");
        try
        {
            if (_lazyMode)
            {
                if (_blockEnum.NextDoc() == BlockPostingsEnum.NoMoreDocs)
                    return false;
                if (_positionsStart != 0)
                    _index = _blockEnum.CurrentGlobalIndex;
                return true;
            }
            if (++_index < _count)
                return true;
            _index = _count;
            return false;
        }
        finally
        {
            ExitLease();
        }
    }

    /// <summary>
    /// Advances the cursor and returns the current document ID and frequency.
    /// </summary>
    /// <remarks>
    /// Prefer this overload when both values are required. It performs one shared
    /// lifetime-guard operation for the complete cursor step.
    /// </remarks>
    public bool MoveNext(out int docId, out int frequency)
    {
        if (!TryEnterLease())
            throw new ObjectDisposedException(nameof(PostingsEnum), "This PostingsEnum is a copy of an already-disposed instance.");
        try
        {
            return MoveNextUnchecked(out docId, out frequency);
        }
        finally
        {
            ExitLease();
        }
    }

    /// <summary>
    /// Advances without entering the shared disposal guard.
    /// </summary>
    /// <remarks>
    /// Internal search loops may use this only while a segment query or read lease
    /// pins the cursor's backing state for the complete loop.
    /// </remarks>
    internal bool MoveNextUnchecked(out int docId, out int frequency)
    {
        if (_lazyMode)
        {
            if (_blockEnum.NextDoc() == BlockPostingsEnum.NoMoreDocs)
            {
                docId = -1;
                frequency = 1;
                return false;
            }

            if (_positionsStart != 0)
                _index = _blockEnum.CurrentGlobalIndex;
            docId = _blockEnum.DocId;
            frequency = _blockEnum.Freq;
            return true;
        }

        if (++_index < _count)
        {
            docId = _docIds![_index];
            frequency = _freqs is not null ? _freqs[_index] : 1;
            return true;
        }

        _index = _count;
        docId = -1;
        frequency = 1;
        return false;
    }

    /// <summary>
    /// The documents that can be read at once, from the current one on. There must be a current document.
    /// The same rules hold as for <see cref="MoveNextUnchecked"/>.
    /// </summary>
    /// <param name="docIds">The documents, in rising order.</param>
    /// <param name="frequencies">Their frequencies, or empty if every one is 1.</param>
    /// <param name="frequencyOffset">What to add to each frequency.</param>
    internal readonly void GetRunUnchecked(out ReadOnlySpan<int> docIds, out ReadOnlySpan<int> frequencies, out int frequencyOffset)
    {
        if (_lazyMode)
        {
            _blockEnum.GetRun(out docIds, out frequencies);
            frequencyOffset = 1;
            return;
        }

        docIds = _docIds.AsSpan(_index, _count - _index);
        frequencies = _freqs is null ? default : _freqs.AsSpan(_index, _count - _index);
        frequencyOffset = 0;
    }

    /// <summary>Moves on by fewer documents than <see cref="GetRunUnchecked"/> gave. Positions cannot be read afterwards.</summary>
    internal void SkipInRunUnchecked(int count)
    {
        if (_lazyMode)
            _blockEnum.SkipInRun(count);
        else
            _index += count;
    }

    /// <summary>Moves to the first document after those that <see cref="GetRunUnchecked"/> gave. Returns false if there is none.</summary>
    internal bool MoveToNextRunUnchecked()
    {
        if (_lazyMode)
            return _blockEnum.MoveToNextRun();
        _index = _count;
        return false;
    }

    public void Reset()
    {
        if (!TryEnterLease())
            return;
        try
        {
            if (_lazyMode)
                _blockEnum.Reset();
            _index = -1;
        }
        finally
        {
            ExitLease();
        }
    }

    /// <summary>
    /// Advances to the first document >= targetDocId. Returns true if found.
    /// Lazy mode delegates to BlockPostingsEnum skip data for O(log N) seeking.
    /// Eager mode uses binary search on the pre-decoded docId array.
    /// </summary>
    public bool Advance(int targetDocId)
    {
        if (!TryEnterLease())
            return false;
        try
        {
            return AdvanceUnchecked(targetDocId, out _, out _);
        }
        finally
        {
            ExitLease();
        }
    }

    /// <summary>Advances without entering the shared disposal guard.</summary>
    /// <remarks>
    /// Internal search loops may use this only while the cursor's containing lifetime
    /// remains pinned for the complete operation.
    /// </remarks>
    internal bool AdvanceUnchecked(int targetDocId, out int docId, out int frequency)
    {
        if (_lazyMode)
        {
            if (_blockEnum.Advance(targetDocId) == BlockPostingsEnum.NoMoreDocs)
            {
                docId = -1;
                frequency = 1;
                return false;
            }
            if (_positionsStart != 0)
                _index = _blockEnum.CurrentGlobalIndex;
            docId = _blockEnum.DocId;
            frequency = _blockEnum.Freq;
            return true;
        }

        if (_docIds is null || _count == 0)
        {
            docId = -1;
            frequency = 1;
            return false;
        }

        // Callers usually advance a short way, so look in steps that double before searching between the last two.
        int lo = Math.Max(0, _index);
        int hi = lo;
        for (int step = 1; hi < _count && _docIds[hi] < targetDocId; step *= 2)
        {
            lo = hi + 1;
            hi = _count - lo > step ? lo + step : _count;
        }

        while (lo < hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (_docIds[mid] >= targetDocId)
                hi = mid;
            else
                lo = mid + 1;
        }

        int best = lo;
        if (best < _count)
        {
            _index = best;
            docId = _docIds[best];
            frequency = _freqs is not null ? _freqs[best] : 1;
            return true;
        }

        _index = _count;
        docId = -1;
        frequency = 1;
        return false;
    }

    /// <summary>Returns all rented buffers back to <see cref="System.Buffers.ArrayPool{T}"/>.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_guard is not null && !_guard.BeginDispose())
            return;

        if (_lazyMode)
        {
            _blockEnum.Dispose();
            _guard?.ReturnPositionBuffers();
            _guard?.ReleaseReaderLease();
            return;
        }

        if (_docIds is not null)
        {
            ArrayPool<int>.Shared.Return(_docIds);
            _docIds = null;
        }
        if (_freqs is not null)
        {
            ArrayPool<int>.Shared.Return(_freqs);
            _freqs = null;
        }
        _guard?.ReturnPositionBuffers();
        _guard?.ReleaseReaderLease();
    }

    /// <summary>A pre-built empty postings enum that is immediately exhausted.</summary>
    public static PostingsEnum Empty => new(null, null, 0);

    /// <summary>Transfers a segment-state lease to this cursor's shared disposal guard.</summary>
    internal readonly void AttachLifetimeLease(LifetimeLease stateLease)
        => _guard?.AttachLifetimeLease(stateLease);

    private readonly void AttachInputLifetimeLease(IndexInputLifetimeLease lease)
        => _guard?.AttachInputLifetimeLease(lease);

    private readonly bool TryEnterLease() => _guard?.TryEnter() ?? true;

    private readonly void ExitLease() => _guard?.Exit();

    /// <summary>
    /// Reads the frequencies of a long list for the number of positions of each document. It has its own place in the
    /// list, because the documents between two that are asked for have to be counted too.
    /// </summary>
    private sealed class PositionCounts(PostingsTermMetadata term) : IDisposable
    {
        private BlockPostingsEnum _frequencies;
        private bool _open;

        public int FrequencyAt(IndexInput input, int index)
        {
            if (!_open)
            {
                _frequencies = BlockPostingsEnum.Create(input, term);
                _open = true;
            }

            return _frequencies.FrequencyAt(index);
        }

        public void Dispose()
        {
            if (!_open)
                return;
            _open = false;
            _frequencies.Dispose();
        }
    }

    /// <summary>
    /// Lifetime lease and decoded positions, shared by every copy of a <see cref="PostingsEnum"/>.
    /// It grants exactly one disposer ownership of the rented buffers and waits for any
    /// in-progress enum operation before those buffers are returned to their pools.
    /// </summary>
    private sealed class SharedState
    {
        private const int DisposeRequested = int.MinValue;
        private int _state;
        private LifetimeLease _lifetimeLease;
        private bool _hasLifetimeLease;
        private IndexInputLifetimeLease _inputLifetimeLease;
        private bool _hasInputLifetimeLease;

        // The positions decoded last, for whichever copy asked. Copies share one buffer, so the
        // document it belongs to has to be shared too.
        public int[]? PositionBuffer;
        // Where the positions of a document begin that follows the ones read last, or 0 before the first.
        public int NextPositionsIndex;
        public long NextPositions;
        public int DecodedPositionIndex = -1;
        public int DecodedPositionCount;
        public long[]? PayloadByteOffsets;
        public int[]? PayloadLengths;
        // Only for a long list that leaves the number of positions out.
        public PositionCounts? Counts;

        public void ReturnPositionBuffers()
        {
            DecodedPositionIndex = -1;
            Counts?.Dispose();
            if (PositionBuffer is not null)
            {
                ReturnLazyPosBuffer(PositionBuffer);
                PositionBuffer = null;
            }
            if (PayloadByteOffsets is not null)
            {
                ArrayPool<long>.Shared.Return(PayloadByteOffsets);
                PayloadByteOffsets = null;
            }
            if (PayloadLengths is not null)
            {
                ArrayPool<int>.Shared.Return(PayloadLengths);
                PayloadLengths = null;
            }
        }

        public void AttachLifetimeLease(LifetimeLease stateLease)
        {
            _lifetimeLease = stateLease;
            _hasLifetimeLease = true;
        }

        public void AttachInputLifetimeLease(IndexInputLifetimeLease lease)
        {
            _inputLifetimeLease = lease;
            _hasInputLifetimeLease = true;
        }

        public void ReleaseReaderLease()
        {
            // Release the mapping lease before the cache lease. Releasing the cache
            // lease can synchronously evict and dispose the segment state, whose
            // IndexInput.Dispose() must not wait on this cursor's own mapping lease.
            if (_hasInputLifetimeLease)
            {
                _hasInputLifetimeLease = false;
                _inputLifetimeLease.Dispose();
            }
            if (_hasLifetimeLease)
            {
                _hasLifetimeLease = false;
                _lifetimeLease.Dispose();
            }
        }

        public bool TryEnter()
        {
            while (true)
            {
                int state = Volatile.Read(ref _state);
                if (state < 0)
                    return false;

                if (Interlocked.CompareExchange(ref _state, state + 1, state) == state)
                    return true;
            }
        }

        public void Exit() => Interlocked.Decrement(ref _state);

        public bool BeginDispose()
        {
            while (true)
            {
                int state = Volatile.Read(ref _state);
                if (state < 0)
                    return false;

                if (Interlocked.CompareExchange(ref _state, state | DisposeRequested, state) != state)
                    continue;

                var spinner = new SpinWait();
                while (Volatile.Read(ref _state) != DisposeRequested)
                    spinner.SpinOnce();
                return true;
            }
        }
    }

    /// <summary>Reads only the document frequency of the term record at <paramref name="offset"/>.</summary>
    internal static int ReadDocFreq(IndexInput input, long offset)
        => PostingsTermMetadata.ReadDocFreq(input, offset);

    /// <summary>
    /// Validates the postings file header. Returns the format version.
    /// Should be called when opening a segment, before using Create/CreateWithPositions.
    /// </summary>
    public static byte ValidateFileHeader(IndexInput input)
    {
        input.Seek(0);
        byte version = PostingsFileHeader.ReadVersion(input);
        if (version > CodecConstants.PostingsVersion)
            throw new InvalidDataException(
                $"Unsupported postings (.pos) format version {version}. " +
                $"This build supports up to version {CodecConstants.PostingsVersion}. " +
                "Please upgrade LeanCorpus.");
        PostingsFileHeader.RememberVersion(input, version);
        return version;
    }
}
