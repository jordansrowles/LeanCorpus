using System.Buffers.Binary;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Changes small stored field files in every position. One changed byte must be refused, or change the values of one
/// document or the name of one field. It must never move values to another document or fail in another way.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class StoredFieldsDamageTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly string[] Names = ["id", "title", "tag"];

    [Theory(DisplayName = "Stored Fields: A changed byte is refused or stays within one document")]
    [InlineData(FieldCompressionPolicy.None, true)]
    [InlineData(FieldCompressionPolicy.None, false)]
    [InlineData(FieldCompressionPolicy.Lz4, true)]
    [InlineData(FieldCompressionPolicy.Zstandard, true)]
    [InlineData(FieldCompressionPolicy.Brotli, true)]
    [InlineData(FieldCompressionPolicy.Deflate, true)]
    [InlineData(FieldCompressionPolicy.Deflate, false)]
    [InlineData(FieldCompressionPolicy.Snappy, true)]
    public void ChangedByte_IsRefusedOrStaysWithinOneDocument(FieldCompressionPolicy compression, bool changeData)
    {
        string path = Path.Combine(fixture.Path, $"damage-{compression}-{changeData}");
        var documents = CreateDocuments();
        StoredFieldsWriter.Write(path + ".fdt", path + ".fdx", documents.Count, id => documents[id], blockSize: 2, compression);
        string[] original = Read(path, documents.Count)!;
        Assert.Equal(documents.Select(Describe), original);

        string file = path + (changeData ? ".fdt" : ".fdx");
        var descriptor = changeData ? StoredFieldsCodecFiles.Data : StoredFieldsCodecFiles.Index;
        byte[] body = ReadBody(file, descriptor);
        int refused = 0;
        for (int offset = 0; offset < body.Length; offset++)
        {
            byte kept = body[offset];
            foreach (byte value in Enumerable.Range(0, 8).Select(bit => (byte)(kept ^ 1 << bit)).Append((byte)(kept + 1)).Append((byte)(kept - 1)).Distinct())
            {
                body[offset] = value;
                CodecFileWriter.WriteAtomically(file, descriptor, durable: false, output => output.WriteBytes(body));
                string change = $"Byte {offset} of {body.Length} changed from {kept} to {value}";
                string?[]? read;
                try
                {
                    read = Read(path, documents.Count);
                }
                catch (Exception exception)
                {
                    Assert.Fail($"{change}: {exception}");
                    return;
                }

                if (read is null || read.Contains(null))
                    refused++;
                // Compressed bytes can expand to anything of the right length, so only their refusal can be checked.
                if (read is null || compression != FieldCompressionPolicy.None)
                    continue;

                int[] different = [.. Enumerable.Range(0, read.Length).Where(id => read[id] is not null && read[id] != original[id])];
                bool renamed = different.Length > 1 && Names.Any(name => different.All(id => original[id].Contains($"[{name}]", StringComparison.Ordinal)));
                Assert.True(different.Length <= 1 || renamed,
                    $"{change} changed documents {string.Join(", ", different)}:{Environment.NewLine}{string.Join(Environment.NewLine, different.Select(id => $"{original[id]} => {read[id]}"))}");
            }

            body[offset] = kept;
        }

        Assert.True(refused > body.Length, $"Only {refused} changes to {body.Length} bytes were refused.");
    }

    [Fact(DisplayName = "Stored Fields: Offsets moved on by one document are refused, not read as other documents")]
    public void MovedOffsets_AreRefused()
    {
        string path = Path.Combine(fixture.Path, "offsets");
        var documents = CreateDocuments();
        StoredFieldsWriter.Write(path + ".fdt", path + ".fdx", documents.Count, id => documents[id], blockSize: 5, FieldCompressionPolicy.None);
        byte[] body = ReadBody(path + ".fdt", StoredFieldsCodecFiles.Data);
        // The block size and compression, then the block: its document count and two lengths, then an offset for each document.
        const int offsets = 5 + 3 * sizeof(int);
        body.AsSpan(offsets + sizeof(int), 4 * sizeof(int)).CopyTo(body.AsSpan(offsets));
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(offsets + 4 * sizeof(int)), BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(5 + sizeof(int))) - 1);
        CodecFileWriter.WriteAtomically(path + ".fdt", StoredFieldsCodecFiles.Data, durable: false, output => output.WriteBytes(body));

        using var reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");
        for (int id = 0; id < documents.Count; id++)
            Assert.Contains("must be zero", Assert.Throws<InvalidDataException>(() => reader.ReadDocumentValues(id)).Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Stored Fields: Compression that cannot run here is not reported as damage")]
    public void UnavailableCompression_IsNotDamage()
    {
        Exception[] unavailable = [new PlatformNotSupportedException(), new DllNotFoundException(), new TypeInitializationException("Codec", null), new BadImageFormatException(), new OutOfMemoryException()];
        Assert.All(unavailable, exception => Assert.All(Reads(exception), read => Assert.Same(exception, Record.Exception(read))));

        Exception[] damage = [new EndOfStreamException(), new ArgumentException("bad data"), new IndexOutOfRangeException()];
        Assert.All(damage, exception => Assert.All(Reads(exception), read => Assert.Same(exception, Assert.Throws<InvalidDataException>(read).InnerException)));

        static Action[] Reads(Exception exception) =>
        [
            () => StoredFieldCompression.Decompress([1], 1, 1, new FailingCodec(exception)),
            () => StoredFieldCompression.Decompress(new ReadOnlySpan<byte>([1]), 1, new FailingCodec(exception)),
        ];
    }

    private sealed class FailingCodec(Exception exception) : IFieldCompressionCodec
    {
        public byte PolicyByte => 200;

        public byte[] Compress(ReadOnlySpan<byte> raw) => throw exception;

        public byte[] Decompress(ReadOnlySpan<byte> compressed, int originalSize) => throw exception;
    }

    /// <summary>Returns every document, with null for a refused one, or null when the files are refused as a whole.</summary>
    private static string[]? Read(string path, int count)
    {
        StoredFieldsReader reader;
        try
        {
            reader = StoredFieldsReader.Open(path + ".fdt", path + ".fdx");
        }
        catch (InvalidDataException)
        {
            return null;
        }

        using (reader)
        {
            // No single change can add or remove a document unnoticed.
            Assert.Equal(count, reader.DocCount);
            var documents = new string[count];
            for (int id = 0; id < count; id++)
            {
                try
                {
                    var values = reader.ReadDocumentValues(id);
                    documents[id] = Describe(values);
                    foreach (string name in Names)
                        Assert.Equal(values.TryGetValue(name, out var stored) && stored.Count > 0, reader.HasField(id, name));
                    foreach (var (name, stored) in reader.ReadDocumentValues(id, new HashSet<string> { "tag" }))
                        Assert.Equal(("tag", values[name].Count), (name, stored.Count));
                }
                catch (InvalidDataException)
                {
                    documents[id] = null!;
                }
            }

            return documents;
        }
    }

    private static string Describe(Dictionary<string, List<StoredFieldValue>> document)
        => string.Concat(document.OrderBy(static field => field.Key, StringComparer.Ordinal).Select(static field =>
            $"[{field.Key}]" + string.Join(',', field.Value.Select(static value => $"{value.Kind}:{Convert.ToHexString(value.GetEncodedBytes())}"))));

    private static byte[] ReadBody(string path, CodecFileDescriptor descriptor)
    {
        using var input = new IndexInput(path);
        using var session = CodecFileReader.Open(input, descriptor);
        return session.ReadBody();
    }

    private static List<Dictionary<string, List<StoredFieldValue>>> CreateDocuments()
        => [.. Enumerable.Range(0, 5).Select(static id =>
        {
            var document = new Dictionary<string, List<StoredFieldValue>>(StringComparer.Ordinal)
            {
                ["id"] = [StoredFieldValue.FromLong(1000 + id)],
            };
            if (id != 1)
                document["title"] = [StoredFieldValue.FromString($"title {id}"), StoredFieldValue.FromString("")];
            // A field can be stored without any values.
            if (id == 1)
                document["title"] = [];
            if (id > 2)
                document["tag"] = [StoredFieldValue.FromBinary([1, 2, (byte)id])];
            return document;
        })];
}
