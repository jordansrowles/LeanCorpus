using System.Text;
using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Codecs.Fst;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>Compares every way to walk a term dictionary with going through a plain list of its terms.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
[Scope(TestScope.Mutation)]
public sealed class DictionaryWalkTests : IDisposable
{
    private const string Field = "body\0";
    private static readonly string[] Parts = ["a", "b", "k", "t", "ing", "é", "日本", "😀", "\n", "ka"];

    private static readonly string[] Patterns =
    [
        "*", "?", "??", "*a", "a*", "*a*", "k?t*", "*ing", "*k*t*", "a*b", "*é*", "*日*k", "*😀", "", "a", "kat", "*zz*",
        // Needs too many states for an automaton, so each term is compared instead.
        "*a????????????", "*k?????????????*",
    ];

    private readonly string _directory = RepositoryTemporaryStorage.NewPath("tests", "walk-");

    public DictionaryWalkTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => TestDirectoryFixture.TryDeleteDirectory(_directory);

    [Theory(DisplayName = "Dictionary walk: Finds the same terms and offsets, in the same order, as looking at every term")]
    [InlineData(1, 1)]
    [InlineData(2, 40)]
    [InlineData(3, 3_000)]
    [InlineData(4, 3_000)]
    public void EveryWalk_AgreesWithAList(int seed, int count)
    {
        using var reader = Create(seed, count, out var terms);
        foreach (string pattern in Patterns)
        {
            Check(pattern, terms, term => WildcardPattern.Matches(term, pattern), reader.GetTermsMatching(Field, pattern));
            Check(pattern, terms, term => WildcardPattern.Matches(term, pattern), Visited(reader, wildcard: pattern));
            Assert.Equal(reader.GetTermsMatching(Field, pattern).Select(static hit => hit.Offset), reader.GetTermOffsetsMatching(Field, pattern));

            Check($"ka + {pattern}", terms, term => term.StartsWith("ka", StringComparison.Ordinal) && WildcardPattern.Matches(term.AsSpan(2), pattern),
                reader.GetTermsMatchingWithPrefix("body", "ka", pattern));
        }

        foreach (string prefix in new[] { "", "a", "ka", "kaka", "é", "日", "none", terms[count / 2].Term })
        {
            Check(prefix, terms, term => term.StartsWith(prefix, StringComparison.Ordinal), reader.GetTermsWithPrefix(Field + prefix));
            Check(prefix, terms, term => term.StartsWith(prefix, StringComparison.Ordinal), Visited(reader, prefix: prefix));
            var regex = new Regex("k.*t|é$");
            Check($"{prefix} and {regex}", terms, term => term.StartsWith(prefix, StringComparison.Ordinal) && regex.IsMatch(term),
                Visited(reader, prefix: prefix, regex: regex));
        }

        foreach (string expression in new[] { "^k.t", "ing$", "^(ka)+$", "[é日]", "^$", "." })
        {
            var regex = new Regex(expression);
            Check(expression, terms, regex.IsMatch, reader.GetTermsMatchingRegex(Field, regex));
        }

        foreach (var (lower, upper) in new (string?, string?)[] { (null, null), ("b", null), (null, "k"), ("a", "ka"), (terms[count / 3].Term, terms[^1].Term), ("k", "a") })
        {
            foreach (bool inclusive in new[] { true, false })
            {
                int least = inclusive ? 0 : 1;
                Check($"{lower} to {upper}, {inclusive}", terms,
                    term => (lower is null || Math.Sign(string.CompareOrdinal(term, lower)) >= least) && (upper is null || Math.Sign(string.CompareOrdinal(upper, term)) >= least),
                    reader.GetTermsInRange(Field, lower, upper, inclusive, inclusive));
            }
        }
    }

    [Theory(DisplayName = "Dictionary walk: A limit on fuzzy terms keeps the closest ones, in dictionary order")]
    [InlineData(5)]
    [InlineData(6)]
    public void FuzzyLimit_KeepsTheClosest(int seed)
    {
        using var reader = Create(seed, 2_000, out _);
        foreach (string word in new[] { "kat", "ainga", "tkab" })
        {
            var all = reader.GetFuzzyMatches(Field, word, 2, int.MaxValue, useCache: false);
            Assert.True(all.Count > 40);
            var closest = all.OrderBy(static match => match.Distance).ThenBy(static match => Encoding.UTF8.GetBytes(match.Term), ByteOrder).ToList();
            foreach (int limit in new[] { 0, 1, 2, 7, 40, all.Count - 1 })
                {
                var kept = closest.Take(limit).ToHashSet();
                Assert.Equal(all.Where(kept.Contains), reader.GetFuzzyMatches(Field, word, 2, limit, useCache: false));
            }
            Assert.Equal(all, reader.GetFuzzyMatches(Field, word, 2, all.Count, useCache: false));
        }
    }

    [Theory(DisplayName = "Dictionary walk: The caller's check runs before each term and can stop the walk")]
    [InlineData("*a*", null)]
    [InlineData("*a????????????", null)]
    [InlineData(null, "")]
    public void Check_CanStopTheWalk(string? wildcard, string? prefix)
    {
        using var reader = Create(7, 3_000, out _);
        int full = Visited(reader, prefix, wildcard).Count;
        Assert.True(full > 0);

        int admitted = 0;
        int checks = 0;
        Assert.Throws<OperationCanceledException>(() => reader.VisitMatchingTerms("body", prefix, wildcard, null, (_, _) => admitted++, () =>
        {
            if (++checks > 5)
                throw new OperationCanceledException();
        }));
        Assert.Equal(6, checks);
        Assert.InRange(admitted, 0, 5);
        Assert.Equal(full, Visited(reader, prefix, wildcard).Count);
    }

    private static List<(string Term, long Offset)> Visited(TermDictionaryReader reader, string? prefix = null, string? wildcard = null, Regex? regex = null)
    {
        var found = new List<(string, long)>();
        reader.VisitMatchingTerms("body", prefix, wildcard, regex, (term, offset) => found.Add((term, offset)));
        return found;
    }

    private static void Check(string what, List<(string Term, long Offset)> terms, Func<string, bool> matches, List<(string Term, long Offset)> found)
        => Assert.Equal(
            (what, string.Join('|', terms.Where(term => matches(term.Term)).Select(static term => $"{Field}{term.Term}={term.Offset}"))),
            (what, string.Join('|', found.Select(static term => $"{term.Term}={term.Offset}"))));

    /// <summary>Writes a dictionary with three fields, and returns the terms of the middle one in dictionary order.</summary>
    private TermDictionaryReader Create(int seed, int count, out List<(string Term, long Offset)> terms)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        var bodies = new HashSet<string>(StringComparer.Ordinal) { "kat" };
        while (bodies.Count < count)
        {
            // Now and then a term that is longer than the buffers of a walk.
            int parts = random.Next(150) == 0 ? random.Next(60, 700) : random.Next(1, 7);
            bodies.Add(string.Concat(Enumerable.Range(0, parts).Select(_ => Parts[random.Next(Parts.Length)])));
        }

        var qualified = bodies.Select(static term => Field + term)
            .Concat(bodies.Take(50).SelectMany(static term => new[] { "bod\0" + term, "bodyx\0" + term }))
            .OrderBy(Encoding.UTF8.GetBytes, ByteOrder).ToList();
        var offsets = qualified.ToDictionary(static term => term, _ => random.Next(4) == 0 ? 0L : random.NextInt64(1L << 40), StringComparer.Ordinal);
        string path = Path.Combine(_directory, $"{seed}.dic");
        TermDictionaryWriter.Write(path, qualified, offsets);
        terms = qualified.Where(static term => term.StartsWith(Field, StringComparison.Ordinal)).Select(term => (term[Field.Length..], offsets[term])).ToList();
        return TermDictionaryReader.Open(path);
    }

    private static readonly Comparer<byte[]> ByteOrder = Comparer<byte[]>.Create(static (left, right) => left.AsSpan().SequenceCompareTo(right));
}
