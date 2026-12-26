using Rowles.LeanCorpus.Codecs.CodecKit;

namespace Rowles.LeanCorpus.Codecs.Bkd;

/// <summary>
/// Reads a 1-dimensional BKD tree for efficient numeric range lookups.
/// Uses memory-mapped IndexInput for zero-copy seeks.
/// </summary>
internal sealed class BKDReader : IDisposable
{
    private const int MaxBkdDepth = 64;
    private readonly Store.IndexInput _input;
    private readonly Dictionary<string, long> _fieldOffsets;
    private readonly long _bodyEnd;
    private readonly BkdReadFrame _frame;

    private BKDReader(Store.IndexInput input, Dictionary<string, long> fieldOffsets, long bodyEnd, BkdReadFrame frame)
    {
        _input = input;
        _fieldOffsets = fieldOffsets;
        _bodyEnd = bodyEnd;
        _frame = frame;
    }

    public static BKDReader Open(string filePath)
    {
        return Open(new Store.IndexInput(filePath));
    }

    internal static BKDReader Open(Store.IndexInput input)
    {
        BkdReadFrame? frame = null;
        try
        {
            frame = BkdCodecFiles.Open(input, BkdCodecFiles.Double);

            int fieldCount = input.ReadInt32();
            if (fieldCount < 0 || fieldCount > (frame.BodyEnd - input.Position) / 6)
                throw new InvalidDataException($"BKD field count {fieldCount} is invalid for the remaining body.");
            var offsets = new Dictionary<string, long>(fieldCount, StringComparer.Ordinal);
            for (int f = 0; f < fieldCount; f++)
            {
                string fieldName = input.ReadLengthPrefixedString();
                long position = input.Position;
                offsets[fieldName] = position;
                SkipNode(input, frame.BodyEnd, ref position, depth: 0);
                input.Seek(position);
            }

            if (input.Position != frame.BodyEnd)
                throw new InvalidDataException("BKD body contains trailing or unparsed bytes.");
            var result = new BKDReader(input, offsets, frame.BodyEnd, frame);
            frame = null;
            return result;
        }
        catch
        {
            frame?.Dispose();
            input.Dispose();
            throw;
        }
    }

    // One reader serves every search of its segment, so a traversal keeps its own position and never moves the input's.

    /// <summary>Visits all (docId, value) pairs in [min, max] range for the given field.</summary>
    internal bool VisitRange(string field, double min, double max, Action<int, double> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);

        if (!_fieldOffsets.TryGetValue(field, out long position))
            return false;

        SearchNode(_input, _bodyEnd, ref position, min, max, visitor);
        return true;
    }

    /// <summary>Visits every (docId, value) pair of the given field, NaN included, in ascending order (NaN first). Use this to copy points.</summary>
    /// <param name="field">The field to read.</param>
    /// <param name="visitor">Receives each pair.</param>
    /// <param name="splitVisitor">
    /// Receives each value that divides the points, after the points below it and before the ones from it on. For checking the tree.
    /// </param>
    internal bool VisitAll(string field, Action<int, double> visitor, Action<double>? splitVisitor = null)
    {
        ArgumentNullException.ThrowIfNull(visitor);

        if (!_fieldOffsets.TryGetValue(field, out long position))
            return false;

        VisitNode(_input, _bodyEnd, ref position, visitor, splitVisitor);
        return true;
    }

    /// <summary>Returns all (docId, value) pairs in [min, max] range for the given field.</summary>
    public List<(int DocId, double Value)> RangeQuery(string field, double min, double max)
    {
        var results = new List<(int, double)>();
        VisitRange(field, min, max, (docId, value) => results.Add((docId, value)));
        return results;
    }

    /// <summary>Returns all (docId, value) pairs whose value is contained in the supplied set.</summary>
    public List<(int DocId, double Value)> ExactSetQuery(string field, IReadOnlySet<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var results = new List<(int DocId, double Value)>();
        if (values.Count == 0)
            return results;

        VisitAll(field, (docId, value) =>
        {
            if (values.Contains(value))
                results.Add((docId, value));
        });
        return results;
    }

    public bool HasField(string field) => _fieldOffsets.ContainsKey(field);

    /// <summary>Counts the points of the given field from the sizes of its leaves, without reading the points.</summary>
    internal long CountPoints(string field)
    {
        return _fieldOffsets.TryGetValue(field, out long position)
            ? SkipNode(_input, _bodyEnd, ref position, depth: 0)
            : 0;
    }

    private static void SearchNode(
        Store.IndexInput input, long bodyEnd, ref long position, double min, double max, Action<int, double> visitor, int depth = 0)
    {
        if (IsLeaf(input, ref position, depth))
        {
            VisitLeaf(input, bodyEnd, ref position, min, max, everyValue: false, visitor);
            return;
        }

        double splitValue = BitConverter.Int64BitsToDouble(input.ReadInt64(ref position));
        if (min <= splitValue)
            SearchNode(input, bodyEnd, ref position, min, max, visitor, depth + 1);
        else
            SkipNode(input, bodyEnd, ref position, depth + 1);

        // Points are ordered with NaN first, so numbers can follow a split value that is NaN.
        if (!(max < splitValue))
            SearchNode(input, bodyEnd, ref position, min, max, visitor, depth + 1);
        else
            SkipNode(input, bodyEnd, ref position, depth + 1);
    }

    private static void VisitNode(
        Store.IndexInput input, long bodyEnd, ref long position, Action<int, double> visitor, Action<double>? splitVisitor, int depth = 0)
    {
        if (IsLeaf(input, ref position, depth))
        {
            VisitLeaf(input, bodyEnd, ref position, default, default, everyValue: true, visitor);
            return;
        }

        double splitValue = BitConverter.Int64BitsToDouble(input.ReadInt64(ref position));
        VisitNode(input, bodyEnd, ref position, visitor, splitVisitor, depth + 1);
        splitVisitor?.Invoke(splitValue);
        VisitNode(input, bodyEnd, ref position, visitor, splitVisitor, depth + 1);
    }

    /// <summary>
    /// Counts the points in the leaves that can hold values from <paramref name="min"/> to <paramref name="max"/>, without
    /// reading the points. At most this many are in the range.
    /// </summary>
    internal long EstimatePoints(string field, double min, double max)
    {
        return _fieldOffsets.TryGetValue(field, out long position)
            ? EstimateNode(_input, _bodyEnd, ref position, min, max, depth: 0)
            : 0;
    }

    private static long EstimateNode(Store.IndexInput input, long bodyEnd, ref long position, double min, double max, int depth)
    {
        long start = position;
        if (IsLeaf(input, ref position, depth))
        {
            position = start;
            return SkipNode(input, bodyEnd, ref position, depth);
        }

        // The same choice of branches as SearchNode.
        double splitValue = BitConverter.Int64BitsToDouble(input.ReadInt64(ref position));
        long points = 0;
        if (min <= splitValue)
            points += EstimateNode(input, bodyEnd, ref position, min, max, depth + 1);
        else
            SkipNode(input, bodyEnd, ref position, depth + 1);

        if (!(max < splitValue))
            points += EstimateNode(input, bodyEnd, ref position, min, max, depth + 1);
        else
            SkipNode(input, bodyEnd, ref position, depth + 1);
        return points;
    }

    /// <summary>Moves past a node and returns how many points it holds.</summary>
    private static long SkipNode(Store.IndexInput input, long bodyEnd, ref long position, int depth)
    {
        if (IsLeaf(input, ref position, depth))
        {
            int count = ReadLeafCount(input, bodyEnd, ref position);
            position += (long)count * LeafEntryBytes;
            return count;
        }

        input.ReadInt64(ref position); // split value
        return SkipNode(input, bodyEnd, ref position, depth + 1)
            + SkipNode(input, bodyEnd, ref position, depth + 1);
    }

    private static void VisitLeaf(
        Store.IndexInput input, long bodyEnd, ref long position, double min, double max, bool everyValue, Action<int, double> visitor)
    {
        // Read the leaf's (value, docId) entries in one bounded copy, then decode them in the native byte order that
        // the input's own reads use. This removes two guarded reads per point.
        int bytes = ReadLeafCount(input, bodyEnd, ref position) * LeafEntryBytes;
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Max(bytes, 1));
        try
        {
            input.ReadBytes(buffer.AsSpan(0, bytes), ref position);
            ReadOnlySpan<byte> leaf = buffer.AsSpan(0, bytes);
            for (int offset = 0; offset < bytes; offset += LeafEntryBytes)
            {
                double value = System.Runtime.InteropServices.MemoryMarshal.Read<double>(leaf.Slice(offset, sizeof(double)));
                if (everyValue || (value >= min && value <= max))
                    visitor(System.Runtime.InteropServices.MemoryMarshal.Read<int>(leaf.Slice(offset + sizeof(double), sizeof(int))), value);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool IsLeaf(Store.IndexInput input, ref long position, int depth)
    {
        if (depth > MaxBkdDepth)
            throw new InvalidDataException("BKD tree exceeds maximum recursion depth.");

        byte marker = input.ReadByte(ref position);
        return marker <= 1 ? marker == 1 : throw new InvalidDataException($"BKD tree has invalid node marker: {marker}.");
    }

    /// <summary>Bytes per leaf entry: an 8-byte value followed by a 4-byte document ID.</summary>
    private const int LeafEntryBytes = 12;

    private static int ReadLeafCount(Store.IndexInput input, long bodyEnd, ref long position)
    {
        int count = input.ReadInt32(ref position);
        long remaining = bodyEnd - position;
        if (count < 0)
            throw new InvalidDataException($"BKD tree has negative leaf count: {count}.");
        // A leaf is copied into one array, so its size must also fit one.
        if (count > Math.Min(remaining, Array.MaxLength) / LeafEntryBytes)
            throw new InvalidDataException($"BKD tree leaf count {count} exceeds remaining bytes ({remaining}).");
        return count;
    }

    internal IReadOnlyCollection<string> FieldNames => _fieldOffsets.Keys;

    public void Dispose()
    {
        _frame.Dispose();
        _input.Dispose();
    }
}
