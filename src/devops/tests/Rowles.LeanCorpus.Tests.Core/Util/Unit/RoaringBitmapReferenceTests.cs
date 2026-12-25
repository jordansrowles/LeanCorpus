using Rowles.LeanCorpus.Util;

namespace Rowles.LeanCorpus.Tests.Core.Util;

/// <summary>
/// Random bitmaps compared with a plain sorted set after every operation. They mix the three ways a block of 65,536 ids
/// is kept (list, bits and runs), and the points where one turns into another.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Util)]
[Scope(TestScope.Mutation)]
public sealed class RoaringBitmapReferenceTests
{
    private const int Block = 65_536;

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 12)];

    [Theory(DisplayName = "Roaring Bitmap: Random operations match a sorted set")]
    [MemberData(nameof(Seeds))]
    public void RandomOperations_MatchASortedSet(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        var bitmap = new RoaringBitmap();
        var expected = new SortedSet<int>();
        for (int step = 0; step < 60; step++)
        {
            int block = random.Next(4) * Block * (random.Next(8) == 0 ? 1_000 : 1);
            int start = block + random.Next(Block);
            switch (random.Next(6))
            {
                case 0:
                    int end = start + random.Next(1, 6_000);
                    bitmap.AddRange(start, end);
                    expected.UnionWith(Enumerable.Range(start, end - start));
                    break;
                case 1:
                    bitmap.OptimiseRuns();
                    break;
                case 2:
                    // Remove most of a block, so its container shrinks or disappears.
                    foreach (int id in expected.GetViewBetween(block, block + Block - 1).Where(_ => random.Next(10) != 0).ToArray())
                    {
                        Assert.True(bitmap.Remove(id));
                        expected.Remove(id);
                    }
                    break;
                case 3:
                    for (int i = 0; i < 50; i++)
                    {
                        int id = block + random.Next(Block);
                        Assert.Equal(expected.Remove(id), bitmap.Remove(id));
                    }
                    break;
                default:
                    for (int i = random.Next(1, 3_000); i > 0; i--)
                    {
                        int id = block + random.Next(Block);
                        bitmap.Add(id);
                        expected.Add(id);
                    }
                    break;
            }
            AssertSame(expected, bitmap, $"seed {seed}, step {step}");
        }
    }

    [Theory(DisplayName = "Roaring Bitmap: Set operations match sorted sets and leave their inputs alone")]
    [MemberData(nameof(Seeds))]
    public void SetOperations_MatchSortedSets(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        for (int round = 0; round < 12; round++)
        {
            var (a, first) = RandomBitmap(random);
            var (b, second) = RandomBitmap(random);
            string where = $"seed {seed}, round {round}";
            var results = new (string Name, RoaringBitmap Bitmap, IEnumerable<int> Expected)[]
            {
                ("and", RoaringBitmap.And(a, b), first.Intersect(second)),
                ("or", RoaringBitmap.Or(a, b), first.Union(second)),
                ("and not", RoaringBitmap.AndNot(a, b), first.Except(second)),
                ("xor", RoaringBitmap.Xor(a, b), first.Except(second).Union(second.Except(first))),
            };
            foreach (var (name, bitmap, values) in results)
            {
                var expected = new SortedSet<int>(values);
                AssertSame(expected, bitmap, $"{where}, {name}");
                // A result must be its own copy, and must be as usable as any other bitmap.
                foreach (int id in expected.Take(3).Concat(expected.Reverse().Take(3)).Distinct().ToArray())
                {
                    Assert.True(bitmap.Remove(id));
                    expected.Remove(id);
                }
                for (int block = 0; block < 4; block++)
                {
                    int id = (block * Block) + random.Next(Block);
                    bitmap.Add(id);
                    expected.Add(id);
                }
                AssertSame(expected, bitmap, $"{where}, {name} changed");
                AssertSame(first, a, $"{where}, first input after {name}");
                AssertSame(second, b, $"{where}, second input after {name}");
            }
        }
    }

    [Theory(DisplayName = "Roaring Bitmap: Written bitmaps are read back whole")]
    [MemberData(nameof(Seeds))]
    public void WrittenBitmaps_AreReadBackWhole(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        for (int round = 0; round < 10; round++)
        {
            var (bitmap, expected) = RandomBitmap(random);
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
                bitmap.Serialise(writer);
            stream.Position = 0;
            using var reader = new BinaryReader(stream);
            RoaringBitmap copy = RoaringBitmap.Deserialise(reader);
            AssertSame(expected, copy, $"seed {seed}, round {round}");
            Assert.Equal(stream.Length, stream.Position);
        }
    }

    [Theory(DisplayName = "Roaring Bitmap: Ids at the edge of a block and of the range")]
    [InlineData(0)]
    [InlineData(Block - 1)]
    [InlineData(Block)]
    [InlineData(int.MaxValue)]
    public void EdgeIds_AreKept(int id)
    {
        var bitmap = new RoaringBitmap();
        bitmap.Add(id);
        AssertSame([id], bitmap, "added");
        Assert.False(bitmap.Contains(id ^ 1));
        Assert.True(bitmap.Remove(id));
        Assert.True(bitmap.IsEmpty);
        AssertSame([], bitmap, "removed");
    }

    private static (RoaringBitmap Bitmap, SortedSet<int> Expected) RandomBitmap(Random random)
    {
        var bitmap = new RoaringBitmap();
        var expected = new SortedSet<int>();
        for (int block = 0; block < 4; block++)
        {
            int start = block * Block;
            int kind = random.Next(6);
            // Nothing, a few, about the size where a list becomes bits, many, or ranges.
            int count = kind switch { 0 => 0, 1 => random.Next(1, 20), 2 => random.Next(4_000, 4_500), 3 => random.Next(20_000, 40_000), _ => 0 };
            for (int i = 0; i < count; i++)
            {
                int id = start + random.Next(Block);
                bitmap.Add(id);
                expected.Add(id);
            }
            for (int i = kind >= 4 ? random.Next(1, 8) : 0; i > 0; i--)
            {
                int from = start + random.Next(Block - 5_000);
                int to = from + random.Next(1, 5_000);
                bitmap.AddRange(from, to);
                expected.UnionWith(Enumerable.Range(from, to - from));
            }
        }
        if (random.Next(2) == 0)
            bitmap.OptimiseRuns();
        return (bitmap, expected);
    }

    private static void AssertSame(SortedSet<int> expected, RoaringBitmap actual, string where)
    {
        Assert.True(expected.Count == actual.Cardinality, $"{where}: {actual.Cardinality} ids counted, {expected.Count} expected.");
        var ids = new List<int>(expected.Count);
        using (IEnumerator<int> enumerator = actual.GetEnumerator())
        {
            while (enumerator.MoveNext())
                ids.Add(enumerator.Current);
        }
        Assert.True(expected.SequenceEqual(ids), $"{where}: the ids differ.");
        Assert.Equal(expected.Count == 0, actual.IsEmpty);
        foreach (int id in expected.Take(20))
            Assert.True(actual.Contains(id) && (id == int.MaxValue || actual.Contains(id + 1) == expected.Contains(id + 1)), $"{where}: id {id}");
    }
}
