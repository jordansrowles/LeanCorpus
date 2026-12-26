using System.Globalization;
using System.Text;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Queries;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Queries whose words give no term, several terms at one place, or paths of different lengths, compared with a plain
/// description of what each word means. The limits are checked at their exact values.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class QueryCompilerReferenceTests
{
    private static readonly string[] s_words = ["red", "apple", "the", "wifi", "nyc"];

    #region Random queries

    [Theory(DisplayName = "Query Compiler: Random queries over words with no term or several give the query they describe")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RandomQueries_GiveTheQueryTheyDescribe(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        var parser = new QueryParser("body", new WordAnalyser());
        var stepwise = new QueryParser("body", new WordAnalyser(), QueryParserOptions.Default);
        for (int round = 0; round < 1_500; round++)
        {
            var (text, described) = Group(random, depth: 0);
            Query expected = described ?? new MatchNoDocsQuery();
            Assert.Equal((text, Describe(expected)), (text, Describe(parser.Parse(text))));
            Assert.Equal(expected, parser.Parse(text));

            // The server prepares the phrases of a query before it compiles them.
            QuerySyntax prepared = stepwise.PrepareSyntax(
                stepwise.ParseSyntax(text, limitsAreComplexity: true), static (_, _) => { }, graphPathLimitIsComplexity: true);
            Assert.Equal((text, Describe(expected)), (text, Describe(stepwise.CompileSyntax(prepared))));
        }
    }

    /// <summary>Several clauses joined in one of the four documented ways. The query is null when it can match nothing.</summary>
    private static (string Text, Query? Query) Group(Random random, int depth)
    {
        int count = random.Next(2, 5);
        int style = random.Next(4);
        var text = new StringBuilder();
        var clauses = new List<(Query Query, Occur Occur)>();
        bool requiresNothing = false;
        for (int i = 0; i < count; i++)
        {
            var (clause, query) = depth < 3 && random.Next(4) == 0 ? Nested(random, depth) : Leaf(random);
            string join = style switch { 1 => " AND ", 2 => " OR ", 3 => " | ", _ => " " };
            var occur = style == 1 ? Occur.Must : Occur.Should;
            string prefix = "";
            if (style == 0)
                (prefix, occur) = random.Next(3) switch { 0 => ("+", Occur.Must), 1 => ("-", Occur.MustNot), _ => ("", Occur.Should) };
            text.Append(i == 0 ? "" : join).Append(prefix).Append(clause);
            if (query is not null)
                clauses.Add((query, occur));
            else
                requiresNothing |= occur == Occur.Must;
        }

        if (requiresNothing || clauses.Count == 0)
            return (text.ToString(), null);
        if (style == 3)
            return (text.ToString(), clauses.Count == 1 ? clauses[0].Query : Best(clauses.Select(static clause => clause.Query)));
        var builder = new BooleanQuery.Builder();
        foreach (var (query, occur) in clauses)
            builder.Add(query, occur);
        return (text.ToString(), builder.Build());
    }

    private static DisjunctionMaxQuery Best(IEnumerable<Query> queries)
    {
        var builder = new DisjunctionMaxQuery.Builder();
        foreach (var query in queries)
            builder.Add(query);
        return builder.Build();
    }

    private static (string Text, Query? Query) Nested(Random random, int depth)
    {
        var (text, query) = Group(random, depth + 1);
        return Boost(random, $"({text})", query);
    }

    private static (string Text, Query? Query) Leaf(Random random)
    {
        string word = s_words[random.Next(s_words.Length)];
        string other = s_words[random.Next(s_words.Length)];
        var (text, query) = random.Next(6) switch
        {
            0 => ($"\"{word} {other}\"", Phrase(0, word, other)),
            1 => ($"\"{word} {other} pie\"~3", Phrase(3, word, other, "pie")),
            2 => ($"\"{word}\"", Phrase(0, word)),
            3 when word != "nyc" => ($"{word}~1", AnyOf(word, static term => new FuzzyQuery("body", term, 1))),
            _ => (word, word == "nyc" ? Phrase(0, word) : AnyOf(word, static term => new TermQuery("body", term))),
        };
        return Boost(random, text, query);
    }

    private static (string Text, Query? Query) Boost(Random random, string text, Query? query)
    {
        int choice = random.Next(6);
        if (choice > 1)
            return (text, query);
        float boost = random.Next(1, 20) / 4f;
        text += (choice == 0 ? "^" : "^=") + boost.ToString(CultureInfo.InvariantCulture);
        if (query is null)
            return (text, null);
        if (choice == 1)
            return (text, new ConstantScoreQuery(query, boost));
        query.Boost *= boost;
        return (text, query);
    }

    /// <summary>The runs of terms a word can stand for. Each run of "nyc" takes the room of two words.</summary>
    private static string[][] Meanings(string word) => word switch
    {
        "the" => [],
        "wifi" => [["wifi"], ["wireless"]],
        "nyc" => [["new", "york"], ["nyc"]],
        _ => [[word]],
    };

    private static Query? AnyOf(string word, Func<string, Query> query)
        => Any(Meanings(word).Select(run => query(run.Single())).ToArray());

    private static Query? Phrase(int slop, params string[] words)
    {
        List<(string[] Terms, int[] Positions)> paths = [([], [])];
        int position = 0;
        foreach (string word in words)
        {
            var meanings = Meanings(word);
            int start = position;
            if (meanings.Length > 0)
            {
                paths = paths.SelectMany(path => meanings.Select(run => (
                    (string[])[.. path.Terms, .. run],
                    (int[])[.. path.Positions, .. run.Select((_, i) => start + i)]))).ToList();
            }
            position += word == "nyc" ? 2 : 1;
        }
        return paths[0].Terms.Length == 0
            ? null
            : Any(paths.Select(path => (Query)new PhraseQuery("body", path.Terms, path.Positions.Select(p => p - path.Positions[0]).ToArray(), slop)).ToArray());
    }

    private static Query? Any(Query[] queries)
    {
        if (queries.Length < 2)
            return queries.SingleOrDefault();
        var builder = new BooleanQuery.Builder();
        foreach (var query in queries)
            builder.Add(query, Occur.Should);
        return builder.Build();
    }

    private static string Describe(Query query)
        => query switch
        {
            BooleanQuery boolean => $"({string.Join(' ', boolean.Clauses.Select(static clause => $"{clause.Occur}:{Describe(clause.Query)}"))})",
            DisjunctionMaxQuery best => $"best({string.Join(' ', best.Disjuncts.Select(Describe))})",
            ConstantScoreQuery constant => $"constant({Describe(constant.Inner)} {constant.ConstantScore.ToString(CultureInfo.InvariantCulture)})",
            TermQuery term => $"{term.Field}:{term.Term}",
            PhraseQuery phrase => $"{phrase.Field}:\"{string.Join(' ', phrase.Terms.Zip(phrase.Positions, static (term, at) => $"{term}@{at}"))}\"~{phrase.Slop}",
            FuzzyQuery fuzzy => $"{fuzzy.Field}:{fuzzy.Term}~{fuzzy.MaxEdits}",
            _ => query.GetType().Name,
        } + "^" + query.Boost.ToString(CultureInfo.InvariantCulture);

    #endregion

    #region Limits

    // In "wifi nyc" each of the two terms of wifi can be followed by new and york, or by nyc: four phrases with ten terms.
    [Theory(DisplayName = "Query Compiler: A query fits a limit that is exactly what it needs, and one less refuses it")]
    [InlineData("\"wifi nyc\"", "tokens", 5, 0)]
    [InlineData("\"wifi nyc\"", "token characters", 22, 0)]
    [InlineData("\"wifi nyc\"", "phrase tokens", 5, 0)]
    [InlineData("\"wifi nyc\"", "edges", 5, 0)]
    [InlineData("\"wifi nyc\"", "steps", 8, 0)]
    [InlineData("\"wifi nyc\"", "paths", 4, 0)]
    [InlineData("\"wifi nyc\"", "phrase terms", 10, 0)]
    [InlineData("\"wifi nyc\"", "phrase clauses", 4, 0)]
    [InlineData("red \"wifi nyc\" \"wifi nyc\"", "tokens", 11, 15)]
    [InlineData("red \"wifi nyc\" \"wifi nyc\"", "token characters", 47, 15)]
    [InlineData("red \"wifi nyc\" \"wifi nyc\"", "phrase tokens", 10, 15)]
    [InlineData("red \"wifi nyc\" \"wifi nyc\"", "edges", 10, 15)]
    [InlineData("red \"wifi nyc\" \"wifi nyc\"", "steps", 16, 15)]
    [InlineData("red \"wifi nyc\" \"wifi nyc\"", "paths", 8, 15)]
    [InlineData("red \"wifi nyc\" \"wifi nyc\"", "phrase terms", 20, 15)]
    [InlineData("red \"wifi nyc\" \"wifi nyc\"", "phrase clauses", 8, 15)]
    [InlineData("red nyc", "tokens", 4, 4)]
    [InlineData("red nyc", "phrase tokens", 3, 4)]
    [InlineData("red nyc", "edges", 3, 4)]
    [InlineData("red nyc", "steps", 3, 4)]
    [InlineData("red nyc", "paths", 2, 4)]
    [InlineData("red nyc", "phrase terms", 3, 4)]
    [InlineData("red nyc", "phrase clauses", 2, 4)]
    [InlineData("red title:\"wifi nyc\"~2", "paths", 4, 10)]
    [InlineData("red (apple | \"wifi nyc\"^2)", "paths", 4, 13)]
    [InlineData("red ap*", "pattern characters", 5, 4)]
    public void ALimit_IsExact(string text, string limit, int needed, int offset)
    {
        Assert.Equal(Describe(Parser(limit, int.MaxValue).Parse(text)), Describe(Parser(limit, needed).Parse(text)));
        Assert.Equal(offset, Assert.Throws<QueryParseException>(() => Parser(limit, needed - 1).Parse(text)).Offset);

        // A phrase that was prepared must not be counted again when it is compiled.
        var prepared = Parser(limit, needed);
        Assert.Equal(Describe(Parser(limit, int.MaxValue).Parse(text)), Describe(prepared.CompileSyntax(prepared.PrepareSyntax(
            prepared.ParseSyntax(text, limitsAreComplexity: true), static (_, _) => { }, graphPathLimitIsComplexity: true))));

        var stepwise = Parser(limit, needed - 1);
        Assert.Equal(offset, Assert.Throws<QueryParseLimitException>(
            () => stepwise.CompileSyntax(stepwise.ParseSyntax(text, limitsAreComplexity: true))).Offset);
    }

    [Theory(DisplayName = "Query Compiler: A phrase with alternatives in brackets counts each word as a clause")]
    [InlineData("clauses", 4)]
    [InlineData("phrase clauses", 2)]
    [InlineData("tokens", 3)]
    public void AComplexPhrase_CountsItsWords(string limit, int needed)
    {
        const string text = "\"(red OR apple) pie\"";
        ComplexPhraseQueryParser Complex(int value) => new("body", new WordAnalyser(), Options(limit, value));

        Assert.Equal(Complex(100).Parse(text), Complex(needed).Parse(text));
        Assert.Throws<QueryParseException>(() => Complex(needed - 1).Parse(text));
    }

    [Fact(DisplayName = "Query Compiler: Only the preparation step reports its limits as complexity")]
    public void Preparing_ReportsLimitsAsComplexityOnlyWhileItRuns()
    {
        var parser = Parser("paths", 3);
        var tooWide = new PhraseQuerySyntax("body", "wifi nyc", 0);
        Assert.Throws<QueryParseLimitException>(() => parser.PrepareSyntax(tooWide, static (_, _) => { }, graphPathLimitIsComplexity: true));

        parser = Parser("paths", 3);
        parser.PrepareSyntax(new PhraseQuerySyntax("body", "red apple", 0), static (_, _) => { }, graphPathLimitIsComplexity: true);
        Assert.Throws<QueryParseException>(() => parser.CompileSyntax(tooWide));
    }

    [Theory(DisplayName = "Query Compiler: Preparing reports the clauses a phrase adds, and how deep they are")]
    [InlineData("\"red apple\"")]
    [InlineData("\"wifi red\"", 2, 1)]
    [InlineData("\"wifi nyc\"", 4, 1)]
    [InlineData("nyc", 2, 1)]
    [InlineData("(\"wifi red\")", 2, 2)]
    [InlineData("red \"wifi red\"", 2, 2)]
    [InlineData("red | \"wifi red\"", 2, 2)]
    [InlineData("\"wifi red\"^2", 2, 1)]
    [InlineData("\"wifi red\"^=2", 2, 2)]
    [InlineData("red (apple \"wifi red\")", 2, 4)]
    [InlineData("\"wifi nyc\" (red | (\"wifi red\")^=3)", 4, 2, 2, 6)]
    public void Preparing_ReportsTheClausesOfAPhrase(string text, params int[] expected)
    {
        var parser = new QueryParser("body", new WordAnalyser());
        var reported = new List<int>();
        parser.PrepareSyntax(parser.ParseSyntax(text), (count, depth) => reported.AddRange([count, depth]), graphPathLimitIsComplexity: true);
        Assert.Equal(expected, reported);
    }

    #endregion

    #region Fields and normalised words

    [Fact(DisplayName = "Query Compiler: Prefixes, patterns and ranges use the words of their field")]
    public void PrefixesPatternsAndRanges_AreNormalised()
    {
        var parser = Parser("paths", 10);
        Assert.Equal(new PrefixQuery("body", "apxx"), parser.Parse("ap*"));
        // An escaped wildcard is a plain character, and splits the word into two that are normalised by themselves.
        Assert.Equal(new PrefixQuery("body", "axx*pxx"), parser.Parse("a\\*p*"));
        Assert.Equal(new WildcardQuery("body", "axx?pxx*"), parser.Parse("a?p*"));
        Assert.Equal(new TermRangeQuery("body", "axx", "bxx", true, false), parser.Parse("[a TO b}"));
        Assert.Equal(new TermRangeQuery("body", null, "bxx", true, true), parser.Parse("[* TO b]"));
        Assert.Equal(new TermRangeQuery("body", "axx", null, true, true), parser.Parse("[a TO *]"));
    }

    [Fact(DisplayName = "Query Compiler: A field is resolved once for each query")]
    public void AField_IsResolvedOnce()
    {
        var resolved = new List<string>();
        var parser = new QueryParser("body", new WordAnalyser(), field =>
        {
            resolved.Add(field);
            return new QueryFieldCompilationContext(field, new WordAnalyser(), MultiTermNormaliser: null);
        });
        parser.Parse("red title:apple \"red apple\" title:ap*");
        Assert.Equal(["body", "title"], resolved);
        parser.Parse("red");
        Assert.Equal(["body", "title", "body"], resolved);
    }

    [Fact(DisplayName = "Query Compiler: A field that resolves to nothing or to another field is refused where it is used")]
    public void AWrongField_IsRefusedWhereItIsUsed()
    {
        QueryFieldCompilationContext? answer = null;
        var parser = new QueryParser("body", new WordAnalyser(), field => field == "title"
            ? answer!
            : new QueryFieldCompilationContext(field, new WordAnalyser(), MultiTermNormaliser: null));
        Assert.Equal(10, Assert.Throws<QueryParseException>(() => parser.Parse("red title:apple")).Offset);
        answer = new QueryFieldCompilationContext("body", new WordAnalyser(), MultiTermNormaliser: null);
        Assert.Equal(10, Assert.Throws<QueryParseException>(() => parser.Parse("red title:apple")).Offset);
        Assert.Equal(10, Assert.Throws<QueryParseException>(() => parser.Parse("red title:\"apple pie\"")).Offset);
    }

    [Fact(DisplayName = "Query Compiler: A fuzzy word whose terms take several places is refused at its edit distance")]
    public void AFuzzyWordOfSeveralPlaces_IsRefused()
        => Assert.Equal(7, Assert.Throws<QueryParseException>(() => new QueryParser("body", new WordAnalyser()).Parse("red nyc~1")).Offset);

    #endregion

    private static QueryParser Parser(string limit, int value)
        => new("body", new WordAnalyser(), static field => new QueryFieldCompilationContext(field, new WordAnalyser(), static word => word + "xx"), Options(limit, value));

    private static QueryParserOptions Options(string limit, int value) => limit switch
    {
        "tokens" => new() { MaxAnalysedTokens = value },
        "token characters" => new() { MaxAnalysedTokenChars = value },
        "phrase tokens" => new() { MaxPhraseTokens = value },
        "edges" => new() { MaxGraphEdges = value },
        "steps" => new() { MaxGraphTraversalSteps = value },
        "paths" => new() { MaxGraphPaths = value },
        "phrase terms" => new() { MaxCompiledPhraseTerms = value },
        "phrase clauses" => new() { MaxCompiledPhraseClauses = value },
        "pattern characters" => new() { MaxWildcardPatternChars = value },
        "clauses" => new() { MaxQueryClauses = value },
        _ => throw new ArgumentOutOfRangeException(nameof(limit), limit, null),
    };

    /// <summary>Splits on spaces. "the" leaves a gap, "wifi" gives two terms at one place, and "nyc" one term beside two.</summary>
    private sealed class WordAnalyser : IAnalyser
    {
        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            int increment = 1;
            foreach (string word in input.ToString().Split(' '))
            {
                if (word == "the")
                {
                    increment++;
                    continue;
                }

                var meanings = Meanings(word);
                for (int i = 0; i < meanings.Length; i++)
                    Add(meanings[i][0], i == 0 ? increment : 0, word == "nyc" && i == 1 ? 2 : 1);
                if (word == "nyc")
                    Add("york", 1, 1);
                increment = 1;

                void Add(string term, int step, int length) => sink.Add(term, 0, term.Length, Token.DefaultType, step, length, payload: null);
            }
        }
    }
}
