using System.Globalization;
using System.Text;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Queries;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Random queries written in the documented syntax, and compared with the same queries built in code.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class QueryParserReferenceTests
{
    private static readonly string[] s_fields = ["body", "title", "a.b", "tag_1"];
    private static readonly string[] s_words = ["red", "apple", "42", "caf\u00e9", "x_y", "\u4e2d\u6587"];

    [Theory(DisplayName = "Query Parser: Random queries in the documented syntax give the query they describe")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RandomQueries_GiveTheQueryTheyDescribe(int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        var parser = new QueryParser("body", new WhitespaceAnalyser());
        var bounded = new QueryParser("body", new WhitespaceAnalyser(), QueryParserOptions.Default);
        for (int round = 0; round < 1_500; round++)
        {
            var (text, expected) = Group(random, depth: 0);
            Assert.Equal((text, Describe(expected)), (text, Describe(parser.Parse(text))));
            Assert.Equal((text, Describe(expected)), (text, Describe(bounded.Parse(text))));
            Assert.Equal(expected, parser.Parse(text));
        }
    }

    /// <summary>Several clauses joined in one of the three documented ways.</summary>
    private static (string Text, Query Query) Group(Random random, int depth)
    {
        int count = random.Next(2, 5);
        int style = random.Next(3);
        var builder = new BooleanQuery.Builder();
        var text = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            var (clause, query) = depth < 3 && random.Next(4) == 0 ? Nested(random, depth) : Leaf(random);
            string join = style switch { 1 => " AND ", 2 => " OR ", _ => " " };
            var occur = style == 1 ? Occur.Must : Occur.Should;
            string prefix = "";
            if (style == 0)
                (prefix, occur) = random.Next(3) switch { 0 => ("+", Occur.Must), 1 => ("-", Occur.MustNot), _ => ("", Occur.Should) };
            text.Append(i == 0 ? "" : join).Append(prefix).Append(clause);
            builder.Add(query, occur);
        }
        return (text.ToString(), builder.Build());
    }

    private static (string Text, Query Query) Nested(Random random, int depth)
    {
        var (text, query) = Group(random, depth + 1);
        string boost = Boost(random, query);
        return ($"({text}){boost}", query);
    }

    private static (string Text, Query Query) Leaf(Random random)
    {
        string field = s_fields[random.Next(s_fields.Length)];
        string prefix = field == "body" && random.Next(2) == 0 ? "" : field + ":";
        string word = s_words[random.Next(s_words.Length)];
        string other = s_words[random.Next(s_words.Length)];
        var (text, query) = random.Next(9) switch
        {
            0 => ($"\"{word} {other}\"", (Query)new PhraseQuery(field, word, other)),
            1 => ($"\"{word} {other} pie\"~3", new PhraseQuery(field, 3, word, other, "pie")),
            2 => ($"{word}*", new PrefixQuery(field, word)),
            3 => ($"{word}?s*t", new WildcardQuery(field, word + "?s*t")),
            4 => ($"{word}~1", new FuzzyQuery(field, word, 1)),
            5 => ($"{word}~2", new FuzzyQuery(field, word, 2)),
            6 => ($"[{word} TO {other}]", new TermRangeQuery(field, word, other, true, true)),
            7 => ($"{{{word} TO {other}}}", new TermRangeQuery(field, word, other, false, false)),
            _ => (word, new TermQuery(field, word)),
        };
        return (prefix + text + Boost(random, query), query);
    }

    private static string Boost(Random random, Query query)
    {
        if (random.Next(4) != 0)
            return "";
        query.Boost = random.Next(1, 20) / 4f;
        return "^" + query.Boost.ToString(CultureInfo.InvariantCulture);
    }

    private static string Describe(Query query)
        => (query is BooleanQuery boolean
            ? $"({string.Join(' ', boolean.Clauses.Select(static clause => $"{clause.Occur}:{Describe(clause.Query)}"))})"
            : query switch
            {
                TermQuery term => $"{term.Field}:{term.Term}",
                PhraseQuery phrase => $"{phrase.Field}:\"{string.Join(' ', phrase.Terms)}\"~{phrase.Slop}",
                PrefixQuery prefix => $"{prefix.Field}:{prefix.Prefix}*",
                WildcardQuery wildcard => $"{wildcard.Field}:{wildcard.Pattern}",
                FuzzyQuery fuzzy => $"{fuzzy.Field}:{fuzzy.Term}~{fuzzy.MaxEdits}",
                TermRangeQuery range => $"{range.Field}:{range.LowerTerm} to {range.UpperTerm} {range.IncludeLower} {range.IncludeUpper}",
                _ => query.GetType().Name,
            }) + (query.Boost.Equals(1f) ? "" : $"^{query.Boost.ToString(CultureInfo.InvariantCulture)}"); // NOSONAR S1244: 1 is exactly the boost that is not written.
}
