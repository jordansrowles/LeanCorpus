using Rowles.LeanCorpus.Codecs.Vectors;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Unit tests for <see cref="InMemoryVectorSource"/> covering Count and GetVector branches.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class InMemoryVectorSourceTests
{
    private static InMemoryVectorSource Build(Dictionary<int, ReadOnlyMemory<float>> vectors, int dimension = 3)
        => new(vectors, dimension);

    [Fact(DisplayName = "InMemoryVectorSource.Count: Reaches To The Highest Document")]
    public void Count_ReachesToTheHighestDocument()
    {
        Assert.Equal(2, Build(new() { [0] = new float[] { 1f, 2f, 3f }, [1] = new float[] { 4f, 5f, 6f } }).Count);
        Assert.Equal(8, Build(new() { [7] = new float[] { 1f, 2f, 3f } }).Count);
        Assert.Equal(0, Build([]).Count);
    }

    [Fact(DisplayName = "InMemoryVectorSource.Count: Empty Dictionary Returns Zero")]
    public void Count_EmptyDictionary_ReturnsZero()
    {
        var source = Build(new Dictionary<int, ReadOnlyMemory<float>>());
        Assert.Equal(0, source.Count);
    }

    [Fact(DisplayName = "InMemoryVectorSource.GetVector: Known DocId Returns Correct Span")]
    public void GetVector_KnownDocId_ReturnsCorrectSpan()
    {
        var source = Build(new() { [7] = new float[] { 1f, 2f, 3f }, [2] = new float[] { 4f, 5f, 6f }, [4] = new float[] { 7f, 8f, 9f } });

        Assert.Equal([1f, 2f, 3f], source.GetVector(7).ToArray());
        Assert.Equal([4f, 5f, 6f], source.GetVector(2).ToArray());
        Assert.Equal([7f, 8f, 9f], source.GetVector(4).ToArray());
    }

    [Fact(DisplayName = "InMemoryVectorSource.GetVector: Missing DocId Throws KeyNotFoundException")]
    public void GetVector_MissingDocId_ThrowsKeyNotFoundException()
    {
        var source = Build(new Dictionary<int, ReadOnlyMemory<float>>());
        Assert.Throws<KeyNotFoundException>(() => source.GetVector(99));
    }

    [Fact(DisplayName = "InMemoryVectorSource: Null Vectors Dictionary Throws ArgumentNullException")]
    public void Constructor_NullVectors_ThrowsArgumentNullException()
        => Assert.Throws<ArgumentNullException>(() => new InMemoryVectorSource(null!, 3));
}
