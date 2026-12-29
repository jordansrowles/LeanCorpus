using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Index.Indexer.Postings;
using Rowles.LeanCorpus.Store;
namespace Rowles.LeanCorpus.Index.Indexer;

internal static partial class SegmentFlusher
{
    /// <summary>
    /// Writes the .pos postings body for byte-sorted qualified UTF-8 terms and
    /// returns metadata offsets in the same order for the term dictionary.
    /// Uses the v4 sequential body-then-metadata layout.
    /// </summary>
    private static void WritePostingsBody(
        ReadOnlySpan<int> termIds,
        Span<long> postingsOffsets,
        PostingsStore store,
        string basePath,
        IReadOnlyDictionary<string, byte[]> quantisedNorms,
        int[]? inversePerm,
        TermVectorCollector? termVectors)
    {
        int postingsCount = termIds.Length;
        if (postingsOffsets.Length != postingsCount)
            throw new ArgumentException("The postings offset buffer length must match the term ID count.", nameof(postingsOffsets));
        int currentFieldOrdinal = -1;
        byte[]? currentFieldNormBytes = null;
        IndexSortPostingScratch? scratch = inversePerm is null ? null : new IndexSortPostingScratch();

        try
        {
            string posPath = basePath + ".pos";
            using (var posOutput = new IndexOutput(posPath))
            {
                var descriptor = CodecCatalog.Default.GetFile("leancorpus.postings.data");
                using var frame = CodecFileWriter.Begin(posOutput, descriptor);
                var bodyOutput = frame.Output;

                using var blockWriter = new BlockPostingsWriter(bodyOutput);

                for (int termIndex = 0; termIndex < termIds.Length; termIndex++)
                {
                    int termId = termIds[termIndex];
                    ref readonly var state = ref store.GetTermState(termId);

                    string fieldName = store.GetFieldName(state.FieldOrdinal);
                    if (currentFieldOrdinal != state.FieldOrdinal)
                    {
                        currentFieldOrdinal = state.FieldOrdinal;
                        quantisedNorms.TryGetValue(fieldName, out currentFieldNormBytes);
                    }

                    bool hasFreqs = state.Flags.HasFlag(PostingFlags.HasFreqs);
                    bool hasPositions = state.Flags.HasFlag(PostingFlags.HasPositions);
                    bool hasPayloads = state.Flags.HasFlag(PostingFlags.HasPayloads);
                    string? termVectorTerm = null;
                    if (termVectors is not null && hasPositions)
                    {
                        ReadOnlySpan<byte> qualifiedTerm = store.TermHash.GetTerm(termId);
                        int separator = qualifiedTerm.IndexOf((byte)0);
                        if (separator >= 0)
                            termVectorTerm = System.Text.Encoding.UTF8.GetString(qualifiedTerm[(separator + 1)..]);
                    }

                    if (scratch is not null)
                        MaterialiseSortedTerm(store, termId, inversePerm!, scratch);

                    long bodyOffset = bodyOutput.Position;
                    blockWriter.StartTerm();
                    if (scratch is not null)
                    {
                        for (int docIndex = 0; docIndex < scratch.DocCount; docIndex++)
                        {
                            ref readonly var posting = ref scratch.Docs[docIndex];
                            byte norm = currentFieldNormBytes is not null &&
                                (uint)posting.NewDocId < (uint)currentFieldNormBytes.Length
                                ? currentFieldNormBytes[posting.NewDocId]
                                : (byte)0;
                            int frequency = hasFreqs ? Math.Max(1, posting.Freq) : 1;
                            blockWriter.AddPosting(posting.NewDocId, frequency, norm);
                        }
                    }
                    else
                    {
                        var docReader = store.OpenDocReader(termId);
                        while (docReader.MoveNext(out var posting))
                        {
                            byte norm = currentFieldNormBytes is not null &&
                                (uint)posting.DocId < (uint)currentFieldNormBytes.Length
                                ? currentFieldNormBytes[posting.DocId]
                                : (byte)0;
                            int frequency = hasFreqs ? Math.Max(1, posting.Freq) : 1;
                            blockWriter.AddPosting(posting.DocId, frequency, norm);
                        }
                    }
                    var meta = blockWriter.FinishTerm();

                    if (hasPositions)
                    {
                        if (scratch is not null)
                        {
                            for (int docIndex = 0; docIndex < scratch.DocCount; docIndex++)
                            {
                                ref readonly var posting = ref scratch.Docs[docIndex];
                                int[]? vectorPositions = termVectorTerm is not null
                                    ? new int[posting.PositionCount]
                                    : null;
                                byte[]?[]? vectorPayloads = termVectorTerm is not null && hasPayloads
                                    ? new byte[]?[posting.PositionCount]
                                    : null;
                                int[]? vectorStarts = termVectorTerm is not null &&
                                    state.Flags.HasFlag(PostingFlags.HasOffsets) && posting.PositionCount > 0
                                    ? new int[posting.PositionCount]
                                    : null;
                                int[]? vectorEnds = vectorStarts is not null ? new int[posting.PositionCount] : null;
                                bodyOutput.WriteVarInt(posting.PositionCount);
                                int previousPosition = 0;
                                for (int positionIndex = 0; positionIndex < posting.PositionCount; positionIndex++)
                                {
                                    ref readonly var position = ref scratch.Positions[posting.PositionStart + positionIndex];
                                    if (vectorPositions is not null)
                                        vectorPositions[positionIndex] = position.Position;
                                    if (vectorPayloads is not null)
                                    {
                                        vectorPayloads[positionIndex] = scratch.PayloadBytes
                                            .AsSpan(position.PayloadOffset, position.PayloadLength)
                                            .ToArray();
                                    }
                                    if (vectorStarts is not null)
                                    {
                                        vectorStarts[positionIndex] = position.StartOffset;
                                        vectorEnds![positionIndex] = position.EndOffset;
                                    }
                                    bodyOutput.WriteVarInt(position.Position - previousPosition);
                                    previousPosition = position.Position;
                                    if (hasPayloads)
                                    {
                                        bodyOutput.WriteVarInt(position.PayloadLength);
                                        if (position.PayloadLength > 0)
                                        {
                                            bodyOutput.WriteBytes(scratch.PayloadBytes.AsSpan(
                                                position.PayloadOffset, position.PayloadLength));
                                        }
                                    }
                                }

                                if (vectorPositions is not null)
                                {
                                    termVectors!.Add(posting.NewDocId, termId, fieldName, termVectorTerm!,
                                        posting.Freq, vectorPositions, vectorPayloads, vectorStarts, vectorEnds);
                                }
                            }
                        }
                        else
                        {
                            var positionDocReader = store.OpenDocReader(termId);
                            var proxReader = store.OpenProxReader(termId);
                            while (positionDocReader.MoveNext(out var posting))
                            {
                                int[]? vectorPositions = termVectorTerm is not null
                                    ? new int[posting.PositionCount]
                                    : null;
                                byte[]?[]? vectorPayloads = termVectorTerm is not null && hasPayloads
                                    ? new byte[]?[posting.PositionCount]
                                    : null;
                                int[]? vectorStarts = termVectorTerm is not null &&
                                    state.Flags.HasFlag(PostingFlags.HasOffsets) && posting.PositionCount > 0
                                    ? new int[posting.PositionCount]
                                    : null;
                                int[]? vectorEnds = vectorStarts is not null ? new int[posting.PositionCount] : null;
                                bodyOutput.WriteVarInt(posting.PositionCount);
                                proxReader.StartDocument();
                                int previousPosition = 0;
                                for (int positionIndex = 0; positionIndex < posting.PositionCount; positionIndex++)
                                {
                                    if (!proxReader.ReadNext(out var position))
                                        throw new InvalidDataException("The postings position stream ended before the document position count.");
                                    if (vectorPositions is not null)
                                        vectorPositions[positionIndex] = position.Position;
                                    if (vectorStarts is not null)
                                    {
                                        vectorStarts[positionIndex] = position.StartOffset;
                                        vectorEnds![positionIndex] = position.EndOffset;
                                    }
                                    bodyOutput.WriteVarInt(position.Position - previousPosition);
                                    previousPosition = position.Position;
                                    if (hasPayloads)
                                    {
                                        bodyOutput.WriteVarInt(position.PayloadLength);
                                        if (vectorPayloads is not null)
                                        {
                                            byte[] payload = position.PayloadLength > 0
                                                ? new byte[position.PayloadLength]
                                                : Array.Empty<byte>();
                                            if (position.PayloadLength > 0)
                                            {
                                                proxReader.CopyPayloadTo(payload);
                                                bodyOutput.WriteBytes(payload);
                                            }
                                            else
                                            {
                                                proxReader.SkipPayload();
                                            }
                                            vectorPayloads[positionIndex] = payload;
                                        }
                                        else
                                        {
                                            proxReader.CopyPayloadTo(bodyOutput);
                                        }
                                    }
                                    else
                                        proxReader.SkipPayload();
                                }

                                if (vectorPositions is not null)
                                {
                                    termVectors!.Add(posting.DocId, termId, fieldName, termVectorTerm!,
                                        posting.Freq, vectorPositions, vectorPayloads, vectorStarts, vectorEnds);
                                }
                            }

                            if (proxReader.ReadNext(out _))
                                throw new InvalidDataException("The postings position stream contained more entries than its document records.");
                        }
                    }

                    long metadataOffset = bodyOutput.Position;
                    postingsOffsets[termIndex] = metadataOffset;
                    bodyOutput.WriteInt64(bodyOffset);
                    bodyOutput.WriteInt32(meta.DocFreq);
                    bodyOutput.WriteInt64(meta.SkipOffset);
                    bodyOutput.WriteBoolean(hasFreqs);
                    bodyOutput.WriteBoolean(hasPositions);
                    bodyOutput.WriteBoolean(hasPayloads);
                }

                frame.Complete();
            }
        }
        finally
        {
            scratch?.Dispose();
        }
    }

    private static void MaterialiseSortedTerm(
        PostingsStore store,
        int termId,
        int[] inversePerm,
        IndexSortPostingScratch scratch)
    {
        scratch.Reset();
        ref readonly var state = ref store.GetTermState(termId);
        bool hasPositions = state.Flags.HasFlag(PostingFlags.HasPositions);
        var docReader = store.OpenDocReader(termId);
        var proxReader = store.OpenProxReader(termId);

        while (docReader.MoveNext(out var posting))
        {
            if ((uint)posting.DocId >= (uint)inversePerm.Length)
                throw new InvalidDataException("A postings document ID is outside the index-sort permutation.");

            ref var sortedDoc = ref scratch.AppendDoc();
            sortedDoc.NewDocId = inversePerm[posting.DocId];
            sortedDoc.Freq = posting.Freq;
            sortedDoc.PositionStart = scratch.PositionCount;
            sortedDoc.PositionCount = posting.PositionCount;

            if (!hasPositions)
                continue;

            proxReader.StartDocument();
            for (int positionIndex = 0; positionIndex < posting.PositionCount; positionIndex++)
            {
                if (!proxReader.ReadNext(out var position))
                    throw new InvalidDataException("The postings position stream ended before the document position count.");

                ref var sortedPosition = ref scratch.AppendPosition();
                sortedPosition.Position = position.Position;
                sortedPosition.HasOffsets = position.HasOffsets;
                sortedPosition.StartOffset = position.StartOffset;
                sortedPosition.EndOffset = position.EndOffset;
                sortedPosition.PayloadOffset = scratch.PayloadCount;
                sortedPosition.PayloadLength = position.PayloadLength;
                if (position.PayloadLength > 0)
                {
                    proxReader.CopyPayloadTo(scratch.GetPayloadDestination(position.PayloadLength));
                    scratch.AdvancePayload(position.PayloadLength);
                }
                else
                {
                    proxReader.SkipPayload();
                }
            }
        }

        if (hasPositions && proxReader.ReadNext(out _))
            throw new InvalidDataException("The postings position stream contained more entries than its document records.");

        Array.Sort(scratch.Docs, 0, scratch.DocCount, PostingSortDocComparer.Instance);
    }

    /// <summary>
    /// Initial FST scratch capacity for a flush with <paramref name="termCount"/> unique terms.
    /// The builder's 1 MiB default is mostly unused by small segments, and each concurrent
    /// producer flushes its own segment, so it was paid once per producer. The buffer still
    /// doubles on demand, so the encoded FST is unchanged; large segments keep 1 MiB.
    /// </summary>
    internal static int EstimateFstCapacity(int termCount)
        => (int)Math.Clamp((long)termCount * 64, 4 * 1024, 1024 * 1024);
}
