using Rowles.LeanCorpus.Codecs.Vectors;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class VectorFilePathsTests
{
    [Fact]
    public void Sanitise_AllSafeChars_ReturnsIdentical()
    {
        const string name = "ABCDEFGHIJKLMNOPQRSTUVWXYZ_abcdefghijklmnopqrstuvwxyz0123456789";

        var result = VectorFilePaths.Sanitise(name);

        Assert.Equal(name, result);
    }

    [Fact]
    public void Sanitise_UnderscoreIsPreserved_NoHashAppended()
    {
        const string name = "my_field";

        var result = VectorFilePaths.Sanitise(name);

        Assert.Equal("my_field", result);
        Assert.DoesNotContain("_", result[result.LastIndexOf('d')..]);
    }

    [Theory]
    [InlineData("field@name", "field_name")]
    [InlineData("field name", "field_name")]
    [InlineData("field.name", "field_name")]
    [InlineData("field-name", "field_name")]
    [InlineData("abc@def", "abc_def")]
    [InlineData("a/b\\c", "a_b_c")]
    [InlineData("caf\u00E9", "caf_")]
    public void Sanitise_UnsafeChar_ReplacesWithUnderscoreAndAppendsHash(string input, string expectedSafePrefix)
        => Assert.Equal($"{expectedSafePrefix}_{Hash(input)}", VectorFilePaths.Sanitise(input));

    [Theory]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(5000)]
    public void Sanitise_LongSafeName_IsKept(int length)
    {
        var name = string.Concat(Enumerable.Range(0, length).Select(static i => (char)('a' + i % 26)));

        Assert.Equal(name, VectorFilePaths.Sanitise(name));
    }

    [Theory]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(5000)]
    public void Sanitise_LongUnsafeName_IsReplacedAndGetsHash(int length)
    {
        var name = new string('a', length - 1) + "@";

        Assert.Equal($"{new string('a', length - 1)}__{Hash(name)}", VectorFilePaths.Sanitise(name));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void Sanitise_NullOrEmpty_ThrowsArgumentException(string? input)
    {
        Assert.ThrowsAny<ArgumentException>(() => VectorFilePaths.Sanitise(input!));
    }

    /// <summary>The first eight bytes of the name's SHA-256.</summary>
    private static string Hash(string name)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)))[..16];
}
