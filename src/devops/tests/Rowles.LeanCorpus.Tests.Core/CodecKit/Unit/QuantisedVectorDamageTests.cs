using System.Buffers.Binary;
using System.Numerics;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Fixtures;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Changes small compressed vector files in every position. One changed byte must be refused, or change one document,
/// unless it lies in the values all documents share. It must never fail in another way.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class QuantisedVectorDamageTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const string Refused = "refused";

    public enum Kind { Int8, BinarySign, BinaryWithInt8 }

    [Theory(DisplayName = "Quantised Vectors: A changed byte is refused or stays within one document")]
    [InlineData(Kind.Int8)]
    [InlineData(Kind.BinarySign)]
    [InlineData(Kind.BinaryWithInt8)]
    public void ChangedByte_IsRefusedOrStaysWithinOneDocument(Kind kind)
    {
        var (path, version, body) = Create(kind);
        string[] original = Read(path)!;
        Assert.DoesNotContain(Refused, original);
        // The counts, kind and document flags come first, then what every document shares.
        int documents = BinaryPrimitives.ReadInt32LittleEndian(body), dimension = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4));
        int sharedStart = 9 + (version > 1 ? (documents + 7) / 8 : 0) + (version > 2 ? 1 : 0) + (kind == Kind.BinaryWithInt8 ? 1 : 0);
        int sharedEnd = sharedStart + kind switch { Kind.Int8 => 8, Kind.BinarySign => dimension * 4, _ => dimension * 4 + 4 };

        int refused = 0;
        for (int offset = 0; offset < body.Length; offset++)
        {
            byte kept = body[offset];
            foreach (byte value in Enumerable.Range(0, 8).Select(bit => (byte)(kept ^ 1 << bit)).Append((byte)(kept + 1)).Append((byte)(kept - 1)).Distinct())
            {
                body[offset] = value;
                Write(path, version, body);
                string change = $"Byte {offset} of {body.Length} changed from {kept} to {value}";
                string[]? read = null;
                var failure = Record.Exception(() => read = Read(path));
                Assert.True(failure is null, $"{change}: {failure}");
                if (read is null || read.Contains(Refused))
                    refused++;
                if (read is null)
                    continue;

                int different = Enumerable.Range(0, documents).Count(id => read[id] != original[id]);
                if (offset >= sharedStart && offset < sharedEnd)
                {
                    // The shared centre is stored with its squared length, which must agree. Its last two bytes are the largest part of it.
                    Assert.False(kind == Kind.BinaryWithInt8 && offset >= sharedEnd - 2, $"{change} was accepted.");
                    continue;
                }

                Assert.True(offset >= sharedEnd || version > 1 && offset >= 9, $"{change} was accepted.");
                // A byte of document flags covers eight documents, and only those whose flag changed may differ.
                int expected = offset < sharedStart ? BitOperations.PopCount((uint)(kept ^ value)) : 1;
                Assert.True(different == expected, $"{change} changed {different} documents, not {expected}.");
            }

            body[offset] = kept;
        }

        Assert.True(refused > 80, $"Only {refused} changes to {body.Length} bytes were refused.");
    }

    [Theory(DisplayName = "Quantised Vectors: A document count no file could hold is refused")]
    [InlineData(int.MaxValue)]
    [InlineData(int.MaxValue - 7)]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    public void ImpossibleCount_IsRefused(int count)
    {
        var (path, version, body) = Create(Kind.Int8);
        BinaryPrimitives.WriteInt32LittleEndian(body, count);
        Write(path, version, body);
        Assert.Throws<InvalidDataException>(() => QuantisedVectorReader.Open(path));
    }

    [Theory(DisplayName = "Quantised Vectors: Each kind of file answers only for what it stores")]
    [InlineData(Kind.Int8)]
    [InlineData(Kind.BinarySign)]
    [InlineData(Kind.BinaryWithInt8)]
    public void Reader_RefusesWhatItDoesNotStore(Kind kind)
    {
        var (path, _, _) = Create(kind);
        using var reader = QuantisedVectorReader.Open(path);
        var reads = new (bool Stored, Action<int> Read)[]
        {
            (kind == Kind.Int8, id => reader.GetRawInt8Vector(id)),
            (kind == Kind.Int8, id => reader.GetInt8Correction(id)),
            (kind == Kind.Int8, _ => Assert.True(float.IsFinite(reader.Min))),
            (kind == Kind.Int8, _ => Assert.True(float.IsFinite(reader.Alpha))),
            (kind != Kind.Int8, id => reader.GetRawBBQVector(id)),
            (kind != Kind.Int8, _ => Assert.Equal(reader.Dimension, reader.Centroid.Length)),
            (kind == Kind.BinarySign, id => reader.GetBBQCorrections(id)),
            (kind == Kind.BinaryWithInt8, id => reader.GetOsqCorrections(id)),
            (kind == Kind.BinaryWithInt8, id => reader.GetCanonicalMetadata(id)),
            (kind == Kind.BinaryWithInt8, id => reader.GetCanonicalCodes(id)),
            (kind == Kind.BinaryWithInt8, id => reader.CopyCanonicalRecordTo(id, new byte[CanonicalInt8VectorMetadata.Size + reader.Dimension])),
            (kind == Kind.BinaryWithInt8, _ => Assert.True(float.IsFinite(reader.CentroidSquaredNorm))),
            (kind == Kind.BinaryWithInt8, _ => reader.PrepareBbqQuery(new float[reader.Dimension])),
        };
        foreach (var (stored, read) in reads)
        {
            if (stored)
                read(0);
            else
                Assert.Throws<InvalidOperationException>(() => read(0));
        }

        var byDocument = new List<Action<int>> { id => reader.ReadVector(id) };
        byDocument.AddRange(kind switch
        {
            Kind.Int8 => [id => reader.GetRawInt8Vector(id), id => reader.GetInt8Correction(id)],
            Kind.BinarySign => [id => reader.GetRawBBQVector(id), id => reader.GetBBQCorrections(id)],
            _ => [id => reader.GetRawBBQVector(id), id => reader.GetOsqCorrections(id), id => reader.GetCanonicalMetadata(id), id => reader.GetCanonicalCodes(id)],
        });
        Assert.All(byDocument, read =>
        {
            read(reader.DocCount - 1);
            Assert.Throws<ArgumentOutOfRangeException>(() => read(reader.DocCount));
            Assert.Throws<ArgumentOutOfRangeException>(() => read(-1));
        });
        Assert.False(reader.HasVector(reader.DocCount));
        Assert.False(reader.HasVector(-1));
        Assert.Throws<ArgumentException>(() => reader.ReadVector(0, new float[reader.Dimension + 1]));
        reader.Dispose();
        reader.Dispose();
    }

    #region Helpers

    private (string Path, int Version, byte[] Body) Create(Kind kind)
    {
        string path = Path.Combine(fixture.Path, $"{Guid.NewGuid():N}.vq");
        switch (kind)
        {
            case Kind.Int8:
                var vectors = Enumerable.Range(0, 5).Where(static id => id != 2)
                    .ToDictionary(static id => id, static id => (ReadOnlyMemory<float>)Enumerable.Range(0, 9).Select(i => (i - 4f) * (id + 1) / 20f).ToArray());
                HistoricalInt8VectorFixtures.WriteV3Tag1(path, 5, 9, vectors);
                break;
            case Kind.BinarySign:
                HistoricalBbqVectorFixtures.CopyLegacyDictionary(path, 1, 3, "DefaultConfig_WritesVecNotVq");
                break;
            default:
                HistoricalBbqVectorFixtures.CopyOsq(path, 5, 129, "WriteAndRead_V3BodyHasLockedArraysAndPreservesCanonicalRows");
                break;
        }

        using var input = new IndexInput(path);
        using var frame = CodecFileReader.OpenSupported(input, VectorCodecFiles.Quantised);
        using var body = frame.OpenBodyInput();
        byte[] bytes = new byte[body.Length];
        body.ReadBytes(bytes);
        return (path, frame.FormatVersion, bytes);
    }

    [Theory(DisplayName = "Quantised Vectors: A scale that gives no usable values is refused")]
    [InlineData(float.NaN, 1f)]
    [InlineData(0f, float.NaN)]
    [InlineData(0f, float.PositiveInfinity)]
    [InlineData(0f, -1f)]
    [InlineData(1f, 3e38f)]
    public void ImpossibleScale_IsRefused(float smallest, float step)
    {
        var (path, version, body) = Create(Kind.Int8);
        int start = 9 + (version > 1 ? (BinaryPrimitives.ReadInt32LittleEndian(body) + 7) / 8 : 0) + (version > 2 ? 1 : 0);
        BinaryPrimitives.WriteSingleLittleEndian(body.AsSpan(start), smallest);
        BinaryPrimitives.WriteSingleLittleEndian(body.AsSpan(start + 4), step);
        Write(path, version, body);
        Assert.Throws<InvalidDataException>(() => QuantisedVectorReader.Open(path).Dispose());
    }

    private static void Write(string path, int version, byte[] body)
        => CodecFileWriter.WriteAtomically(path, VectorCodecFiles.Quantised.FormatId, version, durable: false, output => output.WriteBytes(body));

    /// <summary>Describes everything stored for each document, or returns null when the file is refused as a whole.</summary>
    private static string[]? Read(string path)
    {
        QuantisedVectorReader reader;
        try
        {
            reader = QuantisedVectorReader.Open(path);
        }
        catch (InvalidDataException)
        {
            return null;
        }

        using (reader)
        {
            return [.. Enumerable.Range(0, reader.DocCount).Select(id =>
            {
                try
                {
                    string vector = $"{reader.HasVector(id)} {string.Join(',', reader.ReadVector(id).Select(BitConverter.SingleToInt32Bits))} ";
                    if (reader.Quantisation == VectorQuantisation.Int8)
                        return vector + Convert.ToHexString(reader.GetRawInt8Vector(id)) + BitConverter.SingleToInt32Bits(reader.GetInt8Correction(id));
                    vector += Convert.ToHexString(reader.GetRawBBQVector(id));
                    if (reader.StorageKind == QuantisedVectorStorageKind.LegacyBbqSign)
                    {
                        var (first, second, third) = reader.GetBBQCorrections(id);
                        return $"{vector} {BitConverter.SingleToInt32Bits(first)} {BitConverter.SingleToInt32Bits(second)} {BitConverter.SingleToInt32Bits(third)}";
                    }

                    var corrections = reader.GetOsqCorrections(id);
                    byte[] record = new byte[CanonicalInt8VectorMetadata.Size + reader.Dimension];
                    reader.CopyCanonicalRecordTo(id, record);
                    Assert.True(reader.GetCanonicalCodes(id).SequenceEqual(record.AsSpan(CanonicalInt8VectorMetadata.Size)));
                    return $"{vector} {BitConverter.SingleToInt32Bits(corrections.LowerInterval)} {BitConverter.SingleToInt32Bits(corrections.UpperInterval)} {BitConverter.SingleToInt32Bits(corrections.AdditionalCorrection)} {Convert.ToHexString(record)}";
                }
                catch (InvalidDataException)
                {
                    return Refused;
                }
            })];
        }
    }

    #endregion
}
