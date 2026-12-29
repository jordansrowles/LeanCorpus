using System.Buffers;
using System.Numerics;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Formats;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Util;

public sealed partial class RoaringBitmap
{
    /// <summary>
    /// Binary format: <c>[int32:magic][byte:version][int32:payloadLen][payload bytes][uint32:crc32]</c>.
    /// The payload is <c>[int32:chunkCount][chunk0_key:ushort, chunk0_type:byte, chunk0_data...]...</c>
    /// Container types: 0=Array, 1=Bitmap, 2=Run.
    /// CRC32 is computed over the payload bytes only.
    /// </summary>
    public void Serialise(BinaryWriter writer)
    {
        using var payloadStream = new MemoryStream();
        using (var payloadWriter = new BinaryWriter(payloadStream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            WritePayload(payloadWriter);
        }
        var payload = payloadStream.ToArray();
        var crc = Crc32.Compute(payload);

        // Body: [payloadLength:int32][payload:bytes][crc:uint32]
        var bodyBuf = new ArrayBufferWriter<byte>(payload.Length + 16);
        bodyBuf.WriteInt32(payload.Length);
        bodyBuf.WriteBytes(payload);
        bodyBuf.WriteInt32((int)crc);

        CodecFileHeader.Write(writer, CodecFormats.RoaringBitmap, bodyBuf.WrittenSpan);
    }

    private void WritePayload(BinaryWriter writer)
    {
        writer.Write(_size);
        for (int i = 0; i < _size; i++)
        {
            writer.Write(_keys[i]);
            switch (_containers[i])
            {
                case ArrayContainer ac:
                    writer.Write((byte)0);
                    writer.Write((ushort)ac.Cardinality);
                    foreach (ushort v in ac.Enumerate())
                        writer.Write(v);
                    break;
                case BitmapContainer bc:
                    writer.Write((byte)1);
                    // Write 1024 ulongs (8 KB)
                    for (int w = 0; w < 1024; w++)
                        writer.Write(bc.GetWord(w));
                    break;
                case RunContainer rc:
                    writer.Write((byte)2);
                    var runs = rc.GetRuns();
                    writer.Write((ushort)runs.Length);
                    for (int r = 0; r < runs.Length; r++)
                    {
                        writer.Write(runs[r].Start);
                        writer.Write(runs[r].Length);
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Deserialises a <see cref="RoaringBitmap"/> from a <see cref="BinaryReader"/>.
    /// See <see cref="Serialise(BinaryWriter)"/> for the binary format.
    /// </summary>
    /// <param name="reader">The reader to deserialise from.</param>
    /// <returns>The deserialised bitmap.</returns>
    /// <exception cref="InvalidDataException">Thrown if the magic, version, length or CRC is invalid.</exception>
    public static RoaringBitmap Deserialise(BinaryReader reader)
    {
        var result = CodecFileHeader.Read(reader, CodecFormats.RoaringBitmap);
        using var bodyStream = new MemoryStream(result.Body);
        using var bodyReader = new BinaryReader(bodyStream);

        int payloadLen = bodyReader.ReadInt32();
        if (payloadLen < 0)
            throw new InvalidDataException($"Invalid Roaring bitmap payload length: {payloadLen}.");
        if (payloadLen > bodyStream.Length - bodyStream.Position - sizeof(uint))
            throw new InvalidDataException(
                $"Roaring bitmap payload length {payloadLen} exceeds its bounded body.");
        var payload = bodyReader.ReadBytes(payloadLen);
        if (payload.Length != payloadLen)
            throw new InvalidDataException(
                $"Roaring bitmap truncated: expected {payloadLen} payload bytes, got {payload.Length}.");
        uint expectedCrc = bodyReader.ReadUInt32();
        if (bodyStream.Position != bodyStream.Length)
            throw new InvalidDataException("Roaring bitmap body has trailing bytes.");
        uint actualCrc = Crc32.Compute(payload);
        if (expectedCrc != actualCrc)
            throw new InvalidDataException(
                $"Roaring bitmap CRC mismatch: expected 0x{expectedCrc:X8}, got 0x{actualCrc:X8}. The file is corrupt.");

        using var stream = new MemoryStream(payload);
        using var payloadReader = new BinaryReader(stream);
        return ReadPayload(payloadReader);
    }

    private static RoaringBitmap ReadPayload(BinaryReader reader)
    {
        int chunkCount = reader.ReadInt32();
        if (chunkCount < 0 || chunkCount > (reader.BaseStream.Length - reader.BaseStream.Position) / 3 || chunkCount > 1 << 16)
            throw new InvalidDataException($"Invalid Roaring bitmap chunk count: {chunkCount}.");

        var bitmap = new RoaringBitmap();
        bitmap._keys = new ushort[Math.Max(chunkCount, 4)];
        bitmap._containers = new Container[bitmap._keys.Length];
        bitmap._size = chunkCount;
        bitmap._cardinality = 0;

        ushort previousKey = 0;
        for (int i = 0; i < chunkCount; i++)
        {
            bitmap._keys[i] = reader.ReadUInt16();
            if (i > 0 && bitmap._keys[i] <= previousKey)
                throw new InvalidDataException("Roaring bitmap chunk keys are not strictly increasing.");
            previousKey = bitmap._keys[i];

            byte type = reader.ReadByte();
            switch (type)
            {
                case 0: // Array
                    int count = reader.ReadUInt16();
                    if (count > (reader.BaseStream.Length - reader.BaseStream.Position) / sizeof(ushort))
                        throw new InvalidDataException("Roaring array container is truncated.");
                    var values = new ushort[count];
                    for (int j = 0; j < count; j++)
                        values[j] = reader.ReadUInt16();
                    bitmap._containers[i] = new ArrayContainer(values, count);
                    bitmap._cardinality += count;
                    break;
                case 1: // Bitmap
                    if (reader.BaseStream.Length - reader.BaseStream.Position < 1024L * sizeof(ulong))
                        throw new InvalidDataException("Roaring bitmap container is truncated.");
                    var words = new ulong[1024];
                    int card = 0;
                    for (int w = 0; w < 1024; w++)
                    {
                        words[w] = reader.ReadUInt64();
                        card += BitOperations.PopCount(words[w]);
                    }
                    bitmap._containers[i] = new BitmapContainer(words, card);
                    bitmap._cardinality += card;
                    break;
                case 2: // Run
                    int runCount = reader.ReadUInt16();
                    if (runCount > (reader.BaseStream.Length - reader.BaseStream.Position) / (2L * sizeof(ushort)))
                        throw new InvalidDataException("Roaring run container is truncated.");
                    var runs = new (ushort Start, ushort Length)[runCount];
                    int runCard = 0;
                    for (int r = 0; r < runCount; r++)
                    {
                        runs[r] = (reader.ReadUInt16(), reader.ReadUInt16());
                        runCard += runs[r].Length + 1;
                    }
                    bitmap._containers[i] = RunContainer.FromRuns(runs);
                    bitmap._cardinality += runCard;
                    break;
                default:
                    throw new InvalidDataException($"Unknown container type: {type}");
            }
        }

        if (reader.BaseStream.Position != reader.BaseStream.Length)
            throw new InvalidDataException("Roaring bitmap payload has trailing bytes.");

        return bitmap;
    }

    /// <summary>Serialises this bitmap to the specified file path.</summary>
    /// <param name="filePath">The file path to write to.</param>
    public void Serialise(string filePath)
    {
        using var stream = FileOpenRetry.Open(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream);
        Serialise(writer);
    }

    /// <summary>Deserialises a <see cref="RoaringBitmap"/> from the specified file path.</summary>
    /// <param name="filePath">The file path to read from.</param>
    /// <returns>The deserialised bitmap.</returns>
    public static RoaringBitmap Deserialise(string filePath)
    {
        using var stream = FileOpenRetry.OpenReadDelete(filePath);
        using var reader = new BinaryReader(stream);
        return Deserialise(reader);
    }
}
