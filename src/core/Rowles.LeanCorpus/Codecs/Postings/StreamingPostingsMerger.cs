using Rowles.LeanCorpus.Codecs.CodecKit;
using System.Buffers;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.Postings;

/// <summary>
/// Streaming k-way merge of per-segment postings into a single merged segment.
/// Iterates terms in sorted order across all source segments without ever
/// materialising the full term-doc map in memory. Position data is streamed
/// doc-by-doc from source cursors directly to the merged output.
/// </summary>
internal static class StreamingPostingsMerger
{
    /// <summary>
    /// Result of a streaming merge: the sorted term list and the per-term
    /// .pos offsets needed to write the .dic file.
    /// </summary>
    internal readonly record struct Result(List<string> SortedTerms, Dictionary<string, long> Offsets);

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

    internal static Result Merge(IReadOnlyList<Source> sources, string posOutputPath, string dicOutputPath,
        CodecCatalog? catalog = null, Action? checkpoint = null)
    {
        var cursors = new List<Cursor>(sources.Count);
        var cursorNorms = new List<NormsData>(sources.Count);
        try
        {
            foreach (var s in sources)
            {
                var c = Cursor.Open(s);
                if (c.HasMore)
                {
                    cursors.Add(c);
                    cursorNorms.Add(NormsReader.Read(s.OpenInput(".nrm")));
                }
                else
                {
                    c.Dispose();
                }
            }

            // Write the current streaming header and version 5 term records.
            using var posOutput = new IndexOutput(posOutputPath, dropPageCache: true);
            var descriptor = (catalog ?? CodecCatalog.Default).GetFile("leancorpus.postings.data");
            using var frame = CodecFileWriter.Begin(posOutput, descriptor);
            var bodyOutput = frame.Output;
            var encoder = new PostingsTermEncoder(bodyOutput);

            var sortedTerms = new List<string>();
            var offsets = new Dictionary<string, long>(StringComparer.Ordinal);

            // Min-heap of cursor indices, ordered by current term and then source order.
            var heap = new PriorityQueue<int, (string Term, int Idx)>(cursors.Count, TermAndIndexComparer.Instance);
            for (int i = 0; i < cursors.Count; i++)
                heap.Enqueue(i, (cursors[i].CurrentTerm, i));

            var participants = new List<int>(cursors.Count);
            int termsSinceCheckpoint = 0;

            while (heap.Count > 0)
            {
                if (checkpoint is not null && ++termsSinceCheckpoint == CheckpointInterval)
                {
                    termsSinceCheckpoint = 0;
                    checkpoint();
                }
                heap.TryPeek(out _, out var minPriority);
                string currentTerm = minPriority.Term;

                participants.Clear();
                while (heap.Count > 0 && heap.TryPeek(out _, out var topPriority) &&
                       TermOrder.CompareUtf8Order(topPriority.Term, currentTerm) == 0)
                {
                    participants.Add(heap.Dequeue());
                }

                participants.Sort();

                bool hasFreqs = false;
                bool hasPositions = false;
                bool hasPayloads = false;
                foreach (int idx in participants)
                {
                    var sourceMetadata = cursors[idx].ReadCurrentMetadata();
                    hasFreqs |= sourceMetadata.HasFreqs;
                    hasPositions |= sourceMetadata.HasPositions;
                    hasPayloads |= sourceMetadata.HasPayloads;
                }

                encoder.StartTerm(hasFreqs, hasPositions, hasPayloads);

                string fieldName = QualifiedTermHelpers.GetFieldName(currentTerm).ToString();

                var decodedSources = new List<DecodedPostingSource>(participants.Count);
                var orderedPostings = new List<(DecodedPostingSource Source, int PostingIndex)>();
                var postingQueue = new PriorityQueue<DecodedPostingSource, (int DocId, int SourceOrdinal)>();
                try
                {
                    foreach (int idx in participants)
                    {
                        Cursor cursor = cursors[idx];
                        cursor.DecodeCurrentPostings(out int[] oldIds, out int count, out int[] freqs);
                        var source = new DecodedPostingSource(cursor, idx, oldIds, freqs, count);
                        decodedSources.Add(source);
                        if (source.TryAdvance())
                            postingQueue.Enqueue(source, (source.CurrentDocId, source.SourceOrdinal));
                    }

                    while (postingQueue.TryDequeue(out DecodedPostingSource? source, out _))
                    {
                        int oldId = source.CurrentOldDocId;
                        var norms = cursorNorms[source.SourceOrdinal].Norms;
                        norms.TryGetValue(fieldName, out var fieldNormBytes);
                        byte norm = fieldNormBytes is not null && (uint)oldId < (uint)fieldNormBytes.Length
                            ? fieldNormBytes[oldId]
                            : (byte)0;
                        encoder.AddPosting(source.CurrentDocId, hasFreqs ? source.CurrentFrequency : 1, norm,
                            source.Cursor.KnownPositionCount(source.CurrentFrequency));
                        orderedPostings.Add((source, source.CurrentPostingIndex));

                        if (source.TryAdvance())
                            postingQueue.Enqueue(source, (source.CurrentDocId, source.SourceOrdinal));
                    }

                    encoder.FinishDocuments();

                    // Each source position stream is sequential in source doc order. The posting
                    // merge order preserves that order within each source, so discard deleted
                    // posting positions and emit live positions in the same destination order.
                    // A source term without positions contributes an empty position block.
                    if (hasPositions)
                    {
                        foreach ((DecodedPostingSource source, int postingIndex) in orderedPostings)
                        {
                            if (!source.Cursor.HasDecodedPositions)
                            {
                                encoder.StartDocumentPositions(0);
                                continue;
                            }

                            while (source.NextPositionPostingIndex < postingIndex)
                            {
                                source.Cursor.SkipDocPositions(source.FrequencyAt(source.NextPositionPostingIndex));
                                source.NextPositionPostingIndex++;
                            }

                            source.Cursor.CopyDocPositions(encoder, hasPayloads, source.FrequencyAt(postingIndex));
                            source.NextPositionPostingIndex++;
                        }
                    }

                    long metadataOffset = encoder.FinishTerm();
                    if (metadataOffset >= 0)
                    {
                        sortedTerms.Add(currentTerm);
                        offsets[currentTerm] = metadataOffset;
                    }
                }
                finally
                {
                    foreach (DecodedPostingSource source in decodedSources)
                        source.Dispose();
                }

                foreach (int idx in participants)
                {
                    cursors[idx].Advance();
                    if (cursors[idx].HasMore)
                        heap.Enqueue(idx, (cursors[idx].CurrentTerm, idx));
                }
            }

            frame.Complete();
            // Metadata offsets are absolute file positions, so no rekeying is needed.
            TermDictionaryWriter.Write(dicOutputPath, sortedTerms, offsets, dropPageCache: true, catalog: catalog);
            return new Result(sortedTerms, offsets);
        }
        finally
        {
            foreach (var c in cursors) c.Dispose();
        }
    }

    private sealed class TermAndIndexComparer : IComparer<(string Term, int Idx)>
    {
        internal static readonly TermAndIndexComparer Instance = new();
        public int Compare((string Term, int Idx) x, (string Term, int Idx) y)
        {
            int c = TermOrder.CompareUtf8Order(x.Term, y.Term);
            return c != 0 ? c : x.Idx.CompareTo(y.Idx);
        }
    }

    private sealed class DecodedPostingSource : IDisposable
    {
        private readonly int[] _oldIds;
        private readonly int[] _frequencies;
        private readonly int _count;
        private int _nextIndex;

        internal Cursor Cursor { get; }
        internal int SourceOrdinal { get; }
        internal int CurrentPostingIndex { get; private set; }
        internal int CurrentOldDocId { get; private set; }
        internal int CurrentDocId { get; private set; }
        internal int CurrentFrequency { get; private set; }
        internal int NextPositionPostingIndex { get; set; }

        /// <summary>The source frequency of a decoded posting, live or deleted.</summary>
        internal int FrequencyAt(int postingIndex) => _frequencies[postingIndex];

        internal DecodedPostingSource(Cursor cursor, int sourceOrdinal, int[] oldIds, int[] frequencies, int count)
        {
            Cursor = cursor;
            SourceOrdinal = sourceOrdinal;
            _oldIds = oldIds;
            _frequencies = frequencies;
            _count = count;
        }

        internal bool TryAdvance()
        {
            int[] docIdMap = Cursor.Source.DocIdMap;
            while (_nextIndex < _count)
            {
                int postingIndex = _nextIndex++;
                int oldDocId = _oldIds[postingIndex];
                if ((uint)oldDocId >= (uint)docIdMap.Length)
                    continue;
                int newDocId = docIdMap[oldDocId];
                if (newDocId < 0)
                    continue;

                CurrentPostingIndex = postingIndex;
                CurrentOldDocId = oldDocId;
                CurrentDocId = newDocId;
                CurrentFrequency = _frequencies[postingIndex];
                return true;
            }

            return false;
        }

        public void Dispose()
        {
            ArrayPool<int>.Shared.Return(_oldIds);
            ArrayPool<int>.Shared.Return(_frequencies);
        }
    }

    private sealed class Cursor : IDisposable
    {
        internal Source Source { get; }
        private readonly TermDictionaryReader _dic;
        private readonly IndexInput _pos;
        private readonly List<(string Term, long Offset)> _terms;
        private int _index;

        private readonly byte _version;

        // State for streaming position reads
        private bool _decodedHasPositions;
        private bool _decodedHasPayloads;
        private bool _decodedExplicitCounts;
        private long _positionCursor;

        private Cursor(Source src, TermDictionaryReader dic, IndexInput pos, byte version, List<(string, long)> terms)
        {
            Source = src;
            _version = version;
            _dic = dic;
            _pos = pos;
            _terms = terms;
            _index = 0;
        }

        internal static Cursor Open(Source src)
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
                var terms = dic.EnumerateAllTerms();
                return new Cursor(src, dic, pos, version, terms);
            }
            catch
            {
                pos?.Dispose();
                dic?.Dispose();
                throw;
            }
        }

        internal bool HasMore => _index < _terms.Count;
        internal string CurrentTerm => _terms[_index].Item1;
        internal long CurrentOffset => _terms[_index].Item2;
        internal bool HasDecodedPositions => _decodedHasPositions;

        internal void Advance() => _index++;

        internal PostingsTermMetadata ReadCurrentMetadata()
            => PostingsTermMetadata.Read(_pos, CurrentOffset, _version);

        /// <summary>
        /// The position count of a decoded posting when it is known before the position stream is read:
        /// zero without positions, the frequency for derived counts, otherwise -1.
        /// </summary>
        internal int KnownPositionCount(int frequency)
        {
            if (!_decodedHasPositions)
                return 0;
            return _decodedExplicitCounts ? -1 : frequency;
        }

        /// <summary>
        /// Decodes doc IDs and frequencies for the current term and positions the source
        /// stream at its first per-document position block when present.
        /// Callers must return <paramref name="oldIds"/> and <paramref name="freqs"/> to
        /// <see cref="ArrayPool{T}.Shared"/> when done.
        /// </summary>
        internal void DecodeCurrentPostings(out int[] oldIds, out int count, out int[] freqs)
        {
            var metadata = ReadCurrentMetadata();
            count = Math.Max(metadata.DocFreq, 0);
            oldIds = ArrayPool<int>.Shared.Rent(Math.Max(count, 1));
            freqs = ArrayPool<int>.Shared.Rent(Math.Max(count, 1));
            _decodedHasPositions = metadata.HasPositions && count > 0;
            _decodedHasPayloads = metadata.HasPayloads;
            _decodedExplicitCounts = metadata.ExplicitPositionCounts;
            _positionCursor = metadata.PositionsStart;
            if (count == 0)
                return;

            var enumv = BlockPostingsEnum.Create(_pos, metadata);
            try
            {
                int idx = 0;
                while (enumv.NextDoc() != BlockPostingsEnum.NoMoreDocs)
                {
                    oldIds[idx] = enumv.DocId;
                    freqs[idx] = metadata.HasFreqs ? enumv.Freq : 1;
                    idx++;
                }
            }
            finally
            {
                enumv.Dispose();
            }
        }

        /// <summary>
        /// Streams one source document's position block into <paramref name="encoder"/>.
        /// Must be called in the order of the doc IDs returned by <see cref="DecodeCurrentPostings"/>,
        /// with <see cref="SkipDocPositions"/> for postings that are dropped.
        /// </summary>
        /// <param name="encoder">The encoder of the merged term.</param>
        /// <param name="targetHasPayloads">Whether the merged term stores payloads.</param>
        /// <param name="sourceFrequency">The posting's source frequency, which is its count for derived counts.</param>
        internal void CopyDocPositions(PostingsTermEncoder encoder, bool targetHasPayloads, int sourceFrequency)
            => CopyDocPositionsCore(encoder, targetHasPayloads, sourceFrequency);

        /// <summary>Consumes one source document's position block without emitting it.</summary>
        internal void SkipDocPositions(int sourceFrequency)
            => CopyDocPositionsCore(encoder: null, targetHasPayloads: false, sourceFrequency);

        private void CopyDocPositionsCore(PostingsTermEncoder? encoder, bool targetHasPayloads, int sourceFrequency)
        {
            using var reader = _pos.BeginReadSession();
            int posCount = _decodedExplicitCounts ? reader.ReadVarInt(ref _positionCursor) : sourceFrequency;
            encoder?.StartDocumentPositions(posCount);
            var output = encoder?.Output;

            for (int i = 0; i < posCount; i++)
            {
                // Read before writing: a null-conditional call would skip evaluating its argument.
                int delta = reader.ReadVarInt(ref _positionCursor);
                output?.WriteVarInt(delta);
                if (_decodedHasPayloads)
                {
                    int payloadLen = reader.ReadVarInt(ref _positionCursor);
                    var payload = reader.BorrowSpan(payloadLen, ref _positionCursor);
                    if (output is not null)
                    {
                        output.WriteVarInt(payloadLen);
                        if (payloadLen > 0)
                            output.WriteBytes(payload);
                    }
                }
                else if (targetHasPayloads)
                {
                    output?.WriteVarInt(0);
                }
            }
        }

        public void Dispose()
        {
            _pos.Dispose();
            _dic.Dispose();
        }
    }
}
