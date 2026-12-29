using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.Postings;

/// <summary>
/// The single writer of version 5 postings terms: doc blocks, skip data, positions and the term record.
/// </summary>
/// <remarks>
/// <para>Usage per term: <see cref="StartTerm"/>, one <see cref="AddPosting"/> per document in doc ID
/// order, <see cref="FinishDocuments"/>, then for terms with positions one
/// <see cref="StartDocumentPositions"/> per document followed by its position deltas and payloads
/// written to <see cref="Output"/> (or <see cref="WritePositions"/>), and finally
/// <see cref="FinishTerm"/>, which writes the record and returns its offset for the term dictionary.</para>
/// <para>The record layout is described on <see cref="PostingsTermMetadata"/>. Per-document position
/// counts are omitted when every count equals the stored frequency; a count of -1 passed to
/// <see cref="AddPosting"/> means the caller does not know it yet, which keeps explicit counts.</para>
/// </remarks>
internal sealed class PostingsTermEncoder
{
    private readonly ISequentialIndexOutput _output;
    private readonly BlockPostingsWriter _blockWriter;

    private int[] _freqs = new int[16];
    private int _docCount;
    private int _firstDocId;
    private int _lastDocId;
    private bool _hasFreqs;
    private bool _hasPositions;
    private bool _hasPayloads;
    private bool _countsMatchFreqs;
    private bool _explicitCounts;
    private TermState _state;
    private long _docStart;
    private long _skipStart;
    private long _positionsStart;
    private int _positionDocIndex;

    private enum TermState : byte
    {
        Idle,
        Documents,
        Positions,
    }

    internal PostingsTermEncoder(ISequentialIndexOutput output)
    {
        _output = output;
        _blockWriter = new BlockPostingsWriter(output);
    }

    /// <summary>The body output, for streaming position deltas and payloads after <see cref="StartDocumentPositions"/>.</summary>
    internal ISequentialIndexOutput Output => _output;

    /// <summary>Whether the current term stores per-document position counts. Valid after <see cref="FinishDocuments"/>.</summary>
    internal bool ExplicitPositionCounts => _explicitCounts;

    /// <summary>Number of postings added to the current term.</summary>
    internal int DocumentCount => _docCount;

    internal void StartTerm(bool hasFreqs, bool hasPositions, bool hasPayloads)
    {
        if (_state != TermState.Idle)
            throw new InvalidOperationException("The previous postings term was not finished.");
        if (hasPayloads && !hasPositions)
            throw new ArgumentException("Payloads require positions.", nameof(hasPayloads));

        _hasFreqs = hasFreqs;
        _hasPositions = hasPositions;
        _hasPayloads = hasPayloads;
        _countsMatchFreqs = true;
        _explicitCounts = false;
        _docCount = 0;
        _firstDocId = -1;
        _lastDocId = -1;
        _positionDocIndex = 0;
        _docStart = _output.Position;
        _blockWriter.StartTerm(hasFreqs);
        _state = TermState.Documents;
    }

    /// <summary>Adds one posting.</summary>
    /// <param name="docId">The document ID, strictly greater than the previous posting's.</param>
    /// <param name="freq">The term frequency; stored as 1 when the term has no frequencies.</param>
    /// <param name="norm">The quantised norm used for block impact metadata.</param>
    /// <param name="positionCount">The document's position count, or -1 when not known before positions are written.</param>
    internal void AddPosting(int docId, int freq, byte norm, int positionCount)
    {
        if (_state != TermState.Documents)
            throw new InvalidOperationException("Postings can only be added between StartTerm and FinishDocuments.");
        if (docId <= _lastDocId)
            throw new InvalidDataException($"Postings doc IDs must be strictly increasing, but {docId} followed {_lastDocId}.");

        int storedFreq = _hasFreqs ? freq : 1;
        if (storedFreq <= 0)
            throw new ArgumentOutOfRangeException(nameof(freq), freq, "Term frequencies must be positive.");

        if (_hasPositions && positionCount != storedFreq)
            _countsMatchFreqs = false;

        if (_docCount == _freqs.Length)
            Array.Resize(ref _freqs, _freqs.Length * 2);
        _freqs[_docCount++] = storedFreq;
        if (_firstDocId < 0)
            _firstDocId = docId;
        _lastDocId = docId;
        _blockWriter.AddPosting(docId, storedFreq, norm);
    }

    /// <summary>
    /// Ends the document stream for the current term. Returns whether per-document position counts
    /// must be written before each document's positions.
    /// </summary>
    internal bool FinishDocuments()
    {
        if (_state != TermState.Documents)
            throw new InvalidOperationException("FinishDocuments must follow StartTerm.");

        if (_docCount > 1)
        {
            var metadata = _blockWriter.FinishTerm();
            _skipStart = metadata.SkipOffset;
        }
        else
        {
            // Inline singletons and empty terms write no document stream.
            _skipStart = _output.Position;
        }

        _positionsStart = _output.Position;
        _explicitCounts = _hasPositions && !_countsMatchFreqs;
        _state = TermState.Positions;
        return _explicitCounts;
    }

    /// <summary>
    /// Begins the next document's positions, writing its count when counts are explicit. In derived
    /// mode the count must equal the frequency stored for that document.
    /// </summary>
    internal void StartDocumentPositions(int positionCount)
    {
        if (_state != TermState.Positions || !_hasPositions)
            throw new InvalidOperationException("Positions can only be written after FinishDocuments for a term with positions.");
        if (_positionDocIndex >= _docCount)
            throw new InvalidOperationException("More position blocks were written than postings.");
        if (positionCount < 0)
            throw new ArgumentOutOfRangeException(nameof(positionCount), positionCount, "Position counts must be non-negative.");

        if (_explicitCounts)
            _output.WriteVarInt(positionCount);
        else if (positionCount != _freqs[_positionDocIndex])
            throw new InvalidOperationException(
                $"Position count {positionCount} differs from the stored frequency {_freqs[_positionDocIndex]} for a term with derived counts.");

        _positionDocIndex++;
    }

    /// <summary>
    /// Begins the positions of several documents, which the caller copies to <see cref="Output"/> as another version 5
    /// term stores them. That term has to agree on <see cref="ExplicitPositionCounts"/> and on payloads.
    /// </summary>
    internal void StartCopiedPositions(int documents)
    {
        if (_state != TermState.Positions || !_hasPositions)
            throw new InvalidOperationException("Positions can only be written after FinishDocuments for a term with positions.");
        if (documents > _docCount - _positionDocIndex)
            throw new InvalidOperationException("More position blocks were written than postings.");
        _positionDocIndex += documents;
    }

    /// <summary>Writes one document's positions and optional payloads.</summary>
    internal void WritePositions(ReadOnlySpan<int> positions, ReadOnlySpan<byte[]> payloads = default)
    {
        StartDocumentPositions(positions.Length);
        int previous = 0;
        for (int i = 0; i < positions.Length; i++)
        {
            _output.WriteVarInt(positions[i] - previous);
            previous = positions[i];
            if (_hasPayloads)
            {
                ReadOnlySpan<byte> payload = i < payloads.Length ? payloads[i] : default;
                _output.WriteVarInt(payload.Length);
                if (payload.Length > 0)
                    _output.WriteBytes(payload);
            }
        }
    }

    /// <summary>
    /// Writes the term record and returns its offset, or -1 when the term has no postings (nothing is
    /// written and the term must not be added to the dictionary).
    /// </summary>
    internal long FinishTerm()
    {
        if (_state == TermState.Documents)
            FinishDocuments();
        if (_state != TermState.Positions)
            throw new InvalidOperationException("FinishTerm must follow StartTerm.");
        _state = TermState.Idle;

        if (_docCount == 0)
        {
            if (_output.Position != _docStart)
                throw new InvalidOperationException("A postings term without documents wrote body bytes.");
            return -1;
        }

        if (_hasPositions && _positionDocIndex != _docCount)
            throw new InvalidOperationException(
                $"Positions were written for {_positionDocIndex} of {_docCount} documents.");

        long recordOffset = _output.Position;
        byte flags = 0;
        if (_hasFreqs) flags |= PostingsTermMetadata.FlagHasFreqs;
        if (_hasPositions) flags |= PostingsTermMetadata.FlagHasPositions;
        if (_hasPayloads) flags |= PostingsTermMetadata.FlagHasPayloads;
        if (_explicitCounts) flags |= PostingsTermMetadata.FlagExplicitPositionCounts;
        long positionBytes = recordOffset - _positionsStart;
        if (!_hasPositions && positionBytes != 0)
            throw new InvalidOperationException("A postings term without positions wrote position bytes.");

        if (_docCount == 1)
        {
            _output.WriteByte((byte)(flags | PostingsTermMetadata.FlagInlineSingleton));
            _output.WriteVarInt(_firstDocId);
            if (_hasFreqs)
                _output.WriteVarInt(_freqs[0]);
            if (_hasPositions)
                _output.WriteVarInt64(positionBytes);
            return recordOffset;
        }

        _output.WriteByte(flags);
        _output.WriteVarInt(_docCount);
        _output.WriteVarInt64(_skipStart - _docStart);
        if (_docCount >= PackedIntCodec.BlockSize)
            _output.WriteVarInt64(_positionsStart - _skipStart);
        else if (_positionsStart != _skipStart)
            throw new InvalidOperationException("Skip data was written for a term without a full block.");
        if (_hasPositions)
            _output.WriteVarInt64(positionBytes);
        return recordOffset;
    }
}
