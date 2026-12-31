using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Tests of hierarchical facet paths and of the text that stands for them in an index.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class FacetPathTests
{
    private const string Prefix = FacetPathEncoder.Prefix;

    [Fact(DisplayName = "FacetPath: A path needs between 1 and 32 parts, none of them null")]
    public void Construction_ChecksItsParts()
    {
        Assert.Equal("components", Assert.Throws<ArgumentNullException>(() => new FacetPath((string[])null!)).ParamName);
        Assert.Equal("components", Assert.Throws<ArgumentException>(() => new FacetPath()).ParamName);
        Assert.Equal("components", Assert.Throws<ArgumentException>(() => new FacetPath("Wales", null!, "Conwy")).ParamName);
        string[] longest = [.. Enumerable.Range(0, FacetPath.MaximumDepth).Select(static i => $"level {i}")];
        Assert.Equal(longest, new FacetPath(longest).Components);
        Assert.Equal(33, Assert.Throws<ArgumentOutOfRangeException>(() => new FacetPath([.. longest, "one more"])).ActualValue);
        // An empty part is a part.
        Assert.Equal(["", ""], new FacetPath("", "").Components);
    }

    [Fact(DisplayName = "FacetPath: Changing the parts afterwards does not change the path")]
    public void Path_KeepsItsOwnParts()
    {
        string[] parts = ["England", "Kent"];
        var path = new FacetPath(parts);
        parts[1] = "Devon";

        Assert.Equal(["England", "Kent"], path.Components);
        Assert.Equal("England / Kent", path.ToString());
        Assert.Throws<NotSupportedException>(() => ((IList<string>)path.Components)[0] = "Wales");
    }

    [Fact(DisplayName = "FacetPath: Paths are equal when all of their parts are, in order and by case")]
    public void Equality_ComparesEveryPart()
    {
        FacetPath[] different =
        [
            new("England", "Kent"), new("Kent", "England"), new("England"), new("England", "kent"),
            new("England", "Kent", "Dover"), new("EnglandKent"), new("England", ""), new("England / Kent"),
        ];
        for (int i = 0; i < different.Length; i++)
        {
            for (int j = 0; j < different.Length; j++)
            {
                var copy = new FacetPath([.. different[j].Components]);
                Assert.Equal(i == j, different[i].Equals(copy));
                Assert.Equal(i == j, different[i].Equals((object)copy));
            }
            Assert.Equal(different[i].GetHashCode(), new FacetPath([.. different[i].Components]).GetHashCode());
        }

        Assert.False(different[0].Equals(null));
        Assert.False(different[0].Equals((object?)null));
        Assert.False(different[0].Equals("England / Kent"));
        Assert.Equal(different.Length, different.Concat(different.Select(static path => new FacetPath([.. path.Components]))).ToHashSet().Count);
    }

    [Fact(DisplayName = "FacetPath: The indexed values lead back to the parts, whatever these hold")]
    public void IndexedValues_CanBeReadBack()
    {
        // Parts that look like the text around them.
        string[] parts = ["", "3:abc", ":", "/", "12", Prefix, "Llanfairpwll", "😀", new string('x', 1234), "0:"];
        var path = new FacetPath(parts);

        IReadOnlyList<string> values = path.ToIndexedValues();

        Assert.Equal(parts.Length, values.Distinct(StringComparer.Ordinal).Count());
        for (int depth = 0; depth < parts.Length; depth++)
        {
            Assert.True(FacetPathEncoder.IsEncodedPath(values[depth]));
            var parent = depth == 0 ? null : new FacetPath(parts[..depth]);
            Assert.True(FacetPathEncoder.TryGetImmediateChild(values[depth], parent, out string? child));
            Assert.Equal(parts[depth], child);
            // It is a child of no other level, and not of a parent with another name.
            for (int other = 0; other < parts.Length; other++)
            {
                if (other != depth)
                    Assert.False(FacetPathEncoder.TryGetImmediateChild(values[depth], other == 0 ? null : new FacetPath(parts[..other]), out _));
            }
            if (depth > 0)
                Assert.False(FacetPathEncoder.TryGetImmediateChild(values[depth], new FacetPath([.. parts[..(depth - 1)], "another"]), out _));
        }
    }

    [Theory(DisplayName = "FacetPath: Text that is not a whole path is refused")]
    [InlineData("")]
    [InlineData("4:Kent")]
    [InlineData(Prefix)]
    [InlineData(Prefix + "Kent")]
    [InlineData(Prefix + ":Kent")]
    [InlineData(Prefix + "4")]
    [InlineData(Prefix + "4:Ken")]
    [InlineData(Prefix + "4:Kents")]
    [InlineData(Prefix + "3:Kent")]
    [InlineData(Prefix + "-4:Kent")]
    [InlineData(Prefix + "+4:Kent")]
    [InlineData(Prefix + " 4:Kent")]
    [InlineData(Prefix + "4x:Kent")]
    [InlineData(Prefix + "٤:Kent")]
    [InlineData(Prefix + "4:Kent5:Dov")]
    // Lengths that no longer fit in 32 bits: one that turns negative, and one that comes out as 4.
    [InlineData(Prefix + "2147483652:Kent")]
    [InlineData(Prefix + "4294967300:Kent")]
    [InlineData(Prefix + "99999999999999999999:Kent")]
    public void OtherText_IsRefused(string value)
    {
        Assert.False(FacetPathEncoder.IsEncodedPath(value));
        Assert.False(FacetPathEncoder.TryGetImmediateChild(value, null, out string? child));
        Assert.Null(child);
    }

    [Fact(DisplayName = "FacetPath: The encoder accepts only the number of parts that a path can have")]
    public void Encoder_ChecksTheNumberOfParts()
    {
        string[] parts = [.. Enumerable.Repeat("a", FacetPath.MaximumDepth + 1)];
        Assert.Throws<ArgumentOutOfRangeException>(() => FacetPathEncoder.EncodePrefixes([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => FacetPathEncoder.EncodePrefixes(parts));
        Assert.Throws<ArgumentOutOfRangeException>(() => FacetPathEncoder.Encode(parts, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FacetPathEncoder.Encode(parts, FacetPath.MaximumDepth + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => FacetPathEncoder.Encode(["a"], 2));

        string deepest = FacetPathEncoder.Encode(parts, FacetPath.MaximumDepth);
        Assert.True(FacetPathEncoder.IsEncodedPath(deepest));
        Assert.False(FacetPathEncoder.IsEncodedPath(deepest + "1:a"));
    }
}
