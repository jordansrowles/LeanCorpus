namespace Rowles.LeanCorpus.Tests.Core.Util;

using Rowles.LeanCorpus.Util;

/// <summary>
/// Contains unit tests for Roaring Bitmap.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Util)]
public sealed class RoaringBitmapTests
{
    /// <summary>Counts, lists and finds exactly these values, and not those next to them.</summary>
    private static void AssertHolds(RoaringBitmap bitmap, params int[] expected)
    {
        Assert.Equal(expected.Order(), bitmap.ToList());
        Assert.Equal(expected.Length, bitmap.Cardinality);
        Assert.Equal(expected.Length == 0, bitmap.IsEmpty);
        var values = expected.ToHashSet();
        foreach (int v in expected)
        {
            Assert.True(bitmap.Contains(v), $"{v} is missing.");
            Assert.Equal(values.Contains(v + 1), bitmap.Contains(v + 1));
            Assert.Equal(v > 0 && values.Contains(v - 1), v > 0 && bitmap.Contains(v - 1));
        }
    }

    [Fact(DisplayName = "Add: Contains Single Value")]
    public void Add_Contains_SingleValue()
    {
        var rb = new RoaringBitmap();
        rb.Add(42);
        Assert.True(rb.Contains(42));
        Assert.False(rb.Contains(43));
    }

    [Fact(DisplayName = "Add: Contains Multiple Values")]
    public void Add_Contains_MultipleValues()
    {
        var rb = new RoaringBitmap();
        int[] values = [5, 100, 999, 65536, 200_000, 1_000_000];
        foreach (int v in values)
            rb.Add(v);

        AssertHolds(rb, values);
    }

    [Fact(DisplayName = "Cardinality: Reflects Added Values")]
    public void Cardinality_ReflectsAddedValues()
    {
        var rb = new RoaringBitmap();
        for (int i = 0; i < 50; i++)
        {
            rb.Add(i * 7_000);
            rb.Add(i * 7_000);
            Assert.Equal(i + 1, rb.Cardinality);
        }
    }

    [Fact(DisplayName = "Remove: Takes out one value and no other")]
    public void Remove_TakesOutOneValue()
    {
        var rb = new RoaringBitmap();
        rb.Add(10);
        rb.Add(20);
        rb.Add(30);

        Assert.True(rb.Remove(20));

        AssertHolds(rb, 10, 30);
    }

    [Fact(DisplayName = "Remove: Non Existent Returns False")]
    public void Remove_NonExistent_ReturnsFalse()
    {
        var rb = new RoaringBitmap();
        Assert.False(rb.Remove(1));
        rb.Add(1);

        Assert.False(rb.Remove(999));
        Assert.False(rb.Remove(65536 + 1));

        AssertHolds(rb, 1);
    }

    [Fact(DisplayName = "Array Container: Converts To Bitmap Above 4096")]
    public void ArrayContainer_ConvertsToBitmap_Above4096()
    {
        var rb = new RoaringBitmap();
        // Add 4097 values in the same 64K chunk (chunk 0)
        for (int i = 0; i < 4097; i++)
            rb.Add(i);

        Assert.Equal(4097, rb.Cardinality);
        // Verify all values present
        for (int i = 0; i < 4097; i++)
            Assert.True(rb.Contains(i), $"Should contain {i}");
        AssertForm(rb, form: 1, bytes: 8192);
        rb.Remove(0);
        AssertForm(rb, form: 0, bytes: 2 + 2 * 4096);
    }

    /// <summary>The one chunk is stored as a list (0), as bits (1) or as runs (2), and takes this many bytes.</summary>
    private static void AssertForm(RoaringBitmap bitmap, byte form, int bytes)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream))
            bitmap.Serialise(writer);
        // At the end: one chunk (four bytes), its key (two), its form (one), the values and a checksum (four).
        byte[] end = stream.ToArray()[^(4 + 2 + 1 + bytes + 4)..];
        Assert.Equal([1, 0, 0, 0, 0, 0, form], end[..7]);
    }

    [Fact(DisplayName = "Bitmap Container: Converts To Array Below 4096")]
    public void BitmapContainer_ConvertsToArray_Below4096()
    {
        var rb = new RoaringBitmap();
        // Add 5000 values to force bitmap
        for (int i = 0; i < 5000; i++)
            rb.Add(i);

        // Remove down to 4000
        for (int i = 4999; i >= 4000; i--)
            rb.Remove(i);

        Assert.Equal(4000, rb.Cardinality);
        for (int i = 0; i < 4000; i++)
            Assert.True(rb.Contains(i));
        AssertForm(rb, form: 0, bytes: 2 + 2 * 4000);
    }

    [Fact(DisplayName = "Add Range: Adds Consecutive Doc IDs")]
    public void AddRange_AddsConsecutiveDocIds()
    {
        var rb = new RoaringBitmap();
        rb.AddRange(1000, 2000);

        Assert.Equal(1000, rb.Cardinality);
        Assert.False(rb.Contains(999));
        Assert.True(rb.Contains(1000));
        Assert.True(rb.Contains(1999));
        Assert.False(rb.Contains(2000));
    }

    [Fact(DisplayName = "Cross Container: Values In Multiple Chunks")]
    public void CrossContainer_ValuesInMultipleChunks()
    {
        var rb = new RoaringBitmap();
        foreach (int v in new[] { 5 * 65536, 0, 100 * 65536, 65536, 65535 })
            rb.Add(v);

        AssertHolds(rb, 0, 65535, 65536, 5 * 65536, 100 * 65536);
    }

    [Fact(DisplayName = "Enumeration: Yields In Sorted Order")]
    public void Enumeration_YieldsInSortedOrder()
    {
        var rb = new RoaringBitmap();
        foreach (int v in new[] { 200_000, 10, 100_000, 5, 65536 })
            rb.Add(v);

        Assert.Equal([5, 10, 65536, 100_000, 200_000], rb.ToList());
    }

    [Fact(DisplayName = "Large Scale: One Million Doc IDs")]
    public void LargeScale_OneMillion_DocIds()
    {
        const int range = 10_000_000;
        var rb = new RoaringBitmap();
        var rng = new Random(42); // NOSONAR - a fixed seed repeats the same test data.
        var added = new bool[range];
        for (int i = 0; i < 1_000_000; i++)
        {
            int v = rng.Next(0, range);
            added[v] = true;
            rb.Add(v);
        }

        Assert.Equal(added.Count(static present => present), rb.Cardinality);
        int wrong = Enumerable.Range(0, range).Count(v => rb.Contains(v) != added[v]);
        Assert.Equal(0, wrong);
    }

    [Fact(DisplayName = "Optimise Runs: Converts Consecutive Ranges")]
    public void OptimiseRuns_ConvertsConsecutiveRanges()
    {
        var rb = new RoaringBitmap();
        rb.AddRange(100, 600);

        int cardBefore = rb.Cardinality;
        rb.OptimiseRuns();

        Assert.Equal(cardBefore, rb.Cardinality);
        Assert.True(rb.Contains(100));
        Assert.True(rb.Contains(599));
        Assert.False(rb.Contains(600));
        AssertForm(rb, form: 2, bytes: 2 + 4);
    }

    [Fact(DisplayName = "Is Empty: When New Is True")]
    public void IsEmpty_WhenNew_IsTrue()
    {
        var rb = new RoaringBitmap();
        Assert.True(rb.IsEmpty);
    }

    [Fact(DisplayName = "Is Empty: After Add And Remove All Is True")]
    public void IsEmpty_AfterAddAndRemoveAll_IsTrue()
    {
        var rb = new RoaringBitmap();
        rb.Add(42);
        Assert.False(rb.IsEmpty);
        rb.Remove(42);

        Assert.True(rb.IsEmpty);
        AssertHolds(rb);
    }

    [Fact(DisplayName = "Duplicate Add: Does Not Increase Cardinality")]
    public void DuplicateAdd_DoesNotIncreaseCardinality()
    {
        var rb = new RoaringBitmap();
        rb.Add(100);
        rb.Add(100);
        rb.Add(100);
        Assert.Equal(1, rb.Cardinality);
    }

    [Theory(DisplayName = "And, Or: The same as for sets, whatever form the chunks have")]
    [InlineData("list", "list")]
    [InlineData("list", "bits")]
    [InlineData("list", "runs")]
    [InlineData("bits", "bits")]
    [InlineData("bits", "runs")]
    [InlineData("runs", "runs")]
    public void AndOr_MatchSets(string first, string second)
    {
        var (a, inA) = Create(first, offset: 0);
        var (b, inB) = Create(second, offset: 50);
        int[] both = [.. inA.Intersect(inB).Order()], either = [.. inA.Union(inB).Order()];
        Assert.NotEmpty(both);

        AssertHolds(RoaringBitmap.And(a, b), both);
        AssertHolds(RoaringBitmap.And(b, a), both);
        AssertHolds(RoaringBitmap.Or(a, b), either);
        AssertHolds(RoaringBitmap.Or(b, a), either);
        AssertHolds(a, inA);
        AssertHolds(b, inB);

        static (RoaringBitmap, int[]) Create(string form, int offset)
        {
            // Chunks 0, 1 and one that the other bitmap does not have.
            int[] inChunk = form switch
            {
                "list" => [.. Enumerable.Range(0, 100).Select(i => offset + i * 5)],
                "bits" => [.. Enumerable.Range(0, 6_000).Select(i => offset + i * 2)],
                _ => [.. Enumerable.Range(offset, 500), .. Enumerable.Range(offset + 1_000, 300)],
            };
            int[] values = [.. new[] { 0, 1, 2 + offset }.SelectMany(chunk => inChunk.Select(v => chunk * 65536 + v))];
            var bitmap = new RoaringBitmap();
            foreach (int v in values)
                bitmap.Add(v);
            if (form == "runs")
                bitmap.OptimiseRuns();
            return (bitmap, values);
        }
    }

    [Fact(DisplayName = "And Not: Returns Difference")]
    public void AndNot_ReturnsDifference()
    {
        var a = new RoaringBitmap();
        var b = new RoaringBitmap();
        for (int i = 0; i < 100; i++) a.Add(i);
        for (int i = 50; i < 150; i++) b.Add(i);

        var result = RoaringBitmap.AndNot(a, b);
        Assert.Equal(50, result.Cardinality);
        for (int i = 0; i < 50; i++)
            Assert.True(result.Contains(i));
        Assert.False(result.Contains(50));
    }

    [Fact(DisplayName = "Xor: Returns Symmetric Difference")]
    public void Xor_ReturnsSymmetricDifference()
    {
        var a = new RoaringBitmap();
        var b = new RoaringBitmap();
        for (int i = 0; i < 100; i++) a.Add(i);
        for (int i = 50; i < 150; i++) b.Add(i);

        var result = RoaringBitmap.Xor(a, b);
        Assert.Equal(100, result.Cardinality);
        for (int i = 0; i < 50; i++)
            Assert.True(result.Contains(i));
        for (int i = 100; i < 150; i++)
            Assert.True(result.Contains(i));
        for (int i = 50; i < 100; i++)
            Assert.False(result.Contains(i));
    }

    [Fact(DisplayName = "And: Commutativity")]
    public void And_Commutativity()
    {
        var rng = new Random(123);
        var a = Enumerable.Range(0, 500).Select(_ => rng.Next(0, 3000)).ToHashSet();
        var b = Enumerable.Range(0, 500).Select(_ => rng.Next(0, 3000)).ToHashSet();
        int[] expected = [.. a.Intersect(b).Order()];
        Assert.NotEmpty(expected);

        Assert.Equal(expected, Members(RoaringBitmap.And(Bitmap(a), Bitmap(b))));
        Assert.Equal(expected, Members(RoaringBitmap.And(Bitmap(b), Bitmap(a))));

        static RoaringBitmap Bitmap(IEnumerable<int> values)
        {
            var bitmap = new RoaringBitmap();
            foreach (int value in values) bitmap.Add(value);
            return bitmap;
        }
    }

    [Fact(DisplayName = "Or: With Empty Returns Original")]
    public void Or_WithEmpty_ReturnsOriginal()
    {
        int[] expected = [.. Enumerable.Range(0, 100).Select(static i => i * 3)];
        var a = new RoaringBitmap();
        foreach (int value in expected) a.Add(value);

        Assert.Equal(expected, Members(RoaringBitmap.Or(a, new RoaringBitmap())));
        Assert.Equal(expected, Members(RoaringBitmap.Or(new RoaringBitmap(), a)));
    }

    [Fact(DisplayName = "And: With Empty Returns Empty")]
    public void And_WithEmpty_ReturnsEmpty()
    {
        var a = new RoaringBitmap();
        a.AddRange(0, 100);

        AssertHolds(RoaringBitmap.And(a, new RoaringBitmap()));
        AssertHolds(RoaringBitmap.And(new RoaringBitmap(), a));
    }

    [Fact(DisplayName = "Set Ops: Cross Chunk")]
    public void SetOps_CrossChunk()
    {
        var a = new RoaringBitmap();
        var b = new RoaringBitmap();
        a.AddRange(0, 100);
        a.AddRange(65536, 65636);
        b.AddRange(50, 150);
        b.AddRange(131072, 131172);

        AssertHolds(RoaringBitmap.And(a, b), [.. Enumerable.Range(50, 50)]);
        AssertHolds(RoaringBitmap.Or(a, b), [.. Enumerable.Range(0, 150), .. Enumerable.Range(65536, 100), .. Enumerable.Range(131072, 100)]);
    }

    [Theory(DisplayName = "Serialise: Every form of chunk round-trips")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Serialise_RoundTrips(byte form)
    {
        int[] values = form switch
        {
            0 => [.. Enumerable.Range(0, 100).Select(static i => i * 7)],
            1 => [.. Enumerable.Range(0, 5_000).Select(static i => i * 3)],
            _ => [.. Enumerable.Range(1_000, 1_000)],
        };
        var rb = new RoaringBitmap();
        foreach (int v in values)
            rb.Add(v);
        if (form == 2)
            rb.OptimiseRuns();
        AssertForm(rb, form, form switch { 0 => 2 + 2 * 100, 1 => 8192, _ => 2 + 4 });

        var path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), $"roaring_test_{Guid.NewGuid():N}.bin");
        try
        {
            rb.Serialise(path);
            var loaded = RoaringBitmap.Deserialise(path);

            AssertHolds(loaded, values);
            AssertForm(loaded, form, form switch { 0 => 2 + 2 * 100, 1 => 8192, _ => 2 + 4 });
        }
        finally { File.Delete(path); }
    }

    [Fact(DisplayName = "Serialise: Round-trip Multiple Chunks")]
    public void Serialise_RoundTrip_MultipleChunks()
    {
        var rb = new RoaringBitmap();
        // Spread across multiple 64K chunks
        rb.Add(0);
        rb.Add(65536);
        rb.Add(131072);
        rb.Add(200000);

        var path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), $"roaring_test_{Guid.NewGuid():N}.bin");
        try
        {
            rb.Serialise(path);
            var loaded = RoaringBitmap.Deserialise(path);

            Assert.Equal(4, loaded.Cardinality);
            Assert.True(loaded.Contains(0));
            Assert.True(loaded.Contains(65536));
            Assert.True(loaded.Contains(131072));
            Assert.True(loaded.Contains(200000));
        }
        finally { File.Delete(path); }
    }

    [Fact(DisplayName = "Serialise: Empty Round Trips")]
    public void Serialise_Empty_RoundTrips()
    {
        var rb = new RoaringBitmap();

        var path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), $"roaring_test_{Guid.NewGuid():N}.bin");
        try
        {
            rb.Serialise(path);
            byte[] written = File.ReadAllBytes(path);
            var loaded = RoaringBitmap.Deserialise(path);
            Assert.Equal(0, loaded.Cardinality);
            Assert.True(loaded.IsEmpty);

            // An empty bitmap still has a body, so a file cut short is not one.
            File.WriteAllBytes(path, written[..^1]);
            Assert.Throws<InvalidDataException>(() => RoaringBitmap.Deserialise(path));
        }
        finally { File.Delete(path); }
    }

    [Fact(DisplayName = "Deserialise: Rejects Corrupt CRC")]
    public void Deserialise_RejectsCorruptCrc()
    {
        var rb = new RoaringBitmap();
        for (int i = 0; i < 100; i++) rb.Add(i * 3);

        var path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), $"roaring_test_{Guid.NewGuid():N}.bin");
        try
        {
            rb.Serialise(path);
            // The last value, 297, becomes 299. Only the checksum can tell.
            byte[] bytes = File.ReadAllBytes(path);
            int last = bytes.Length - 4 - 2;
            Assert.Equal(297, BitConverter.ToUInt16(bytes, last));
            bytes[last] ^= 2;
            File.WriteAllBytes(path, bytes);

            Assert.Throws<InvalidDataException>(() => RoaringBitmap.Deserialise(path));
        }
        finally { File.Delete(path); }
    }

    [Fact(DisplayName = "Deserialise: Rejects Truncated File")]
    public void Deserialise_RejectsTruncatedFile()
    {
        var rb = new RoaringBitmap();
        for (int i = 0; i < 100; i++) rb.Add(i * 3);

        var path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), $"roaring_test_{Guid.NewGuid():N}.bin");
        try
        {
            rb.Serialise(path);
            var bytes = File.ReadAllBytes(path);
            // Drop the trailing CRC and last few payload bytes.
            File.WriteAllBytes(path, bytes.AsSpan(0, bytes.Length - 8).ToArray());

            Assert.Throws<InvalidDataException>(() => RoaringBitmap.Deserialise(path));
        }
        finally { File.Delete(path); }
    }

    [Fact(DisplayName = "Deserialise: Rejects damage to any length, value or checksum byte")]
    public void Deserialise_RejectsDamage()
    {
        var bitmap = new RoaringBitmap();
        bitmap.Add(5);
        bitmap.Add(70_000);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            bitmap.Serialise(writer);
        byte[] bytes = stream.ToArray();
        Assert.Equal([5, 70_000], Members(Read(bytes)));

        // The first byte is the version. The file that holds the bitmap has its own version and checksum.
        for (int i = 1; i < bytes.Length; i++)
        {
            byte[] damaged = [.. bytes];
            damaged[i] ^= 0x01;
            Assert.Throws<InvalidDataException>(() => Read(damaged));
        }

        static RoaringBitmap Read(byte[] source)
        {
            using var reader = new BinaryReader(new MemoryStream(source));
            return RoaringBitmap.Deserialise(reader);
        }
    }

    private static List<int> Members(RoaringBitmap bitmap)
    {
        var members = new List<int>();
        foreach (int value in bitmap)
            members.Add(value);
        return members;
    }
}
