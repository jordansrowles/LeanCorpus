using System.Text;
using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>The table that numbers the terms of a buffer, compared with a dictionary.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class BytesRefHashTests
{
    /// <summary>Pairs of words with the same 32-bit hash.</summary>
    private static readonly (string First, string Second)[] s_sameHash =
        [("costarring", "liquid"), ("declinate", "macallums"), ("altarage", "zinke")];

    [Fact(DisplayName = "Term Table: Terms with the same hash stay apart")]
    public void TermsWithTheSameHash_StayApart()
    {
        var table = new BytesRefHash();
        foreach (var (first, second) in s_sameHash)
        {
            int a = table.Add(Bytes(first));
            int b = table.Add(Bytes(second));
            Assert.Equal(table.GetHashCode(a), table.GetHashCode(b));
            Assert.NotEqual(a, b);
            Assert.Equal((first, second), (table.GetTermString(a), table.GetTermString(b)));
            Assert.Equal((-(a + 1), -(b + 1)), (table.Add(Bytes(first)), table.Add(Bytes(second))));
            Assert.Equal((a, b), (table.Find(Bytes(first)), table.Find(Bytes(second))));
        }
        table.Dispose();
    }

    [Theory(DisplayName = "Term Table: Random terms are numbered as in a dictionary")]
    [InlineData(1, 1)]
    [InlineData(2, 16)]
    [InlineData(3, 4_096)]
    public void RandomTerms_AreNumberedAsInADictionary(int seed, int capacity)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        var table = new BytesRefHash(capacity);
        // The second round reuses the cleared table.
        for (int round = 0; round < 2; round++)
        {
            var expected = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < 30_000; i++)
            {
                string term = random.Next(20) switch
                {
                    0 => "",
                    1 => new string('x', random.Next(3_000)),
                    2 => $"\u4e2d{random.Next(500)}",
                    _ => random.Next(12_000).ToString(System.Globalization.CultureInfo.InvariantCulture),
                };
                int id = table.Add(Bytes(term));
                if (expected.TryAdd(term, expected.Count))
                    Assert.Equal(expected.Count - 1, id);
                else
                    Assert.Equal(-(expected[term] + 1), id);
            }

            Assert.Equal(expected.Count, table.Count);
            foreach (var (term, id) in expected)
            {
                Assert.Equal(id, table.Find(Bytes(term)));
                Assert.True(table.GetTerm(id).SequenceEqual(Bytes(term)));
            }
            Assert.Equal(-1, table.Find(Bytes("absent")));
            for (int i = 0; i < 1_000; i++)
            {
                int a = random.Next(table.Count);
                int b = random.Next(table.Count);
                Assert.Equal(Math.Sign(table.GetTerm(a).SequenceCompareTo(table.GetTerm(b))), Math.Sign(table.CompareTerms(a, b)));
            }
            Assert.Throws<ArgumentOutOfRangeException>(() => table.GetTermString(expected.Count));
            table.Clear();
            Assert.Equal(0, table.Count);
            Assert.Equal(-1, table.Find(Bytes("1")));
        }
        table.Dispose();
        Assert.Throws<ObjectDisposedException>(() => table.Add(Bytes("1")));
    }

    [Theory(DisplayName = "BytesRefHash: The buffer doubles until it is as large as an array can be")]
    [InlineData(1_024, 1_025, 2_048)]
    [InlineData(1_024, 5_000, 5_000)]
    [InlineData(1 << 30, (1 << 30) + 8, 0x7FFFFFC7)]
    [InlineData(0x7FFFFFC7, 0x7FFFFFC7, 0x7FFFFFC7)]
    public void GrownCapacity_Doubles(int capacity, int required, int expected)
        => Assert.Equal(expected, BytesRefHash.GrownCapacity(capacity, required));

    private static byte[] Bytes(string term) => Encoding.UTF8.GetBytes(term);
}
