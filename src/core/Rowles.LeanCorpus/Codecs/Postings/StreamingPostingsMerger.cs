using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.Fst;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.Postings;

/// <summary>
/// Streaming k-way merge of per-segment postings into a single merged segment.
/// Iterates terms in sorted order across all source segments without ever
/// materialising the full term-doc map in memory. Position data is copied
/// as it is stored, for as many documents at a time as follow each other.
/// </summary>
internal static class StreamingPostingsMerger
{
    /// <summary>
    /// One source segment for the merge. The DocIdMap maps source local
    /// doc IDs to merged doc IDs; entries containing -1 are dropped (deleted).
    /// </summary>
    internal sealed class Source
    {
        internal required Func<string, IndexInput> OpenInput { get; init; }
        internal required int[] DocIdMap { get; init; }
    }

    /// <summary>Terms merged between cancellation checkpoints (a power of two).</summary>
    private const int CheckpointInterval = 4096;

    internal static void Merge(IReadOnlyList<Source> sources, string posOutputPath, string dicOutputPath,
        CodecCatalog? catalog = null, Action? checkpoint = null)
    {
        var cursors = new List<Cursor>(sources.Count);
        try
        {
            foreach (var s in sources)
            {
                var c = Cursor.Open(s, cursors.Count);
                if (c.HasMore)
                    cursors.Add(c);
                else
                    c.Dispose();
            }

            // Write the current streaming header and version 5 term records.
            using var posOutput = new IndexOutput(posOutputPath);
            var descriptor = (catalog ?? CodecCatalog.Default).GetFile("leancorpus.postings.data");
            using var frame = CodecFileWriter.Begin(posOutput, descriptor);
            var terms = new TermMerger(frame.Output, KeepsSourceOrder(cursors));
            // Terms come in UTF-8 byte order, as the dictionary needs them, and metadata offsets are absolute file positions.
            var dictionary = new FstBuilder();

            // Min-heap of cursors, ordered by current term and then source order.
            var heap = new PriorityQueue<Cursor, (byte[] Term, int Ordinal)>(cursors.Count, TermAndOrdinalComparer.Instance);
            foreach (var cursor in cursors)
                heap.Enqueue(cursor, (cursor.CurrentTerm, cursor.Ordinal));

            var participants = new List<Cursor>(cursors.Count);
            byte[] field = [];
            int termsSinceCheckpoint = 0;

            while (heap.TryPeek(out _, out var first))
            {
                if (checkpoint is not null && ++termsSinceCheckpoint == CheckpointInterval)
                {
                    termsSinceCheckpoint = 0;
                    checkpoint();
                }

                byte[] term = first.Term;
                participants.Clear();
                while (heap.TryPeek(out var source, out var next) && next.Term.AsSpan().SequenceEqual(term))
                {
                    source.DecodePostings();
                    participants.Add(source);
                    source.Advance();
                    // Replacing the first entry moves entries once, where removing and adding one would do it twice.
                    if (source.HasMore)
                        heap.DequeueEnqueue(source, (source.CurrentTerm, source.Ordinal));
                    else
                        heap.Dequeue();
                }

                int separator = term.AsSpan().IndexOf((byte)0);
                var termField = separator < 0 ? term : term.AsSpan(0, separator);
                if (field.Length == 0 || !termField.SequenceEqual(field))
                {
                    field = termField.ToArray();
                    string fieldName = Encoding.UTF8.GetString(field);
                    foreach (var cursor in cursors)
                        cursor.SelectField(fieldName);
                }

                if (terms.Merge(participants, out long metadataOffset))
                    dictionary.Add(term, metadataOffset);
            }

            frame.Complete();
            TermDictionaryWriter.WriteBlob(dicOutputPath, dictionary.Finish(), catalog: catalog);
        }
        finally
        {
            foreach (var c in cursors) c.Dispose();
        }
    }

    /// <summary>
    /// Whether the merged segment holds the documents of the first source, then those of the second, and so on, each in
    /// their own order. That is so unless the index is sorted.
    /// </summary>
    private static bool KeepsSourceOrder(List<Cursor> cursors)
    {
        int last = -1;
        foreach (var cursor in cursors)
        {
            foreach (int docId in cursor.DocIdMap)
            {
                if (docId < 0)
                    continue;
                if (docId <= last)
                    return false;
                last = docId;
            }
        }

        return true;
    }

    private sealed class TermAndOrdinalComparer : IComparer<(byte[] Term, int Ordinal)>
    {
        internal static readonly TermAndOrdinalComparer Instance = new();

        public int Compare((byte[] Term, int Ordinal) x, (byte[] Term, int Ordinal) y)
        {
            int order = x.Term.AsSpan().SequenceCompareTo(y.Term);
            return order != 0 ? order : x.Ordinal.CompareTo(y.Ordinal);
        }
    }

    /// <summary>Writes one merged term after another.</summary>
    private sealed class TermMerger(ISequentialIndexOutput output, bool keepsSourceOrder)
    {
        private readonly PostingsTermEncoder _encoder = new(output);
        // Used only when the documents of several sources mix.
        private readonly PriorityQueue<Cursor, int> _queue = new();
        private readonly List<(Cursor Source, int Posting)> _mixed = [];

        /// <summary>Merges the term that some sources have read last. Returns whether any document is left.</summary>
        internal bool Merge(List<Cursor> sources, out long metadataOffset)
        {
            bool hasFreqs = false;
            bool hasPositions = false;
            bool hasPayloads = false;
            foreach (var source in sources)
            {
                hasFreqs |= source.HasFreqs;
                hasPositions |= source.HasPositions;
                hasPayloads |= source.HasPayloads;
            }

            _encoder.StartTerm(hasFreqs, hasPositions, hasPayloads);
            if (keepsSourceOrder || sources.Count == 1 && sources[0].KeepsOrder)
            {
                foreach (var source in sources)
                    AddPostings(source);
            }
            else
            {
                AddMixedPostings(sources);
            }

            _encoder.FinishDocuments();
            if (hasPositions)
            {
                if (keepsSourceOrder || sources.Count == 1 && sources[0].KeepsOrder)
                {
                    foreach (var source in sources)
                        source.CopyPositions(_encoder, hasPayloads);
                }
                else
                {
                    // Each source's documents keep their order, so its positions are read from start to end.
                    foreach (var (source, posting) in _mixed)
                        source.CopyPositions(_encoder, posting, hasPayloads);
                }
            }

            metadataOffset = _encoder.FinishTerm();
            return metadataOffset >= 0;
        }

        private void AddPostings(Cursor source)
        {
            var newDocIds = source.NewDocIds;
            for (int posting = 0; posting < newDocIds.Length; posting++)
            {
                if (newDocIds[posting] >= 0)
                    _encoder.AddPosting(newDocIds[posting], source.GetFrequency(posting), source.GetNorm(posting), source.GetPositionCount(posting));
            }
        }

        private void AddMixedPostings(List<Cursor> sources)
        {
            _mixed.Clear();
            foreach (var source in sources)
            {
                if (source.TryMoveToNextPosting())
                    _queue.Enqueue(source, source.CurrentNewDocId);
            }

            while (_queue.TryDequeue(out var source, out int newDocId))
            {
                int posting = source.CurrentPosting;
                _encoder.AddPosting(newDocId, source.GetFrequency(posting), source.GetNorm(posting), source.GetPositionCount(posting));
                _mixed.Add((source, posting));
                if (source.TryMoveToNextPosting())
                    _queue.Enqueue(source, source.CurrentNewDocId);
            }
        }
    }

    /// <summary>One source's terms, and the postings of its current term.</summary>
    private sealed class Cursor : IDisposable
    {
        private readonly TermDictionaryReader _dic;
        private readonly IndexInput _pos;
        // Held until the merge ends, so that the many short reads need no scope of their own.
        private IndexInputLifetimeLease _posLease;
        private readonly byte _version;
        private readonly IEnumerator<(byte[] Term, long Offset)> _terms;
        private readonly Dictionary<string, byte[]> _norms;
        private byte[]? _fieldNorms;

        // The term that was read last. The arrays are kept from term to term.
        private int[] _docIds = [];
        private int[] _newDocIds = [];
        private int[] _frequencies = [];
        private int _count;
        private bool _dropsDocuments;
        private bool _explicitCounts;

        // Where the positions of the posting that is copied next start, and where the last ones end if that is known.
        private long _positions;
        private long _positionsEnd;
        private int _positionsPosting;

        private Cursor(Source source, int ordinal, TermDictionaryReader dic, IndexInput pos, byte version,
            IEnumerator<(byte[], long)> terms, Dictionary<string, byte[]> norms)
        {
            _version = version;
            DocIdMap = source.DocIdMap;
            Ordinal = ordinal;
            _dic = dic;
            _pos = pos;
            _terms = terms;
            _norms = norms;
            KeepsOrder = IsAscending(source.DocIdMap);
            Advance();
            _posLease = pos.AcquireLifetimeLease();
        }

        internal static Cursor Open(Source src, int ordinal)
        {
            TermDictionaryReader? dic = null;
            IndexInput? pos = null;
            try
            {
                dic = TermDictionaryReader.Open(src.OpenInput(".dic"));
                pos = src.OpenInput(".pos");
                pos.Prefetch();
                byte version = PostingsFileHeader.ReadVersion(pos);
                PostingsFileHeader.RememberVersion(pos, version);
                var terms = dic.EnumerateEncodedTerms().GetEnumerator();
                return new Cursor(src, ordinal, dic, pos, version, terms, NormsReader.Read(src.OpenInput(".nrm")).Norms);
            }
            catch
            {
                pos?.Dispose();
                dic?.Dispose();
                throw;
            }
        }

        internal int[] DocIdMap { get; }
        internal int Ordinal { get; }

        /// <summary>Whether the documents that are left keep their order in the merged segment.</summary>
        internal bool KeepsOrder { get; }

        internal bool HasMore { get; private set; }
        internal byte[] CurrentTerm => _terms.Current.Term;
        internal bool HasFreqs { get; private set; }
        internal bool HasPositions { get; private set; }
        internal bool HasPayloads { get; private set; }

        /// <summary>The merged document ID of each posting, or -1 for a document that is left out.</summary>
        internal ReadOnlySpan<int> NewDocIds => _newDocIds.AsSpan(0, _count);

        internal int CurrentPosting { get; private set; }
        internal int CurrentNewDocId => _newDocIds[CurrentPosting];

        internal void Advance() => HasMore = _terms.MoveNext();

        internal void SelectField(string fieldName) => _norms.TryGetValue(fieldName, out _fieldNorms);

        internal int GetFrequency(int posting) => _frequencies[posting];

        /// <summary>The number of positions of a posting, or -1 if only reading the positions tells.</summary>
        internal int GetPositionCount(int posting)
        {
            if (!HasPositions)
                return 0;
            return _explicitCounts ? -1 : _frequencies[posting];
        }

        internal byte GetNorm(int posting)
        {
            int docId = _docIds[posting];
            return _fieldNorms is not null && (uint)docId < (uint)_fieldNorms.Length ? _fieldNorms[docId] : (byte)0;
        }

        /// <summary>Reads the documents and frequencies of the current term, and finds its positions.</summary>
        internal void DecodePostings()
        {
            long offset = _terms.Current.Offset;
            var metadata = PostingsTermMetadata.Read(_pos, offset, _version);
            _count = metadata.DocFreq;
            HasFreqs = metadata.HasFreqs;
            HasPositions = metadata.HasPositions && _count > 0;
            HasPayloads = metadata.HasPayloads && _count > 0;
            CurrentPosting = -1;
            _positionsPosting = 0;
            _dropsDocuments = false;
            _explicitCounts = metadata.ExplicitPositionCounts;
            _positions = metadata.PositionsStart;
            if (metadata.IsInlineSingleton)
            {
                EnsureCapacity(PackedIntCodec.BlockSize);
                _docIds[0] = metadata.InlineDocId;
                _frequencies[0] = metadata.InlineFreq;
            }
            else if (_count is > 0 and < PackedIntCodec.BlockSize)
            {
                DecodeShortList(metadata);
            }
            else
            {
                using var postings = BlockPostingsEnum.Create(_pos, metadata);
                EnsureCapacity(_count);
                postings.ReadAll(_docIds, _frequencies);
            }

            // From version 4 on, a term's metadata follows its positions.
            _positionsEnd = _version >= PostingsFileHeader.V4 ? offset : -1;
            if (HasPositions && _positionsEnd >= 0 && _positions > offset)
                throw new InvalidDataException("Postings data is corrupt: a term's metadata lies before the end of its postings.");
            if (!HasFreqs)
                _frequencies.AsSpan(0, _count).Fill(1);

            int[] docIdMap = DocIdMap;
            for (int posting = 0; posting < _count; posting++)
            {
                int docId = _docIds[posting];
                int newDocId = (uint)docId < (uint)docIdMap.Length ? docIdMap[docId] : -1;
                _newDocIds[posting] = newDocId;
                _dropsDocuments |= newDocId < 0;
            }
        }

        /// <summary>
        /// Reads a list without a full block: a count before version 5, the distance to each document, and each frequency less
        /// one. Most terms are in few documents, and for them this is several times as fast as the general reader.
        /// </summary>
        private void DecodeShortList(in PostingsTermMetadata metadata)
        {
            EnsureCapacity(PackedIntCodec.BlockSize);
            long position = metadata.DocStart;
            var data = _pos.BorrowSpan(checked((int)(metadata.SkipStart - metadata.DocStart)), ref position);
            int offset = 0;
            if (!metadata.IsV5
                && (BinaryPrimitives.ReadInt32LittleEndian(_pos.BorrowSpan(sizeof(int), ref position)) != 0 || VarInts.Read(data, ref offset) != _count))
                throw new InvalidDataException("Postings data is corrupt: a term has a different number of documents than its metadata says.");

            int docId = 0;
            for (int posting = 0; posting < _count; posting++)
            {
                docId = checked(docId + VarInts.Read(data, ref offset));
                _docIds[posting] = docId;
            }

            for (int posting = 0; posting < _count && metadata.DocStreamHasFreqs; posting++)
                _frequencies[posting] = checked(VarInts.Read(data, ref offset) + 1);
            if (offset != data.Length)
                throw new InvalidDataException("Postings data is corrupt: a term's documents do not end where its skip entries start.");
        }

        internal bool TryMoveToNextPosting()
        {
            while (++CurrentPosting < _count)
            {
                if (_newDocIds[CurrentPosting] >= 0)
                    return true;
            }

            return false;
        }

        /// <summary>Copies the positions of every document that is left, for the term that was read last.</summary>
        /// <param name="encoder">The writer of the merged term.</param>
        /// <param name="writePayloads">Whether the merged term stores payloads. This source need not.</param>
        internal void CopyPositions(PostingsTermEncoder encoder, bool writePayloads)
        {
            if (HasPositions && !_dropsDocuments && _positionsEnd >= 0 && writePayloads == HasPayloads
                && encoder.ExplicitPositionCounts == _explicitCounts)
            {
                encoder.StartCopiedPositions(_count);
                while (_positions < _positionsEnd)
                    encoder.Output.WriteBytes(_pos.BorrowSpan((int)Math.Min(_positionsEnd - _positions, int.MaxValue), ref _positions));
                return;
            }

            for (int posting = 0; posting < _count; posting++)
            {
                if (_newDocIds[posting] >= 0)
                    CopyPositions(encoder, posting, writePayloads);
            }
        }

        /// <summary>Copies the positions of one document. Those of the documents before it are passed over.</summary>
        internal void CopyPositions(PostingsTermEncoder encoder, int posting, bool writePayloads)
        {
            if (!HasPositions)
            {
                // Another source stored positions, so readers expect some for every document.
                encoder.StartDocumentPositions(0);
                return;
            }

            while (true)
            {
                long start = _positions;
                long limit = _positionsEnd >= 0 ? _positionsEnd : _pos.Length;
                var positions = new PositionReader(_pos.BorrowSpan((int)Math.Min(limit - start, int.MaxValue), ref start), HasPayloads);
                int current = _positionsPosting++;
                int offset = 0;
                int count = _explicitCounts ? VarInts.Read(positions.Data, ref offset) : _frequencies[current];
                if (current < posting)
                {
                    _positions += positions.Skip(offset, count);
                    continue;
                }

                encoder.StartDocumentPositions(count);
                if (writePayloads == HasPayloads)
                {
                    int end = positions.Skip(offset, count);
                    encoder.Output.WriteBytes(positions.Data[offset..end]);
                    _positions += end;
                }
                else
                {
                    _positions += positions.CopyWithEmptyPayloads(encoder.Output, offset, count);
                }

                return;
            }
        }

        private void EnsureCapacity(int count)
        {
            if (_docIds.Length >= count)
                return;
            ReturnArrays();
            _docIds = ArrayPool<int>.Shared.Rent(count);
            _newDocIds = ArrayPool<int>.Shared.Rent(count);
            _frequencies = ArrayPool<int>.Shared.Rent(count);
        }

        private void ReturnArrays()
        {
            foreach (int[] array in (ReadOnlySpan<int[]>)[_docIds, _newDocIds, _frequencies])
            {
                if (array.Length > 0)
                    ArrayPool<int>.Shared.Return(array);
            }

            _docIds = _newDocIds = _frequencies = [];
        }

        private static bool IsAscending(int[] docIdMap)
        {
            int last = -1;
            foreach (int docId in docIdMap)
            {
                if (docId < 0)
                    continue;
                if (docId <= last)
                    return false;
                last = docId;
            }

            return true;
        }

        public void Dispose()
        {
            ReturnArrays();
            _terms.Dispose();
            _posLease.Dispose();
            _pos.Dispose();
            _dic.Dispose();
        }
    }

    /// <summary>Reads the stored positions of one document at a time: each position with its payload.</summary>
    private readonly ref struct PositionReader(ReadOnlySpan<byte> data, bool hasPayloads)
    {
        internal ReadOnlySpan<byte> Data { get; } = data;

        /// <summary>Passes over some positions, and returns where they end.</summary>
        internal int Skip(int offset, int count)
        {
            for (; count > 0; count--)
            {
                VarInts.Skip(Data, ref offset);
                if (hasPayloads)
                    SkipPayload(ref offset);
            }

            return offset;
        }

        /// <summary>Copies some positions, which have no payloads, for a term that stores them. Returns where they end.</summary>
        internal int CopyWithEmptyPayloads(ISequentialIndexOutput output, int offset, int count)
        {
            for (; count > 0; count--)
            {
                int start = offset;
                VarInts.Skip(Data, ref offset);
                output.WriteBytes(Data[start..offset]);
                output.WriteVarInt(0);
            }

            return offset;
        }

        private void SkipPayload(ref int offset)
        {
            int length = VarInts.Read(Data, ref offset);
            if (length > Data.Length - offset)
                throw VarInts.Truncated();
            offset += length;
        }
    }

    /// <summary>Reads numbers of one to five bytes that are not negative.</summary>
    private static class VarInts
    {
        internal static int Read(ReadOnlySpan<byte> data, ref int offset)
        {
            int value = 0;
            for (int shift = 0; shift < 35; shift += 7)
            {
                if ((uint)offset >= (uint)data.Length)
                    throw Truncated();
                byte next = data[offset++];
                value |= (next & 0x7F) << shift;
                if ((next & 0x80) != 0)
                    continue;
                if (value < 0)
                    break;
                return value;
            }

            throw new InvalidDataException("Postings data is corrupt: a number is not valid.");
        }

        internal static void Skip(ReadOnlySpan<byte> data, ref int offset)
        {
            do
            {
                if ((uint)offset >= (uint)data.Length)
                    throw Truncated();
            }
            while ((data[offset++] & 0x80) != 0);
        }

        internal static InvalidDataException Truncated() => new("Postings data is corrupt: the postings of a term are truncated.");
    }
}
