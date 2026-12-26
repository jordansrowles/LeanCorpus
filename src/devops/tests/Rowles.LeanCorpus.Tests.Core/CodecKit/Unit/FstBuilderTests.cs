using System.Text;
using Rowles.LeanCorpus.Codecs.Fst;

namespace Rowles.LeanCorpus.Tests.Core.Codecs.Fst;

/// <summary>
/// Tests for <see cref="FstBuilder"/>, the minimal acyclic FST builder. What it builds is read back with <see cref="FstReader"/>.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class FstBuilderTests
{
    #region Helpers

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    /// <summary>
    /// Builds an FST from the given (string key, long output) pairs.
    /// Keys are NOT sorted here - caller must supply them in order.
    /// </summary>
    private static (byte[] Data, int Count) BuildFst(params (string Key, long Output)[] entries)
    {
        var builder = new FstBuilder();
        foreach (var (key, output) in entries)
            builder.Add(Utf8(key), output);
        var data = builder.Finish();
        return (data, builder.Count);
    }

    /// <summary>Checks that an FST holds these entries, in this order, and nothing else.</summary>
    private static void AssertHolds(byte[] data, params (byte[] Key, long Output)[] entries)
    {
        var reader = FstReader.Open(data);
        Assert.Equal(entries.Length, reader.Count);
        Assert.Equal(
            entries.Select(static entry => (Convert.ToHexString(entry.Key), entry.Output)),
            reader.EnumerateAll().Select(static entry => (Convert.ToHexString(entry.Key), entry.Output)));
        foreach (var (key, output) in entries)
        {
            Assert.True(reader.TryGetOutput(key, out long found), $"Key {Convert.ToHexString(key)} is missing.");
            Assert.Equal(output, found);
        }

        var known = entries.Select(static entry => Convert.ToHexString(entry.Key)).ToHashSet();
        foreach (byte[] near in entries.SelectMany(static entry => new byte[][] { [.. entry.Key, 0x00], [.. entry.Key, 0xFF], entry.Key[..^Math.Min(1, entry.Key.Length)] }))
            Assert.Equal(known.Contains(Convert.ToHexString(near)), reader.TryGetOutput(near, out _));
    }

    private static void AssertHolds(byte[] data, IEnumerable<(string Key, long Output)> entries)
        => AssertHolds(data, [.. entries.Select(static entry => (Utf8(entry.Key), entry.Output))]);

    #endregion

    #region Tests

    /// <summary>
    /// Verifies the Build: Empty FST Produces Valid Output scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Empty FST Produces Valid Output")]
    public void Build_EmptyFST_ProducesValidOutput()
    {
        var builder = new FstBuilder();
        var data = builder.Finish();

        Assert.Equal(0, builder.Count);
        Assert.Equal("FST1"u8.ToArray(), data[..4]);
        Assert.True(FstReader.Open(data).IsEmpty);
        AssertHolds(data, Array.Empty<(byte[], long)>());
        Assert.False(FstReader.Open(data).TryGetOutput([], out _));
    }

    /// <summary>
    /// Verifies the Build: Single Key Round Trips scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Single Key Round Trips")]
    public void Build_SingleKey_RoundTrips()
    {
        var (data, count) = BuildFst(("hello", 42L));

        Assert.Equal(1, count);
        AssertHolds(data, [("hello", 42L)]);
    }

    /// <summary>
    /// Verifies the Build: Multiple Keys Count Is Correct scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Multiple Keys Count Is Correct")]
    public void Build_MultipleKeys_CountIsCorrect()
    {
        var builder = new FstBuilder();
        var keys = new[] { "alpha", "beta", "charlie", "delta", "echo",
                           "foxtrot", "golf", "hotel", "india", "juliet" };

        for (int i = 0; i < keys.Length; i++)
            builder.Add(Utf8(keys[i]), i * 100L);

        var data = builder.Finish();

        Assert.Equal(10, builder.Count);
        Assert.NotNull(data);
    }

    /// <summary>
    /// Verifies the Build: Unsorted Keys Throws scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Unsorted Keys Throws")]
    public void Build_UnsortedKeys_Throws()
    {
        var builder = new FstBuilder();
        builder.Add(Utf8("b"), 1L);

        var ex = Assert.Throws<ArgumentException>(() => builder.Add(Utf8("a"), 2L));
        Assert.Contains("sorted order", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Verifies the Build: Duplicate Keys Throws scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Duplicate Keys Throws")]
    public void Build_DuplicateKeys_Throws()
    {
        var builder = new FstBuilder();
        builder.Add(Utf8("same"), 1L);

        var ex = Assert.Throws<ArgumentException>(() => builder.Add(Utf8("same"), 2L));
        Assert.Contains("Duplicate", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Verifies the Build: Output Distribution No Data Loss scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Output Distribution No Data Loss")]
    public void Build_OutputDistribution_NoDataLoss()
    {
        // The shared arcs take the smaller output, and the rest has to go to the right key.
        var (data, _) = BuildFst(("abc", 100L), ("abd", 200L));

        AssertHolds(data, [("abc", 100L), ("abd", 200L)]);
    }

    /// <summary>
    /// Verifies the Build: Suffix Sharing Compresses Output scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Suffix Sharing Compresses Output")]
    public void Build_SuffixSharing_CompressesOutput()
    {
        // The keys differ in their first three bytes and then all end in the same 60.
        string suffix = string.Concat(Enumerable.Repeat("wolverhampton", 5))[..60];
        (string Key, long Output)[] entries = [.. Enumerable.Range(0, 100).Select(i => ($"{i:D3}{suffix}", (long)i * 10))];

        var (data, _) = BuildFst(entries);

        // Without sharing, the suffixes alone take at least two bytes for each of 6,000 arcs.
        Assert.InRange(data.Length, 1, 1_500);
        AssertHolds(data, entries);
    }

    /// <summary>
    /// Verifies the Build: Large Scale 10 K Terms scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Large Scale 10 K Terms")]
    public void Build_LargeScale_10KTerms()
    {
        (string Key, long Output)[] entries = [.. Enumerable.Range(0, 10_000).Select(static i => ($"term_{i:D6}", (long)i * 8))];

        var (data, count) = BuildFst(entries);

        Assert.Equal(10_000, count);
        Assert.InRange(data.Length, 1, entries.Sum(static entry => entry.Key.Length) - 1);
        AssertHolds(data, entries);
    }

    /// <summary>
    /// Verifies the Build: Single Byte Keys scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Single Byte Keys")]
    public void Build_SingleByteKeys()
    {
        (byte[] Key, long Output)[] entries = [.. Enumerable.Range(0, 256).Select(static i => (new[] { (byte)i }, 10L * i))];
        var builder = new FstBuilder();
        foreach (var (key, output) in entries)
            builder.Add(key, output);

        AssertHolds(builder.Finish(), entries);
    }

    /// <summary>
    /// Verifies the Build: Empty Key scenario.
    /// </summary>
    [Theory(DisplayName = "Build: Empty Key")]
    [InlineData(99L)]
    [InlineData(0L)]
    public void Build_EmptyKey(long output)
    {
        // An empty byte sequence is a valid key. It makes the root itself final.
        var builder = new FstBuilder();
        builder.Add([], output);
        AssertHolds(builder.Finish(), ([], output));

        builder = new FstBuilder();
        builder.Add([], output);
        builder.Add("a"u8, 7L);
        AssertHolds(builder.Finish(), ([], output), ("a"u8.ToArray(), 7L));
    }

    /// <summary>
    /// Verifies the Build: Long Keys scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Long Keys")]
    public void Build_LongKeys()
    {
        (string Key, long Output)[] entries = [(new string('a', 300), 1L), (new string('a', 299) + "b", 5L), (new string('b', 300), 2L)];

        var (data, _) = BuildFst(entries);

        AssertHolds(data, entries);
    }

    /// <summary>
    /// Verifies the Build: Binary Keys scenario.
    /// </summary>
    [Theory(DisplayName = "Build: Binary Keys")]
    [InlineData(1, 2, 3, 4, 5, 6)]
    [InlineData(6, 5, 4, 3, 2, 1)]
    [InlineData(0, 0, 0, 0, 0, 0)]
    [InlineData(5, 5, 5, 5, 5, 5)]
    public void Build_BinaryKeys(long a, long b, long c, long d, long e, long f)
    {
        // 0x00 and 0xFF also stand for things of their own in the format.
        (byte[] Key, long Output)[] entries =
            [([0x00], a), ([0x00, 0xFF], b), ([0x01], c), ([0xFF], d), ([0xFF, 0x00], e), ([0xFF, 0xFF], f)];
        var builder = new FstBuilder();
        foreach (var (key, output) in entries)
            builder.Add(key, output);

        AssertHolds(builder.Finish(), entries);
    }

    #endregion

    #region Additional edge-case tests

    /// <summary>
    /// Verifies the Build: Cannot Add After Finish scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Cannot Add After Finish")]
    public void Build_CannotAddAfterFinish()
    {
        var builder = new FstBuilder();
        builder.Add(Utf8("a"), 1L);
        _ = builder.Finish();

        Assert.Throws<InvalidOperationException>(() =>
            builder.Add(Utf8("b"), 2L));
    }

    /// <summary>
    /// Verifies the Build: Cannot Finish Twice scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Cannot Finish Twice")]
    public void Build_CannotFinishTwice()
    {
        var builder = new FstBuilder();
        _ = builder.Finish();

        Assert.Throws<InvalidOperationException>(() => builder.Finish());
    }

    /// <summary>
    /// Verifies the Build: Shared Prefixes Compresses Output scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Shared Prefixes Compresses Output")]
    public void Build_SharedPrefixes_CompressesOutput()
    {
        // Different endings, so only the prefix can be shared.
        (string Key, long Output)[] entries = [.. Enumerable.Range(0, 26).Select(static i => (new string('p', 200) + (char)('a' + i), (long)i))];

        var (data, _) = BuildFst(entries);

        // Without sharing, the prefixes take 5,200 arcs.
        Assert.InRange(data.Length, 1, 1_200);
        AssertHolds(data, entries);
    }

    /// <summary>
    /// Verifies the Build: Zero Outputs Succeeds scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Zero Outputs Succeeds")]
    public void Build_ZeroOutputs_Succeeds()
    {
        (string Key, long Output)[] entries = [("alpha", 0L), ("beta", 0L), ("betamax", 0L), ("gamma", 0L)];

        var (data, _) = BuildFst(entries);

        AssertHolds(data, entries);
    }

    /// <summary>
    /// Verifies the Build: Large Output Values Succeeds scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Large Output Values Succeeds")]
    public void Build_LargeOutputValues_Succeeds()
    {
        (string Key, long Output)[] entries = [("key", long.MaxValue), ("key1", long.MaxValue / 2), ("key2", long.MaxValue), ("key3", 0L)];

        var (data, _) = BuildFst(entries);

        AssertHolds(data, entries);
    }

    /// <summary>
    /// Verifies the Build: Header Contains Magic scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Header Contains Magic")]
    public void Build_HeaderContainsMagic()
    {
        var (data, _) = BuildFst(("hello", 1L));

        // First 4 bytes must be "FST1"
        Assert.Equal("FST1", Encoding.ASCII.GetString(data, 0, 4));
    }

    /// <summary>
    /// Verifies the Build: Monotonically Increasing Outputs Succeeds scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Monotonically Increasing Outputs Succeeds")]
    public void Build_MonotonicallyIncreasingOutputs_Succeeds()
    {
        // As offsets in a postings file grow.
        string[] terms = ["apple", "apricot", "banana", "band", "bandana", "cherry", "date", "elderberry", "fig", "kiwi"];
        (string Key, long Output)[] entries = [.. terms.Select(static (term, i) => (term, 128L * i))];

        var (data, _) = BuildFst(entries);

        AssertHolds(data, entries);
    }

    /// <summary>
    /// Verifies the Build: VarInt Round Trips scenario.
    /// </summary>
    [Fact(DisplayName = "Build: VarInt Round Trips")]
    public void Build_VarInt_RoundTrips()
    {
        long[] values = [0, 1, 127, 128, 255, 256, 16383, 16384, int.MaxValue, long.MaxValue / 2, long.MaxValue, -1];
        foreach (long value in values)
        {
            using var expected = new MemoryStream();
            using (var writer = new BinaryWriter(expected, Encoding.UTF8, leaveOpen: true))
                writer.Write7BitEncodedInt64(value);

            var buffer = new byte[20];
            int written = FstBuilder.WriteVarInt(buffer, 0, value);
            Assert.Equal(expected.ToArray(), buffer[..written]);

            int offset = 0;
            Assert.Equal(value, FstBuilder.ReadVarInt(buffer.AsSpan(), ref offset));
            Assert.Equal(written, offset);
        }
    }

    /// <summary>
    /// Verifies the Build: Small Initial Capacity Grows Correctly scenario.
    /// </summary>
    [Fact(DisplayName = "Build: Small Initial Capacity Grows Correctly")]
    public void Build_SmallInitialCapacity_GrowsCorrectly()
    {
        (string Key, long Output)[] entries = [.. Enumerable.Range(0, 100).Select(static i => ($"key_{i:D4}", (long)i))];
        var builder = new FstBuilder(initialCapacity: 16);
        foreach (var (key, output) in entries)
            builder.Add(Utf8(key), output);

        AssertHolds(builder.Finish(), entries);
    }

    #endregion

    #region More keys and outputs

    [Fact(DisplayName = "Build: VarInt Byte Boundaries Round Trip")]
    public void Build_VarIntByteBoundaries_RoundTrip()
    {
        // Outputs at each VarInt byte boundary — verify round-trip through FstReader.
        var entries = new (string, long)[]
        {
            ("a", 0),
            ("b", 1),
            ("c", 127),                    // 1-byte max
            ("d", 128),                    // 2-byte min
            ("e", 16383),                  // 2-byte max
            ("f", 16384),                  // 3-byte min
            ("g", 2097151),                // 3-byte max
            ("h", 2097152),                // 4-byte min
            ("i", 268435455),              // 4-byte max
            ("j", 268435456),              // 5-byte min
            ("k", 34359738367),            // 5-byte max
            ("l", 34359738368),            // 6-byte min
            ("m", 4398046511103L),         // 6-byte max
            ("n", 4398046511104L),         // 7-byte min
            ("o", 562949953421311L),       // 7-byte max
            ("p", 562949953421312L),       // 8-byte min
            ("q", 72057594037927935L),     // 8-byte max
            ("r", 72057594037927936L),     // 9-byte min
            ("s", 9223372036854775807L),   // 9-byte max (long.MaxValue / 2)
            ("t", long.MaxValue),
        };
        Array.Sort(entries, (a, b) => StringComparer.Ordinal.Compare(a.Item1, b.Item1));

        var builder = new FstBuilder();
        foreach (var (key, output) in entries)
            builder.Add(Utf8(key), output);
        var data = builder.Finish();
        Assert.Equal(entries.Length, builder.Count);

        var reader = FstReader.Open(data);
        foreach (var (key, expected) in entries)
        {
            Assert.True(reader.TryGetOutput(Utf8(key), out long got),
                $"missing key '{key}' with expected {expected}");
            Assert.Equal(expected, got);
        }
    }

    [Fact(DisplayName = "Build: Complex Output Distribution Preserves Outputs")]
    public void Build_ComplexOutputDistribution_PreservesOutputs()
    {
        // "a" → 10, "ab" → 15, "abc" → 20, "abd" → 25
        // The output distribution algorithm must preserve each key's final output sum.
        var entries = new (string, long)[]
        {
            ("a", 10),
            ("ab", 15),
            ("abc", 20),
            ("abd", 25),
        };
        var builder = new FstBuilder();
        foreach (var (key, output) in entries)
            builder.Add(Utf8(key), output);
        var data = builder.Finish();
        Assert.Equal(entries.Length, builder.Count);

        var reader = FstReader.Open(data);
        foreach (var (key, expected) in entries)
        {
            Assert.True(reader.TryGetOutput(Utf8(key), out long got),
                $"missing key '{key}'");
            Assert.Equal(expected, got);
        }
    }

    [Fact(DisplayName = "Build: Frontier Capacity Growth Handles Many Long Keys")]
    public void Build_FrontierCapacityGrowth_HandlesManyLongKeys()
    {
        // 100 keys that are all ~10KB long — well beyond initial frontier capacity of 64.
        var keys = new List<string>();
        var rng = new Random(42);
        for (int i = 0; i < 100; i++)
        {
            var sb = new StringBuilder();
            sb.Append($"key_{i:D4}_");
            while (sb.Length < 10_000)
                sb.Append((char)('a' + rng.Next(26)));
            keys.Add(sb.ToString());
        }
        keys.Sort(StringComparer.Ordinal);

        var builder = new FstBuilder();
        for (int i = 0; i < keys.Count; i++)
            builder.Add(Utf8(keys[i]), i * 10L);
        var data = builder.Finish();
        Assert.Equal(keys.Count, builder.Count);
        Assert.NotNull(data);
        Assert.True(data.Length > 4);

        // Verify round-trip through reader
        var reader = FstReader.Open(data);
        for (int i = 0; i < keys.Count; i++)
        {
            Assert.True(reader.TryGetOutput(Utf8(keys[i]), out long got),
                $"missing key index {i}");
            Assert.Equal(i * 10L, got);
        }
    }

    [Theory(DisplayName = "FstBuilder: Initial Capacity Does Not Change The Encoded FST")]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(4 * 1024)]
    [InlineData(1024 * 1024)]
    public void InitialCapacity_DoesNotChangeEncodedFst(int initialCapacity)
    {
        var keys = Enumerable.Range(0, 3_000)
            .Select(i => $"term-{i * 7919 % 100_003:D6}-{new string((char)('a' + i % 26), 1 + i % 9)}")
            .Distinct(StringComparer.Ordinal)
            .Select(Utf8)
            .OrderBy(key => key, ByteArrayComparer.Instance)
            .ToArray();

        var reference = new FstBuilder();
        var sized = new FstBuilder(initialCapacity);
        for (int i = 0; i < keys.Length; i++)
        {
            reference.Add(keys[i], i * 31L);
            sized.Add(keys[i], i * 31L);
        }

        Assert.Equal(reference.Finish(), sized.Finish());
    }

    [Theory(DisplayName = "FstBuilder: Flush Capacity Estimate Is Bounded")]
    [InlineData(0, 4 * 1024)]
    [InlineData(10, 4 * 1024)]
    [InlineData(1_000, 64_000)]
    [InlineData(16_384, 1024 * 1024)]
    [InlineData(int.MaxValue, 1024 * 1024)]
    public void FlushCapacityEstimate_IsBounded(int termCount, int expected)
        => Assert.Equal(expected, Rowles.LeanCorpus.Index.Indexer.SegmentFlusher.EstimateFstCapacity(termCount));

    [Theory(DisplayName = "Build: Non-Increasing Outputs With A Shared Prefix Round Trip")]
    [InlineData("ab", 100L, "ac", 5L)]       // sibling keys, second output smaller
    [InlineData("ab", 100L, "ac", 0L)]       // second output zero
    [InlineData("abc", 500L, "abd", 7L)]     // deeper shared prefix
    [InlineData("a", 90L, "ab", 10L)]        // key that extends the previous key
    public void Build_NonIncreasingOutputsWithSharedPrefix_RoundTrip(string first, long firstOutput, string second, long secondOutput)
    {
        var (data, count) = BuildFst((first, firstOutput), (second, secondOutput));
        Assert.Equal(2, count);

        var reader = FstReader.Open(data);
        Assert.True(reader.TryGetOutput(Utf8(first), out long gotFirst));
        Assert.Equal(firstOutput, gotFirst);
        Assert.True(reader.TryGetOutput(Utf8(second), out long gotSecond));
        Assert.Equal(secondOutput, gotSecond);
    }

    [Fact(DisplayName = "Build: Supplementary Key After Full-Width Key With Smaller Output Round Trips")]
    public void Build_UtfEightOrderedKeysWithDecreasingOutputs_RoundTrip()
    {
        // UTF-8 byte order puts U+FF58 (EF BD 98) before U+1D465 (F0 9D 91 A5), and the two keys have
        // no common prefix, so also add keys that do share one. Outputs only ever go down.
        var entries = new (string Key, long Output)[]
        {
            ("x\uFF58", 4_000),
            ("x\U0001D465", 900),
            ("x\U0001F600", 30),
        };
        Array.Sort(entries, (a, b) => ByteArrayComparer.Instance.Compare(Utf8(a.Key), Utf8(b.Key)));

        var (data, count) = BuildFst(entries);
        Assert.Equal(entries.Length, count);

        var reader = FstReader.Open(data);
        foreach (var (key, expected) in entries)
        {
            Assert.True(reader.TryGetOutput(Utf8(key), out long got), $"missing key '{key}'");
            Assert.Equal(expected, got);
        }
    }

    [Fact(DisplayName = "Build: Random Non-Monotonic Outputs Round Trip")]
    public void Build_RandomNonMonotonicOutputs_RoundTrip()
    {
        var random = new Random(20261129); // NOSONAR: deterministic test data, not security-sensitive.
        for (int round = 0; round < 200; round++)
        {
            var keys = new SortedSet<byte[]>(ByteArrayComparer.Instance);
            int target = random.Next(2, 60);
            while (keys.Count < target)
            {
                var key = new byte[random.Next(1, 6)];
                for (int i = 0; i < key.Length; i++)
                    key[i] = (byte)('a' + random.Next(3)); // small alphabet forces shared prefixes
                keys.Add(key);
            }

            var expected = keys.Select(k => (Key: k, Output: (long)random.Next(0, 100_000))).ToArray();
            var builder = new FstBuilder();
            foreach (var (key, output) in expected)
                builder.Add(key, output);

            var reader = FstReader.Open(builder.Finish());
            foreach (var (key, output) in expected)
            {
                Assert.True(reader.TryGetOutput(key, out long got), $"round {round}: missing key {Convert.ToHexString(key)}");
                Assert.Equal(output, got);
            }
        }
    }

    private sealed class ByteArrayComparer : IComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();

        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y.AsSpan());
    }

    [Fact(DisplayName = "Dictionary: Growing stops at the longest array instead of overflowing")]
    public void LargerLength_StopsAtTheLongestArray()
    {
        Assert.Equal(8, FstBuilder.LargerLength(4, 5));
        Assert.Equal(Array.MaxLength, FstBuilder.LargerLength(1 << 30, (1L << 30) + 1));
        Assert.Throws<NotSupportedException>(() => FstBuilder.LargerLength(1 << 30, (long)Array.MaxLength + 1));
    }

    #endregion
}
