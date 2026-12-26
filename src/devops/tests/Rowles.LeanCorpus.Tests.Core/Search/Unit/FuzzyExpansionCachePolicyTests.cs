using System.Reflection;
using System.Collections.Concurrent;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class FuzzyExpansionCachePolicyTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public FuzzyExpansionCachePolicyTests(TestDirectoryFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public void FuzzyExpansionCachePolicyIsInternalAndEnabledByDefault()
    {
        var configType = typeof(IndexSearcherConfig);
        var property = configType.GetProperty("UseFuzzyExpansionCache", BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.Null(configType.GetProperty("UseFuzzyExpansionCache", BindingFlags.Instance | BindingFlags.Public));
        Assert.NotNull(property);
        Assert.True(property!.GetMethod!.IsAssembly);
        Assert.True((bool)property.GetValue(new IndexSearcherConfig())!);
    }

    [Fact]
    public void QueryResultAndFuzzyExpansionCachePoliciesAreIndependent()
    {
        string path = Path.Combine(_fixture.Path, "fuzzy-policy-independent");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "hello"));
            writer.AddDocument(document);
            writer.Commit();
        }

        foreach (bool results in new[] { false, true })
        {
            foreach (bool expansions in new[] { false, true })
            {
                using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { EnableQueryCache = results, UseFuzzyExpansionCache = expansions });
                for (int i = 0; i < 3; i++)
                    Assert.Equal(1, searcher.Search(new FuzzyQuery("body", "hallo", 1), 10, TestContext.Current.CancellationToken).TotalHits);

                Assert.Equal(results, (searcher.Cache?.Hits ?? 0) > 0);
                SegmentReader reader = Assert.Single(searcher.GetSegmentReaders());
                Assert.Equal(expansions, reader.TryGetCachedFuzzyMatches("body\0", "hallo", 1, new FuzzyQuery("body", "hallo", 1).MaxExpansions, out _));
            }
        }
    }

    [Fact]
    public void BypassedFuzzyExpansionMatchesCachedResultsWithoutReplacingCacheEntry()
    {
        using var reader = OpenDictionary("fuzzy-policy-populated");
        var lookupWithoutCache = BindCachePolicyLookup(reader);

        var cases = new (string Query, int MaxEdits)[]
        {
            ("hello", 0),
            ("hella", 1),
            ("café", 2),
            ("日本語", 1)
        };

        foreach (var (query, maxEdits) in cases)
        {
            var cached = reader.GetFuzzyMatches("body\0", query.AsSpan(), maxEdits, maxExpansions: 50);
            Assert.Same(cached, reader.GetFuzzyMatches("body\0", query.AsSpan(), maxEdits, maxExpansions: 50));

            var uncachedFirst = lookupWithoutCache("body\0", query.AsSpan(), maxEdits, 50, useCache: false);
            var uncachedSecond = lookupWithoutCache("body\0", query.AsSpan(), maxEdits, 50, useCache: false);

            Assert.Equal(cached, uncachedFirst);
            Assert.Equal(cached, uncachedSecond);
            Assert.NotSame(cached, uncachedFirst);
            Assert.NotSame(uncachedFirst, uncachedSecond);
            Assert.Same(cached, reader.GetFuzzyMatches("body\0", query.AsSpan(), maxEdits, maxExpansions: 50));
        }
    }

    [Fact]
    public void EmptyFuzzyExpansionIsCachedByDefaultAndRecomputedWhenBypassed()
    {
        using var reader = OpenDictionary("fuzzy-policy-empty");
        var lookupWithoutCache = BindCachePolicyLookup(reader);

        var cached = reader.GetFuzzyMatches("body\0", "zzzznomatch".AsSpan(), 2, maxExpansions: 50);
        Assert.Empty(cached);
        Assert.Same(cached, reader.GetFuzzyMatches("body\0", "zzzznomatch".AsSpan(), 2, maxExpansions: 50));

        var uncachedFirst = lookupWithoutCache("body\0", "zzzznomatch".AsSpan(), 2, 50, useCache: false);
        var uncachedSecond = lookupWithoutCache("body\0", "zzzznomatch".AsSpan(), 2, 50, useCache: false);

        Assert.Empty(uncachedFirst);
        Assert.Empty(uncachedSecond);
        Assert.NotSame(cached, uncachedFirst);
        Assert.NotSame(uncachedFirst, uncachedSecond);
        Assert.Same(cached, reader.GetFuzzyMatches("body\0", "zzzznomatch".AsSpan(), 2, maxExpansions: 50));
    }

    [Fact]
    public void EmptyFuzzyExpansionBypassReachesTheFstIntersectionOnEveryCall()
    {
        using var reader = OpenDictionary("fuzzy-policy-empty-fst-probe");
        int intersections = 0;
        Action recordIntersection = () => Interlocked.Increment(ref intersections);

        var cached = reader.GetFuzzyMatches("body\0", "zzzznomatch".AsSpan(), 2, maxExpansions: 50);
        Assert.Empty(cached);
        Assert.Same(cached, reader.GetFuzzyMatches("body\0", "zzzznomatch".AsSpan(), 2, maxExpansions: 50));
        Assert.Equal(0, Volatile.Read(ref intersections));

        var uncachedFirst = reader.GetFuzzyMatches(
            "body\0", "zzzznomatch".AsSpan(), 2, 50, useCache: false, beforeFstIntersection: recordIntersection);
        Assert.Empty(uncachedFirst);
        Assert.Equal(1, Volatile.Read(ref intersections));

        var uncachedSecond = reader.GetFuzzyMatches(
            "body\0", "zzzznomatch".AsSpan(), 2, 50, useCache: false, beforeFstIntersection: recordIntersection);
        Assert.Empty(uncachedSecond);
        Assert.Equal(2, Volatile.Read(ref intersections));
        Assert.NotSame(uncachedFirst, uncachedSecond);
        Assert.Same(cached, reader.GetFuzzyMatches("body\0", "zzzznomatch".AsSpan(), 2, maxExpansions: 50));
        Assert.Equal(2, Volatile.Read(ref intersections));
    }

    [Fact]
    public void ZeroEditFuzzyExpansionUsesExactLookupWithoutFstIntersection()
    {
        using var reader = OpenDictionary("fuzzy-policy-exact-lookup");
        int intersections = 0;
        Action recordIntersection = () => Interlocked.Increment(ref intersections);

        var exact = reader.GetFuzzyMatches(
            "body\0", "hello".AsSpan(), 0, 50, useCache: false, beforeFstIntersection: recordIntersection);
        var missing = reader.GetFuzzyMatches(
            "body\0", "missing".AsSpan(), 0, 50, useCache: false, beforeFstIntersection: recordIntersection);

        var match = Assert.Single(exact);
        Assert.Equal("body\0hello", match.Term);
        Assert.Equal(0, match.Distance);
        Assert.Empty(missing);
        Assert.Equal(0, Volatile.Read(ref intersections));
    }

    [Fact]
    public void CappedEqualDistanceExpansionsUseUtf8TermByteOrder()
    {
        const string query = "cat";
        const string fieldPrefix = "body\0";
        var terms = new List<string>();
        for (int position = 0; position < query.Length; position++)
        {
            for (char replacement = 'a'; replacement <= 'z'; replacement++)
            {
                if (replacement == query[position])
                    continue;

                var candidate = query.ToCharArray();
                candidate[position] = replacement;
                terms.Add(fieldPrefix + new string(candidate));
            }
        }
        terms.Sort(StringComparer.Ordinal);

        var path = Path.Combine(_fixture.Path, "fuzzy-policy-tied-expansions.dic");
        var offsets = terms.Select((term, index) => (term, index))
            .ToDictionary(static pair => pair.term, static pair => (long)pair.index, StringComparer.Ordinal);
        TermDictionaryWriter.Write(path, terms, offsets);

        using var reader = TermDictionaryReader.Open(path);
        var matches = reader.GetFuzzyMatches(fieldPrefix, query.AsSpan(), 1, maxExpansions: 4, useCache: false);

        Assert.Equal(terms.Take(4), matches.Select(static match => match.Term));
        Assert.All(matches, static match => Assert.Equal(1, match.Distance));
        // Beyond the first plane the order of UTF-8 bytes is not that of UTF-16 characters.
        string[] wide = [fieldPrefix + "ca\uFF41", fieldPrefix + "ca\U00010400"];
        Assert.True(string.CompareOrdinal(wide[0], wide[1]) > 0);
        string widePath = Path.Combine(_fixture.Path, "fuzzy-policy-wide-expansions.dic");
        TermDictionaryWriter.Write(widePath, [.. wide], new Dictionary<string, long> { [wide[0]] = 0, [wide[1]] = 1 });
        using var wideReader = TermDictionaryReader.Open(widePath);
        // Both terms are four byte edits away from this one.
        Assert.Equal(wide, wideReader.GetFuzzyMatches(fieldPrefix, "cawxyz".AsSpan(), 4, maxExpansions: 2, useCache: false).Select(static match => match.Term));
        Assert.Equal(wide[0], Assert.Single(wideReader.GetFuzzyMatches(fieldPrefix, "cawxyz".AsSpan(), 4, maxExpansions: 1, useCache: false)).Term);
    }

    [Fact]
    public void FuzzyDistanceRemainsUtf8ByteBasedForUnicodeAndTranspositions()
    {
        var terms = new[]
        {
            "body\0",
            "body\0ab",
            "body\0ba",
            "body\0bat",
            "body\0cat",
            "body\0cafe",
            "body\0café",
            "body\0\u00E9",
            "body\0e\u0301",
            "body\0\U00010000",
            "body\0\U0001FFFF"
        }.Order(StringComparer.Ordinal).ToList();
        var path = Path.Combine(_fixture.Path, "fuzzy-policy-utf8-distance.dic");
        var offsets = terms.Select((term, index) => (term, index))
            .ToDictionary(static pair => pair.term, static pair => (long)pair.index, StringComparer.Ordinal);
        TermDictionaryWriter.Write(path, terms, offsets);

        using var reader = TermDictionaryReader.Open(path);

        var cafeOneEdit = reader.GetFuzzyMatches("body\0", "cafe".AsSpan(), 1, 50, useCache: false);
        Assert.DoesNotContain(cafeOneEdit, static match => match.Term == "body\0café");
        var cafeTwoEdits = reader.GetFuzzyMatches("body\0", "cafe".AsSpan(), 2, 50, useCache: false);
        Assert.Contains(cafeTwoEdits, static match => match.Term == "body\0café" && match.Distance == 2);

        var nfcMatches = reader.GetFuzzyMatches("body\0", "\u00E9".AsSpan(), 2, 50, useCache: false);
        Assert.DoesNotContain(nfcMatches, static match => match.Term == "body\0e\u0301");

        var supplementaryMatches = reader.GetFuzzyMatches(
            "body\0", "\U00010000".AsSpan(), 2, 50, useCache: false);
        Assert.DoesNotContain(supplementaryMatches, static match => match.Term == "body\0\U0001FFFF");

        var transpositionOneEdit = reader.GetFuzzyMatches("body\0", "ab".AsSpan(), 1, 50, useCache: false);
        Assert.DoesNotContain(transpositionOneEdit, static match => match.Term == "body\0ba");
        var transpositionTwoEdits = reader.GetFuzzyMatches("body\0", "ab".AsSpan(), 2, 50, useCache: false);
        Assert.Contains(transpositionTwoEdits, static match => match.Term == "body\0ba" && match.Distance == 2);

        var emptyTerm = Assert.Single(reader.GetFuzzyMatches("body\0", ReadOnlySpan<char>.Empty, 0, 50, useCache: false));
        Assert.Equal("body\0", emptyTerm.Term);
        Assert.Equal(0, emptyTerm.Distance);
    }

    [Fact]
    public void BypassDoesNotClearOrTaintConcurrentDefaultCacheUsers()
    {
        using var reader = OpenDictionary("fuzzy-policy-concurrent");
        var lookupWithoutCache = BindCachePolicyLookup(reader);
        const string query = "hello";
        var cached = reader.GetFuzzyMatches("body\0", query.AsSpan(), 1, maxExpansions: 50);
        var bypassedResults = new ConcurrentBag<List<(string Term, long Offset, int Distance)>>();

        Parallel.For(0, 64, iteration =>
        {
            if ((iteration & 1) == 0)
            {
                var bypassed = lookupWithoutCache("body\0", query.AsSpan(), 1, 50, useCache: false);
                Assert.NotSame(cached, bypassed);
                Assert.Equal(cached, bypassed);
                bypassedResults.Add(bypassed);
            }
            else
            {
                Assert.Same(cached, reader.GetFuzzyMatches("body\0", query.AsSpan(), 1, maxExpansions: 50));
            }
        });

        Assert.Equal(32, bypassedResults.Count);
        Assert.All(bypassedResults, result =>
        {
            Assert.NotSame(cached, result);
            Assert.Equal(cached, result);
        });
        Assert.Same(cached, reader.GetFuzzyMatches("body\0", query.AsSpan(), 1, maxExpansions: 50));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(256)]
    public void NoHitWorkingSetsFollowBoundedGenerationPolicy(int workingSet)
    {
        const int capacity = 128;
        using var reader = OpenDictionary($"fuzzy-working-set-{workingSet}");
        string[] queries = Enumerable.Range(0, workingSet)
            .Select(index => $"zzzznomatch-{index:D3}").ToArray();
        var expected = new HashSet<string>(StringComparer.Ordinal);
        for (int pass = 0; pass < 5; pass++)
        {
            int hits = 0;
            foreach (string query in queries)
            {
                bool hit = reader.TryGetCachedFuzzyMatches("body\0", query, 2, 50, out var cached);
                Assert.Equal(expected.Contains(query), hit);
                var result = reader.GetFuzzyMatches("body\0", query.AsSpan(), 2, 50);
                Assert.Empty(result);
                if (hit)
                {
                    hits++;
                    Assert.Same(cached, result);
                }
                else
                {
                    expected.Add(query);
                    if (expected.Count > capacity) expected.Clear();
                }
                int retained = queries.Count(term => reader.TryGetCachedFuzzyMatches("body\0", term, 2, 50, out _));
                Assert.Equal(expected.Count, retained);
                Assert.InRange(retained, 0, capacity);
            }
            Assert.Equal(pass > 0 && workingSet <= capacity ? workingSet : 0, hits);
        }
    }

    private TermDictionaryReader OpenDictionary(string name)
    {
        var path = Path.Combine(_fixture.Path, name + ".dic");
        var terms = new List<string>
        {
            "body\0cafe",
            "body\0café",
            "body\0caféx",
            "body\0hello",
            "body\0helo",
            "body\0hallo",
            "body\0日本語",
            "body\0日本国"
        };
        terms.Sort(StringComparer.Ordinal);
        var offsets = terms.Select((term, index) => (term, index))
            .ToDictionary(static pair => pair.term, static pair => (long)pair.index, StringComparer.Ordinal);

        TermDictionaryWriter.Write(path, terms, offsets);
        return TermDictionaryReader.Open(path);
    }

    private static FuzzyCachePolicyLookup BindCachePolicyLookup(TermDictionaryReader reader)
    {
        var method = typeof(TermDictionaryReader).GetMethod(
            nameof(TermDictionaryReader.GetFuzzyMatches),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(string), typeof(ReadOnlySpan<char>), typeof(int), typeof(int), typeof(bool)],
            modifiers: null);

        Assert.NotNull(method);
        return (FuzzyCachePolicyLookup)method!.CreateDelegate(typeof(FuzzyCachePolicyLookup), reader);
    }

    private delegate List<(string Term, long Offset, int Distance)> FuzzyCachePolicyLookup(
        string fieldPrefix, ReadOnlySpan<char> queryTerm, int maxEdits, int maxExpansions, bool useCache);
}
