using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Formats;

namespace Rowles.LeanCorpus.Codecs.TermVectors;

/// <summary>Reads per-document term vectors from .tvd/.tvx files using memory-mapped I/O.</summary>
internal sealed class TermVectorsReader : IDisposable
{
    private readonly Store.IndexInput _tvdInput;
    private readonly long[] _offsets;
    private readonly int _version;
    private readonly long _bodyEnd;
    private readonly IDisposable _tvdFrame;

    private TermVectorsReader(
        Store.IndexInput tvdInput,
        long[] offsets,
        int version,
        long bodyEnd,
        IDisposable tvdFrame)
    {
        _tvdInput = tvdInput;
        _offsets = offsets;
        _version = version;
        _bodyEnd = bodyEnd;
        _tvdFrame = tvdFrame;
    }

    /// <summary>Estimated bytes held in memory: the per-document offsets.</summary>
    internal long HeldBytes => _offsets.LongLength * sizeof(long);

    public static TermVectorsReader Open(string tvdPath, string tvxPath)
        => OpenPaths(tvdPath, tvxPath, requireMatchingVersions: true);

    internal static TermVectorsReader OpenForMigration(string tvdPath, string tvxPath)
        => OpenPaths(tvdPath, tvxPath, requireMatchingVersions: false);

    private static TermVectorsReader OpenPaths(string tvdPath, string tvxPath, bool requireMatchingVersions)
    {
        var tvdInput = new Store.IndexInput(tvdPath);
        try
        {
            return Open(tvdInput, new Store.IndexInput(tvxPath), requireMatchingVersions);
        }
        catch
        {
            tvdInput.Dispose();
            throw;
        }
    }

    internal static TermVectorsReader Open(Store.IndexInput tvdInput, Store.IndexInput tvxInput)
        => Open(tvdInput, tvxInput, requireMatchingVersions: true);

    private static TermVectorsReader Open(Store.IndexInput tvdInput, Store.IndexInput tvxInput, bool requireMatchingVersions)
    {
        TermVectorsReadFrame? tvdFrame = null;
        try
        {
            int tvxVersion;
            long[] offsets;
            using (tvxInput)
            using (var tvxFrame = TermVectorsCodecFiles.OpenIndex(tvxInput))
            {
                tvxVersion = tvxFrame.Version;
                int docCount = tvxInput.ReadInt32();
                if (docCount < 0)
                    throw new InvalidDataException($"Term vectors index declares a negative document count {docCount}.");
                long offsetsEnd = checked(tvxInput.Position + (long)docCount * sizeof(long));
                if (offsetsEnd != tvxFrame.BodyEnd)
                    throw new InvalidDataException("Term vectors index length does not match its declared document count.");

                offsets = new long[docCount];
                for (int i = 0; i < docCount; i++)
                    offsets[i] = tvxInput.ReadInt64();
            }

            tvdFrame = TermVectorsCodecFiles.OpenData(tvdInput);
            if (requireMatchingVersions && tvdFrame.Version != tvxVersion)
                throw new InvalidDataException("Mismatched term vectors versions between '.tvd' and '.tvx'.");

            long previousOffset = -1;
            foreach (long offset in offsets)
            {
                if (offset < tvdFrame.BodyStart || offset >= tvdFrame.BodyEnd)
                    throw new InvalidDataException($"Term vector document offset {offset} is outside the data body.");
                if (offset <= previousOffset)
                    throw new InvalidDataException("Term vector document offsets must be strictly increasing.");
                previousOffset = offset;
            }

            var result = new TermVectorsReader(tvdInput, offsets, tvdFrame.Version, tvdFrame.BodyEnd, tvdFrame);
            tvdFrame = null;
            return result;
        }
        catch
        {
            tvdFrame?.Dispose();
            tvdInput.Dispose();
            tvxInput.Dispose();
            throw;
        }
    }

    /// <summary>Returns all term vectors for a document across all stored fields.</summary>
    public Dictionary<string, List<TermVectorEntry>> GetTermVector(int docId)
    {
        if ((uint)docId >= (uint)_offsets.Length)
            return new();

        long position = _offsets[docId];
        long end = docId + 1 < _offsets.Length ? _offsets[docId + 1] : _bodyEnd;
        using var reader = _tvdInput.BeginReadSession();
        int fieldCount = reader.ReadInt32(ref position);
        if (fieldCount < 0 || fieldCount > (end - position) / 5)
            throw new InvalidDataException($"Term vector field count {fieldCount} is invalid for the bytes of the document.");
        var result = new Dictionary<string, List<TermVectorEntry>>(fieldCount, StringComparer.Ordinal);

        for (int f = 0; f < fieldCount; f++)
        {
            string fieldName = reader.ReadLengthPrefixedString(ref position);
            int termCount = reader.ReadInt32(ref position);
            if (termCount < 0 || termCount > (end - position) / 11)
                throw new InvalidDataException($"Term vector term count {termCount} is invalid for the bytes of the document.");
            var entries = new List<TermVectorEntry>(termCount);
            for (int t = 0; t < termCount; t++)
            {
                string term = reader.ReadLengthPrefixedString(ref position);
                int freq = reader.ReadInt32(ref position);
                int posCount = reader.ReadInt32(ref position);
                if (posCount < 0 || posCount > (end - position) / sizeof(int))
                    throw new InvalidDataException($"Term vector position count {posCount} is invalid for the bytes of the document.");
                var positions = new int[posCount];
                for (int p = 0; p < posCount; p++)
                    positions[p] = reader.ReadInt32(ref position);
                bool hasPayloads = reader.ReadByte(ref position) != 0;
                byte[]?[]? payloads = null;
                if (hasPayloads)
                {
                    payloads = new byte[]?[posCount];
                    for (int p = 0; p < posCount; p++)
                    {
                        int payloadLength = reader.ReadInt32(ref position);
                        if (payloadLength < 0 || payloadLength > end - position)
                            throw new InvalidDataException($"Term vector payload length {payloadLength} is invalid for the bytes of the document.");
                        payloads[p] = payloadLength > 0
                            ? reader.BorrowSpan(payloadLength, ref position).ToArray()
                            : null;
                    }
                }
                if (_version >= 2)
                {
                    bool hasOffsets = reader.ReadByte(ref position) != 0;
                    int[]? startOffsets = null;
                    int[]? endOffsets = null;
                    if (hasOffsets)
                    {
                        startOffsets = new int[posCount];
                        for (int p = 0; p < posCount; p++)
                            startOffsets[p] = reader.ReadInt32(ref position);
                        endOffsets = new int[posCount];
                        for (int p = 0; p < posCount; p++)
                            endOffsets[p] = reader.ReadInt32(ref position);
                    }

                    entries.Add(new TermVectorEntry(term, freq, positions, payloads, startOffsets, endOffsets));
                }
                else
                {
                    entries.Add(new TermVectorEntry(term, freq, positions, payloads));
                }
            }
            result[fieldName] = entries;
        }

        if (position > _bodyEnd)
            throw new InvalidDataException("Term vector document extends beyond the data body.");
        if (position != end)
            throw new InvalidDataException($"Term vectors of document {docId} do not end where the next document starts.");

        return result;
    }

    /// <summary>Returns term vectors for a specific field in a document, or null if unavailable.</summary>
    public IReadOnlyList<TermVectorEntry>? GetTermVector(int docId, string field)
    {
        var all = GetTermVector(docId);
        return all.GetValueOrDefault(field);
    }

    internal int DocCount => _offsets.Length;

    public void Dispose()
    {
        _tvdFrame.Dispose();
        _tvdInput.Dispose();
    }
}
