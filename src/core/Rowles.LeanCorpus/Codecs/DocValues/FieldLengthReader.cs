using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Text;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.DocValues;

/// <summary>Reads bounded exact token counts, including legacy VarInt bodies.</summary>
internal static class FieldLengthReader
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static Dictionary<string, int[]>? TryRead(string path, int expectedDocumentCount)
        => FileOpenRetry.FileExists(path) ? TryRead(new IndexInput(path), expectedDocumentCount) : null;

    internal static Dictionary<string, int[]> TryRead(IndexInput input, int expectedDocumentCount)
        => Decode(input, expectedDocumentCount, materialise: true);

    internal static void Validate(IndexInput input, int expectedDocumentCount)
        => Decode(input, expectedDocumentCount, materialise: false);

    internal static List<(string Name, int[] Lengths)> EnumerateFields(string path, int expectedDocumentCount)
        => TryRead(path, expectedDocumentCount)?.Select(static field => (field.Key, field.Value)).ToList() ?? [];

    private static Dictionary<string, int[]> Decode(IndexInput input, int expectedDocumentCount, bool materialise)
    {
        using var inputLifetime = input;
        try
        {
            if (expectedDocumentCount < 0)
                throw new InvalidDataException("The segment document count must be non-negative.");
            var descriptor = CodecCatalog.Default.GetFile("leancorpus.field-lengths.data");
            using var frame = CodecFileReader.OpenSupported(input, descriptor);
            using var body = frame.OpenBodyInput();
            RequireBytes(body, sizeof(int));
            int fieldCount = body.ReadInt32();
            long valueBytes = checked((long)expectedDocumentCount * sizeof(int));
            long minimumValueBytes = expectedDocumentCount;
            long minimumRecordBytes = checked(2L * sizeof(int) + 1 + minimumValueBytes);
            if (fieldCount < 0 || fieldCount > (body.Length - body.Position) / minimumRecordBytes)
                throw new InvalidDataException("Field count cannot fit in the field-length body.");
            // Never use an untrusted field count as a collection capacity.
            var result = new Dictionary<string, int[]>(StringComparer.Ordinal);
            for (int field = 0; field < fieldCount; field++)
            {
                RequireBytes(body, sizeof(int));
                int nameLength = body.ReadInt32();
                long reserved = checked(sizeof(int) + minimumValueBytes + (fieldCount - field - 1L) * minimumRecordBytes);
                if (nameLength <= 0 || nameLength > body.Length - body.Position - reserved)
                    throw new InvalidDataException("Field name length cannot fit in the field-length body.");
                string name = Utf8.GetString(body.BorrowSpan(nameLength));
                FieldNameValidator.Validate(name, nameof(name));
                if (result.ContainsKey(name))
                    throw new InvalidDataException("Duplicate field name in field-length body.");
                RequireBytes(body, sizeof(int));
                int documentCount = body.ReadInt32();
                if (documentCount < expectedDocumentCount)
                    throw new InvalidDataException("Field-length document count differs from its owning segment.");
                // Historical pooled-buffer writers could include a zero-only tail. Validate
                // every encoded entry below, then return only the owning segment's values.
                long encodedMinimum = documentCount;
                long followingRecords = checked((fieldCount - field - 1L) * minimumRecordBytes);
                RequireBytes(body, checked(encodedMinimum + followingRecords));
                int[] lengths = [];
                if (materialise)
                {
                    if (valueBytes > (long)Array.MaxLength * sizeof(int))
                        throw new InvalidDataException("Field-length array exceeds the supported representation.");
                    // The body holds at least one byte for each of these documents, which bounds the array.
                    lengths = new int[expectedDocumentCount];
                }
                ReadValues(body, documentCount, expectedDocumentCount, lengths);
                result.Add(name, lengths);
            }
            if (body.Position != body.Length)
                throw new InvalidDataException("Trailing bytes in field-length body.");
            frame.ValidateChecksum();
            return result;
        }
        catch (Exception exception) when (exception is ArgumentException or OverflowException or EndOfStreamException or FormatException or CodecFileException)
        {
            throw new InvalidDataException("Invalid field-length metadata.", exception);
        }
    }

    /// <summary>
    /// Checks every encoded value and stores the owning segment's ones in <paramref name="lengths"/>, unless that is
    /// empty. Opening a searcher runs this over every document, so values of one and two bytes are read straight from
    /// the mapped file. <see cref="ReadValue"/> reads the others and reports anything malformed.
    /// </summary>
    private static void ReadValues(IndexInput body, int documentCount, int expectedDocumentCount, Span<int> lengths)
    {
        const int blockBytes = 1 << 20;
        int document = 0;
        while (document < documentCount)
        {
            RequireBytes(body, 1);
            long blockStart = body.Position;
            ReadOnlySpan<byte> block = body.BorrowSpan((int)Math.Min(blockBytes, body.Length - blockStart));
            int offset = 0;
            while (document < documentCount && offset < block.Length)
            {
                if (expectedDocumentCount - document >= sizeof(ulong) && block.Length - offset >= sizeof(ulong)
                    && BinaryPrimitives.ReadUInt64LittleEndian(block[offset..]) is var eight && (eight & 0x8080_8080_8080_8080) == 0)
                {
                    if (!lengths.IsEmpty)
                    {
                        var (lower, upper) = Vector128.Widen(Vector128.WidenLower(Vector128.CreateScalar(eight).AsByte()));
                        lower.AsInt32().CopyTo(lengths[document..]);
                        upper.AsInt32().CopyTo(lengths[(document + 4)..]);
                    }
                    document += sizeof(ulong);
                    offset += sizeof(ulong);
                    continue;
                }

                int value = block[offset];
                if (value < 0x80)
                {
                    offset++;
                }
                else if (offset + 1 < block.Length && block[offset + 1] is > 0 and < 0x80)
                {
                    value = (value & 0x7F) | (block[offset + 1] << 7);
                    offset += 2;
                }
                else
                {
                    body.Seek(blockStart + offset);
                    value = ReadValue(body);
                    offset = (int)(body.Position - blockStart);
                }

                if (value < 0)
                    throw new InvalidDataException("Field lengths must be non-negative.");
                if (document >= expectedDocumentCount && value != 0)
                    throw new InvalidDataException("Legacy field-length padding must be zero.");
                if (!lengths.IsEmpty && document < expectedDocumentCount)
                    lengths[document] = value;
                document++;
            }
            body.Seek(blockStart + offset);
        }
    }

    private static int ReadValue(IndexInput body)
    {
        long start = body.Position;
        int value = body.ReadVarInt();
        long encodedLength = body.Position - start;
        int canonicalLength = value switch
        {
            < 1 << 7 => 1,
            < 1 << 14 => 2,
            < 1 << 21 => 3,
            < 1 << 28 => 4,
            _ => 5,
        };
        if (encodedLength != canonicalLength)
            throw new InvalidDataException("Field length contains an overlong VarInt.");
        return value;
    }

    private static void RequireBytes(IndexInput body, long count)
    {
        if (count < 0 || count > body.Length - body.Position)
            throw new InvalidDataException("Truncated field-length body.");
    }
}
