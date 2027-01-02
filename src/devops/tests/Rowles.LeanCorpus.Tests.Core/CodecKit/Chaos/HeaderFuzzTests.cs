using FsCheck;
using FsCheck.Xunit;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit.Formats;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.CodecKit;
[Category(TestCategory.Chaos)]
[Area(TestArea.CodecKit)]
[Technique(TestTechnique.PropertyBased)]
public sealed class HeaderFuzzTests : IClassFixture<ChaosDirectoryFixture>
{
    private readonly ChaosDirectoryFixture _fixture;

    public HeaderFuzzTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    [Property(MaxTest = 300)]
    public void RandomBytes_AsHeader_AreReadOrRefused(byte[] randomBytes) => CheckHeader(randomBytes);

    [Theory(DisplayName = "Codec header: A body length that the file does not have is refused without reserving memory for it")]
    [InlineData(new byte[] { 1, 0xFE, 0xFF, 0xFF, 0xFF, 0x0F })] // 2,147,483,647
    [InlineData(new byte[] { 1, 0x80, 0x80, 0x80, 0x80, 0x20 })] // 4,294,967,296
    [InlineData(new byte[] { 1, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF })]
    [InlineData(new byte[] { 1, 0x01 })] // -1
    [InlineData(new byte[] { 1, 0x08, 7, 7, 7 })] // 4, with three bytes left
    public void BodyLengthThatDoesNotFit_IsRefused(byte[] file)
    {
        CheckHeader(file);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.False(CheckHeader(file));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
    }

    /// <summary>Whether both readers accept the bytes. They must agree, and may only fail in the two ways that callers expect.</summary>
    private bool CheckHeader(byte[] file)
    {
        var path = Path.Combine(_fixture.Path, $"hf_{Guid.NewGuid():N}.dat");
        File.WriteAllBytes(path, file);
        using var input = new IndexInput(path);
        using var reader = new BinaryReader(new MemoryStream(file));

        bool mapped = TryRead(() => CodecFileHeader.Read(input, CodecFormats.TermDictionary), file);
        Assert.Equal(mapped, TryRead(() => CodecFileHeader.Read(reader, CodecFormats.TermDictionary), file));
        return mapped;
    }

    private static bool TryRead(Func<CodecFileHeader.ReadResult> read, byte[] file)
    {
        CodecFileHeader.ReadResult result;
        try
        {
            result = read();
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException)
        {
            return false;
        }

        Assert.Equal(file[0], result.Version);
        Assert.True(file.AsSpan(1).IndexOf(result.Body) >= 0, "The body must come from the file.");
        return true;
    }

    [Property(MaxTest = 50)]
    public void RoundTrip_AnyBody_ReturnsSameVersionAndBody(byte[] body)
    {
        var path = Path.Combine(_fixture.Path, $"hf_rt_{Guid.NewGuid():N}.dat");

        using (var output = new IndexOutput(path))
        {
            CodecFileHeader.Write(output, CodecFormats.TermDictionary, body);
            output.Flush();
        }

        using var input = new IndexInput(path);
        var result = CodecFileHeader.Read(input, CodecFormats.TermDictionary);

        Assert.Equal(1, result.Version);
        Assert.Equal(1, File.ReadAllBytes(path)[0]);
        Assert.Equal(body, result.Body);
    }

    [Property(MaxTest = 50)]
    public void ReadVersion_FollowedByReadRemaining_MatchesOriginalBody(byte[] body)
    {
        var path = Path.Combine(_fixture.Path, $"hf_ver_{Guid.NewGuid():N}.dat");

        using (var output = new IndexOutput(path))
        {
            CodecFileHeader.Write(output, CodecFormats.TermDictionary, body);
            output.Flush();
        }

        using var input = new IndexInput(path);
        byte version = CodecFileHeader.ReadVersion(input, CodecFormats.TermDictionary);

        // Read remaining bytes (past header)
        long remaining = input.Length - input.Position;
        byte[] remainingBytes = new byte[remaining];
        for (long i = 0; i < remaining; i++)
            remainingBytes[i] = input.ReadByte();

        Assert.Equal(File.ReadAllBytes(path)[0], version);
        Assert.Equal(body, remainingBytes);
    }
}
