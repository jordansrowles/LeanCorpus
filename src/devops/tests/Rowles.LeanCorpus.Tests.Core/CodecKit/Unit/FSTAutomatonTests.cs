using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.Hnsw;
using Rowles.LeanCorpus.Codecs.Fst;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Tests IAutomaton implementations (Prefix, Wildcard, Levenshtein) and their intersection
/// with the FSTReader term dictionary.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class FSTAutomatonTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    public FSTAutomatonTests(TestDirectoryFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    private string DicPath(string name) => Path.Combine(_fixture.Path, name + ".dic");

    private TermDictionaryReader BuildDictionary(string name, params string[] bareTerms)
    {
        var path = DicPath(name);
        var fieldPrefix = "body\0";
        var terms = bareTerms.Select(t => fieldPrefix + t).Distinct().Order(StringComparer.Ordinal).ToList();
        var offsets = new Dictionary<string, long>();
        long offset = 100;
        foreach (var t in terms)
            offsets[t] = offset++;

        TermDictionaryWriter.Write(path, terms, offsets);
        return TermDictionaryReader.Open(path);
    }

    private static IEnumerable<string> Terms(TermDictionaryReader reader, IAutomaton automaton)
        => FSTAutomaton.Intersect(reader, "body\0", automaton)
            .Select(result => result.Term["body\0".Length..])
            .Order(StringComparer.Ordinal);

    #region Prefix Automaton

    /// <summary>
    /// Verifies the Prefix Automaton: Matches Correct Terms scenario.
    /// </summary>
    [Fact(DisplayName = "Prefix Automaton: Matches Correct Terms")]
    public void PrefixAutomaton_MatchesCorrectTerms()
    {
        using var reader = BuildDictionary("prefix_test",
            "sea", "search", "searching", "set", "seal", "zebra");

        var automaton = new PrefixAutomaton("sea");
        var results = FSTAutomaton.Intersect(reader, "body\0", automaton);
        var terms = results.Select(r => r.Term.Replace("body\0", "")).ToList();

        Assert.Contains("sea", terms);
        Assert.Contains("search", terms);
        Assert.Contains("searching", terms);
        Assert.Contains("seal", terms);
        Assert.DoesNotContain("set", terms);
        Assert.DoesNotContain("zebra", terms);
    }

    /// <summary>
    /// Verifies the Prefix Automaton: Empty Prefix Matches All scenario.
    /// </summary>
    [Fact(DisplayName = "Prefix Automaton: Empty Prefix Matches All")]
    public void PrefixAutomaton_EmptyPrefix_MatchesAll()
    {
        using var reader = BuildDictionary("prefix_empty", "", "apple", "banana", "cherry");

        Assert.Equal(["", "apple", "banana", "cherry"], Terms(reader, new PrefixAutomaton("")));
    }

    #endregion

    #region Wildcard Automaton

    /// <summary>
    /// Verifies the Wildcard Automaton: Star Pattern Matches Correctly scenario.
    /// </summary>
    [Fact(DisplayName = "Wildcard Automaton: Star Pattern Matches Correctly")]
    public void WildcardAutomaton_StarPattern_MatchesCorrectly()
    {
        using var reader = BuildDictionary("wildcard_star", "sch", "scratch", "search", "searches", "seat", "stitch", "such");

        Assert.Equal(["sch", "scratch", "search", "stitch", "such"], Terms(reader, new WildcardAutomaton("s*ch")));
    }

    /// <summary>
    /// Verifies the Wildcard Automaton: Question Mark Matches Single Char scenario.
    /// </summary>
    [Fact(DisplayName = "Wildcard Automaton: Question Mark Matches Single Char")]
    public void WildcardAutomaton_QuestionMark_MatchesSingleChar()
    {
        using var reader = BuildDictionary("wildcard_question", "cart", "cat", "coat", "cot", "ct", "cut", "cét", "c🙂t");

        Assert.Equal(["cat", "cot", "cut", "cét", "c🙂t"], Terms(reader, new WildcardAutomaton("c?t")));
    }

    /// <summary>
    /// Verifies the Wildcard Automaton: Star Only Matches All scenario.
    /// </summary>
    [Fact(DisplayName = "Wildcard Automaton: Star Only Matches All")]
    public void WildcardAutomaton_StarOnly_MatchesAll()
    {
        using var reader = BuildDictionary("wildcard_all", "", "alpha", "beta", "gamma");

        Assert.Equal(["", "alpha", "beta", "gamma"], Terms(reader, new WildcardAutomaton("*")));
    }

    #endregion

    #region Levenshtein Automaton

    /// <summary>
    /// Verifies the Levenshtein Automaton: Edit 1 Matches Insertion Only scenario.
    /// </summary>
    [Fact(DisplayName = "Levenshtein Automaton: One edit adds, removes or changes one character")]
    public void LevenshteinAutomaton_Edit1_MatchesOneEdit()
    {
        using var reader = BuildDictionary("lev1", "scratch", "search", "seat", "serc", "serch", "starch", "zerch");

        // "starch" is two edits away.
        Assert.Equal(["search", "serc", "serch", "zerch"], Terms(reader, new LevenshteinAutomaton("serch", 1)));
    }

    /// <summary>
    /// Verifies the Levenshtein Automaton: Edit 2 Matches Substitution And Insertion scenario.
    /// </summary>
    [Fact(DisplayName = "Levenshtein Automaton: Edit 2 Matches Substitution And Insertion")]
    public void LevenshteinAutomaton_Edit2_MatchesSubstitutionAndInsertion()
    {
        using var reader = BuildDictionary("lev2", "vectir", "vector", "vectoring", "venture", "very", "victor", "vigour");

        // "venture" is three edits away.
        Assert.Equal(["vectir", "vector", "victor"], Terms(reader, new LevenshteinAutomaton("vectr", 2)));
    }

    /// <summary>
    /// Verifies the Levenshtein Automaton: Exact Match Edit 0 scenario.
    /// </summary>
    [Fact(DisplayName = "Levenshtein Automaton: Exact Match Edit 0")]
    public void LevenshteinAutomaton_ExactMatch_Edit0()
    {
        using var reader = BuildDictionary("lev_exact", "hell", "hello", "hellos", "hullo", "world");

        Assert.Equal(["hello"], Terms(reader, new LevenshteinAutomaton("hello", 0)));
    }

    [Theory(DisplayName = "Levenshtein Automaton: The compact compiler takes up to 64 states")]
    [InlineData(0, 2, true)]
    [InlineData(20, 2, true)]
    [InlineData(21, 2, false)]
    [InlineData(31, 1, true)]
    [InlineData(32, 1, false)]
    [InlineData(63, 0, true)]
    [InlineData(64, 0, false)]
    public void LevenshteinAutomaton_CompactCompiler_SelectsAt64NfaStates(int termLength, int maxEdits, bool compact)
    {
        // The number of states is (length + 1) * (edits + 1).
        string term = new('a', termLength);
        var automaton = new LevenshteinAutomaton(term, maxEdits);
        Assert.Equal(compact, automaton.UsesCompactCompiler);

        using var reader = BuildDictionary($"lev_states_{termLength}_{maxEdits}", term, term + new string('b', maxEdits), term + new string('b', maxEdits + 1));
        Assert.Equal(
            new[] { term, term + new string('b', maxEdits) }.Distinct().Order(StringComparer.Ordinal),
            Terms(reader, automaton).Distinct());
    }

    [Fact(DisplayName = "Levenshtein Automaton: Compact Compiler FST Intersection Matches UTF-8 Byte Distance")]
    public void LevenshteinAutomaton_CompactCompiler_FstIntersectionMatchesUtf8ByteDistance()
    {
        string[] queries = ["", new string('a', 20), new string('a', 21)];

        for (int queryIndex = 0; queryIndex < queries.Length; queryIndex++)
        {
            string query = queries[queryIndex];
            var bareTerms = new HashSet<string>(StringComparer.Ordinal)
            {
                query,
                query + "!",
                "~" + query,
                "!!" + query,
                query + "!!!"
            };

            if (query.Length > 0)
            {
                bareTerms.Add(query[1..]);
                bareTerms.Add("!" + query[1..]);
            }

            if (query.Length > 1)
                bareTerms.Add("!!" + query[2..]);

            using var reader = BuildDictionary($"lev_compact_{queryIndex}", bareTerms.ToArray());
            var automaton = new LevenshteinAutomaton(query, 2);
            var actual = FSTAutomaton.Intersect(reader, "body\0", automaton)
                .Select(result => result.Term.Replace("body\0", "", StringComparison.Ordinal))
                .ToHashSet(StringComparer.Ordinal);
            var expected = bareTerms
                .Where(term => Utf8ByteLevenshteinDistance(query, term) <= 2)
                .ToHashSet(StringComparer.Ordinal);

            Assert.Equal(expected, actual);
        }
    }

    [Fact(DisplayName = "Levenshtein Automaton: Compact Compiler Preserves UTF-8 Byte Semantics")]
    public void LevenshteinAutomaton_CompactCompiler_PreservesUtf8ByteSemantics()
    {
        const string query = "é";
        var bareTerms = new[] { "é", "ê", "è", "ø", "e" };
        using var reader = BuildDictionary("lev_compact_unicode", bareTerms);
        var automaton = new LevenshteinAutomaton(query, 1);

        var actual = FSTAutomaton.Intersect(reader, "body\0", automaton)
            .Select(result => result.Term.Replace("body\0", "", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        var expected = bareTerms
            .Where(term => Utf8ByteLevenshteinDistance(query, term) <= 1)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(expected, actual);
        Assert.DoesNotContain("e", actual);
    }

    private static int Utf8ByteLevenshteinDistance(string left, string right)
    {
        byte[] leftBytes = System.Text.Encoding.UTF8.GetBytes(left);
        byte[] rightBytes = System.Text.Encoding.UTF8.GetBytes(right);
        var distances = new int[leftBytes.Length + 1, rightBytes.Length + 1];

        for (int i = 0; i <= leftBytes.Length; i++)
            distances[i, 0] = i;
        for (int j = 0; j <= rightBytes.Length; j++)
            distances[0, j] = j;

        for (int i = 1; i <= leftBytes.Length; i++)
        {
            for (int j = 1; j <= rightBytes.Length; j++)
            {
                distances[i, j] = Math.Min(
                    Math.Min(distances[i - 1, j] + 1, distances[i, j - 1] + 1),
                    distances[i - 1, j - 1] + (leftBytes[i - 1] == rightBytes[j - 1] ? 0 : 1));
            }
        }

        return distances[leftBytes.Length, rightBytes.Length];
    }

    #endregion

    #region Integration: Large Dictionary

    /// <summary>
    /// Verifies the Large Dictionary: Prefix Intersect Matches Brute Force scenario.
    /// </summary>
    [Fact(DisplayName = "Large Dictionary: Prefix Intersect Matches Brute Force")]
    public void LargeDictionary_PrefixIntersect_MatchesBruteForce()
    {
        var bareTerms = Enumerable.Range(0, 1000).Select(i => $"term{i:D4}").ToArray();
        using var reader = BuildDictionary("large_prefix", bareTerms);

        Assert.Equal(bareTerms.Where(t => t.StartsWith("term00", StringComparison.Ordinal)), Terms(reader, new PrefixAutomaton("term00")));
    }

    /// <summary>
    /// Verifies the Large Dictionary: Wildcard Intersect Matches Brute Force scenario.
    /// </summary>
    [Fact(DisplayName = "Large Dictionary: Wildcard Intersect Matches Brute Force")]
    public void LargeDictionary_WildcardIntersect_MatchesBruteForce()
    {
        var bareTerms = Enumerable.Range(0, 500)
            .Select(i => $"word{i:D3}")
            .ToArray();

        using var reader = BuildDictionary("large_wildcard", bareTerms);

        // "word?5?" should match word050, word051, ..., word059, word150, ..., word459
        var automaton = new WildcardAutomaton("word?5?");
        var results = FSTAutomaton.Intersect(reader, "body\0", automaton);
        var terms = results.Select(r => r.Term.Replace("body\0", "")).ToHashSet();

        var expected = bareTerms.Where(t =>
            t.Length == 7 && t[4] != '\0' && t[5] == '5' && t[6] != '\0').ToHashSet();

        Assert.Equal(expected, terms);
    }

    #endregion

    #region Edge Cases

    /// <summary>
    /// Verifies the Empty Dictionary: Intersect Returns Empty scenario.
    /// </summary>
    [Fact(DisplayName = "Empty Dictionary: Intersect Returns Empty")]
    public void EmptyDictionary_IntersectReturnsEmpty()
    {
        var path = DicPath("automaton_empty");
        TermDictionaryWriter.Write(path, [], []);
        using var reader = TermDictionaryReader.Open(path);

        var automaton = new PrefixAutomaton("any");
        var results = FSTAutomaton.Intersect(reader, "body\0", automaton);
        Assert.Empty(results);
    }

    /// <summary>
    /// Verifies the Prefix Automaton: No Matches Returns Empty scenario.
    /// </summary>
    [Fact(DisplayName = "Prefix Automaton: No Matches Returns Empty")]
    public void PrefixAutomaton_NoMatches_ReturnsEmpty()
    {
        using var reader = BuildDictionary("no_match", "apple", "banana");

        var automaton = new PrefixAutomaton("xyz");
        var results = FSTAutomaton.Intersect(reader, "body\0", automaton);
        Assert.Empty(results);
    }

    #endregion

    #region FstAutomaton edge cases

    [Fact(DisplayName = "Levenshtein Automaton: Large Edit Distance Matches Brute Force")]
    public void LevenshteinAutomaton_LargeEditDistance_MatchesBruteForce()
    {
        // Generate 200+ terms, test with maxEdits=5 against brute-force Levenshtein.
        var bareTerms = Enumerable.Range(0, 220)
            .Select(i =>
            {
                // Generate varied-length terms
                int len = 4 + (i % 8);
                var sb = new System.Text.StringBuilder();
                for (int j = 0; j < len; j++)
                    sb.Append((char)('a' + ((i * 7 + j * 13) % 26)));
                return sb.ToString();
            })
            .Distinct()
            .Order()
            .ToArray();

        using var reader = BuildDictionary("lev_large_edits", bareTerms);

        const string query = "hello";
        const int maxEdits = 5;
        var automaton = new LevenshteinAutomaton(query, maxEdits);
        var results = FSTAutomaton.Intersect(reader, "body\0", automaton);
        var matchedTerms = results.Select(r => r.Term.Replace("body\0", "")).ToHashSet();

        // Brute-force Levenshtein
        int LevDistance(string a, string b)
        {
            if (a.Length == 0) return b.Length;
            if (b.Length == 0) return a.Length;
            var d = new int[a.Length + 1, b.Length + 1];
            for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= b.Length; j++) d[0, j] = j;
            for (int i = 1; i <= a.Length; i++)
                for (int j = 1; j <= b.Length; j++)
                    d[i, j] = Math.Min(
                        Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                        d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            return d[a.Length, b.Length];
        }

        var expected = bareTerms.Where(t => LevDistance(query, t) <= maxEdits).ToHashSet();

        Assert.Equal(expected, matchedTerms);
    }

    [Theory(DisplayName = "Wildcard Automaton: Complex Patterns Match Correctly")]
    [InlineData("a*b*c", "abbbc", "abbc", "abc", "axbyc")]
    [InlineData("a*b*c*", "abbbc", "abbc", "abc", "alphabetical", "axbyc")]
    [InlineData("?a?b?", "xaybz")]
    [InlineData("a??b*", "aabb", "abbbc")]
    [InlineData("c*t", "cart", "cast", "cat", "cost")]
    [InlineData("caf*", "cafe", "cafeteria", "café")]
    [InlineData("caf?", "cafe", "café")]
    [InlineData("a??c*d")]
    public void WildcardAutomaton_ComplexPatterns_MatchCorrectly(string pattern, params string[] expected)
    {
        using var reader = BuildDictionary($"wc_complex_{Guid.NewGuid():N}",
            "aabb", "ab", "abbbc", "abbc", "abc", "ac", "alphabetical", "apple", "axbyc", "bad", "banana", "cad",
            "cafe", "cafeteria", "café", "cart", "cast", "cat", "coffee", "cost", "xaybz");

        Assert.Equal(expected.Order(StringComparer.Ordinal), Terms(reader, new WildcardAutomaton(pattern)));
    }

    [Fact(DisplayName = "Prefix Automaton: Multi-byte UTF-8 Boundary")]
    public void PrefixAutomaton_MultiByteUtf8Boundary()
    {
        // "café" in UTF-8: c(0x63) a(0x61) f(0x66) é(0xC3 0xA9)
        // "cafe" in UTF-8: c(0x63) a(0x61) f(0x66) e(0x65)
        var bareTerms = new[] { "café", "cafeteria", "cafe", "coffee" };

        using var reader = BuildDictionary("prefix_mb", bareTerms);

        // Prefix "caf" — operates on bytes c-a-f, so it matches all of "café", "cafeteria", "cafe"
        var automaton = new PrefixAutomaton("caf");
        var results = FSTAutomaton.Intersect(reader, "body\0", automaton)
            .Select(r => r.Term.Replace("body\0", "")).ToHashSet();

        Assert.Contains("cafe", results);
        Assert.Contains("caf\u00e9", results);
        Assert.Contains("cafeteria", results);
        Assert.DoesNotContain("coffee", results);
    }

    [Fact(DisplayName = "Levenshtein Automaton: MinDistance On Dead State Returns IntMax")]
    public void LevenshteinAutomaton_MinDistance_OnDeadState_ReturnsIntMax()
    {
        var automaton = new LevenshteinAutomaton("hello", 1);

        int dead = Walk("xyzzy");
        Assert.False(automaton.CanMatch(dead));
        Assert.False(automaton.IsAccept(dead));
        Assert.Equal(int.MaxValue, automaton.MinDistance(dead));
        Assert.Equal(int.MaxValue, automaton.MinDistance(-1));

        foreach (var (word, distance) in new[] { ("hello", 0), ("helo", 1), ("hallo", 1), ("helloo", 1) })
        {
            int state = Walk(word);
            Assert.True(automaton.IsAccept(state), word);
            Assert.Equal(distance, automaton.MinDistance(state));
        }

        int Walk(string word) => System.Text.Encoding.UTF8.GetBytes(word).Aggregate(automaton.Start, automaton.Step);
    }

    [Fact(DisplayName = "Wildcard: A pattern that would need millions of states is refused by the automaton")]
    public void Wildcard_TooManyStates_IsRefused()
    {
        string pattern = "*a" + new string('?', 24);
        Assert.Null(WildcardAutomaton.TryCreate(pattern, maxStates: 1024));
        Assert.NotNull(WildcardAutomaton.TryCreate("*market*", maxStates: 1024));
        Assert.Throws<ArgumentException>(() => new WildcardAutomaton(pattern));
    }

    #endregion
}
