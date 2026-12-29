using System.Globalization;
using FsCheck;
using FsCheck.Fluent;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

/// <summary>
/// A query with a plain rule for the documents it matches, and for the words that a highlighter marks.
/// Every way of asking an index has to agree with the rule. <see cref="Marks"/> is null where the plain highlighter marks
/// nothing, as for patterns and ranges, or looks for the words of another field.
/// </summary>
internal sealed record QuerySpec(string Name, Func<Query> Create, Func<ModelDocument, bool> Matches, Func<string, bool>? Marks = null)
{
    private static readonly QuerySpec[] Leaves =
    [
        new("everything", static () => new MatchAllDocsQuery(), static _ => true, static _ => false),
        new("nothing", static () => new MatchNoDocsQuery(), static _ => false, static _ => false),
        new("has a price", static () => new FieldExistsQuery("price"), static _ => true, static _ => false),
        new("category in (beta, updated)", static () => new TermInSetQuery("category", "beta", "updated"), static document => document.Category is "beta" or "updated"),
        new("id doc-1*", static () => new PrefixQuery("id", "doc-1"), static document => document.Id.StartsWith("doc-1", StringComparison.Ordinal), static _ => false),
        new("price in {3, 20, 37, 54}", static () => new PointInSetQuery("price", 3, 20, 37, 54), static document => document.Price is 3 or 20 or 37 or 54, static _ => false),
        new("price 20 to 70", static () => new RangeQuery("price", 20, 70), static document => document.Price is >= 20 and <= 70, static _ => false),
        new("price above 60", static () => new RangeQuery("price", 60, double.PositiveInfinity, includeMin: false), static document => document.Price > 60, static _ => false),
        Words("alpha", static () => new TermQuery("body", "alpha"), static word => word == "alpha"),
        Words("missing", static () => new TermQuery("body", "missing"), static word => word == "missing"),
        Words("replacement", static () => new TermQuery("body", "replacement"), static word => word == "replacement"),
        Words("be*", static () => new PrefixQuery("body", "be"), static word => word.StartsWith("be", StringComparison.Ordinal)),
        Words("*a", static () => new WildcardQuery("body", "*a"), static word => word.EndsWith('a')),
        Words("?eta", static () => new WildcardQuery("body", "?eta"), static word => word == "beta"),
        Words("betas~1", static () => new FuzzyQuery("body", "betas", 1), static word => word == "beta"),
        Words("gamma~2", static () => new FuzzyQuery("body", "gamma", 2), static word => word == "gamma"),
        Words("/(al|ga).*/", static () => new RegexpQuery("body", "(al|ga).*"), static word => word is "alpha" or "gamma") with { Marks = null },
        Words("beta to document", static () => new TermRangeQuery("body", "beta", "document", includeLower: false), static word => word == "document") with { Marks = null },
        new("\"beta alpha\"", static () => new PhraseQuery("body", "beta", "alpha"), static document => document.Body.Contains("beta alpha", StringComparison.Ordinal)),
        new("\"alpha document\"", static () => new PhraseQuery("body", "alpha", "document"), static document => document.Body.Contains("alpha document", StringComparison.Ordinal)),
        new("\"gamma document\" or one word between", static () => new PhraseQuery("body", 1, "gamma", "document"), static document => document.Body.StartsWith("gamma", StringComparison.Ordinal)),
        new("gamma before beta", static () => new SpanNearQuery([new SpanTermQuery("body", "gamma"), new SpanTermQuery("body", "beta")], slop: 0),
            static document => document.Body.Contains("gamma beta", StringComparison.Ordinal)),
    ];

    public static Gen<QuerySpec> Generator { get; } = Tree(2);

    // Every order ends with the unique ID, so that there is only one right answer.
    private static readonly (string Name, SortField[] Fields, Func<IEnumerable<ModelDocument>, IEnumerable<ModelDocument>> Sort)[] Orders =
    [
        ("id", [SortField.String("id")], static found => found.OrderBy(static document => document.Id, StringComparer.Ordinal)),
        ("price, id descending", [SortField.Numeric("price"), SortField.String("id", descending: true)],
            static found => found.OrderBy(static document => document.Price).ThenByDescending(static document => document.Id, StringComparer.Ordinal)),
        ("category descending, price, id", [SortField.String("category", descending: true), SortField.Numeric("price"), SortField.String("id")],
            static found => found.OrderByDescending(static document => document.Category, StringComparer.Ordinal).ThenBy(static document => document.Price)
                .ThenBy(static document => document.Id, StringComparer.Ordinal)),
    ];

    public void AssertSameAnswers(IndexSearcher searcher, IReadOnlyCollection<ModelDocument> documents)
    {
        ModelDocument[] expected = [.. documents.Where(Matches).OrderBy(static document => document.Id, StringComparer.Ordinal)];
        string[] ids = [.. expected.Select(static document => document.Id)];

        // By score.
        var all = searcher.Search(Create(), documents.Count + 1, CancellationToken.None);
        Same("search", ids, Ids(searcher, all).Order(StringComparer.Ordinal));
        Same("total", [ids.Length], [all.TotalHits]);
        Same("count", [ids.Length], [searcher.Count(Create())]);
        Same("stream", ids, searcher.SearchStreaming(Create()).Select(hit => Id(searcher, hit)).Order(StringComparer.Ordinal));
        for (int size = 1; size <= 3; size += 2)
        {
            var page = searcher.Search(Create(), size, CancellationToken.None);
            Same($"first {size}", all.ScoreDocs.Take(size), page.ScoreDocs);
            Same($"total of the first {size}", [ids.Length], [page.TotalHits]);
        }

        // Sorted, at once and page by page.
        foreach (var (name, fields, sort) in Orders)
        {
            string[] sorted = [.. sort(expected).Select(static document => document.Id)];
            Same($"by {name}", sorted, Ids(searcher, searcher.Search(Create(), documents.Count + 1, fields)));
            var paged = new List<string>();
            var page = searcher.Search(Create(), 2, fields);
            while (page.ScoreDocs.Length > 0 && paged.Count <= ids.Length)
            {
                Same($"total of a page by {name}", [ids.Length], [page.TotalHits]);
                paged.AddRange(Ids(searcher, page));
                page = searcher.SearchAfter(page.ScoreDocs[^1], Create(), 2, fields);
            }

            Same($"pages by {name}", sorted, paged);
        }

        var facets = searcher.SearchWithFacets(Create(), 1, "category").Facets;
        Same("facets", expected.GroupBy(static document => document.Category).Select(static group => (group.Key, group.Count())).OrderByDescending(static bucket => bucket.Item2)
            .ThenBy(static bucket => bucket.Key, StringComparer.Ordinal), facets.SelectMany(static facet => facet.Buckets).Select(static bucket => (bucket.Value, bucket.Count)));

        // Completions of "a" to "z", from the documents that match.
        foreach (string prefix in (string[])["al", "b", "up", "doc", "x"])
        {
            Same($"completions of {prefix}", expected.SelectMany(static document => document.Body.Split(' ').Distinct()).Where(word => word.StartsWith(prefix, StringComparison.Ordinal))
                .GroupBy(static word => word).Select(static group => (group.Key, group.Count())).OrderByDescending(static word => word.Item2).ThenBy(static word => word.Key, StringComparer.Ordinal),
                searcher.Suggest(prefix, "body", 10, new WhitespaceAnalyser(), Create()));
        }

        if (Marks is not null)
        {
            var highlighter = new Highlighter("[", "]", new WhitespaceAnalyser());
            foreach (var document in documents)
            {
                Same($"highlights of {document.Id}", [string.Join(' ', document.Body.Split(' ').Select(word => Marks(word) ? $"[{word}]" : word))],
                    [highlighter.GetBestFragment(document.Body, Create())]);
            }
        }
    }

    public override string ToString() => Name;

    private void Same<T>(string answer, IEnumerable<T> expected, IEnumerable<T> actual)
    {
        T[] wanted = [.. expected], found = [.. actual];
        Assert.True(wanted.SequenceEqual(found), $"{Name}: {answer}\nExpected: {string.Join(", ", wanted)}\nActual:   {string.Join(", ", found)}");
    }

    private static IEnumerable<string> Ids(IndexSearcher searcher, TopDocs hits) => hits.ScoreDocs.Select(hit => Id(searcher, hit));

    private static string Id(IndexSearcher searcher, ScoreDoc hit) => searcher.GetStoredFields(hit.DocId)["id"][0];

    /// <summary>A query for words of the body, which matches the documents that have one of them.</summary>
    private static QuerySpec Words(string name, Func<Query> create, Func<string, bool> marks)
        => new(name, create, document => document.Body.Split(' ').Any(marks), marks);

    private static Gen<QuerySpec> Tree(int depth)
    {
        var leaf = Gen.Elements(Leaves);
        if (depth == 0)
            return leaf;
        var inner = Tree(depth - 1);
        var clause = from occur in Gen.Elements(Occur.Must, Occur.Should, Occur.MustNot)
                     from query in inner
                     select (Occur: occur, Query: query);
        return Gen.Frequency(
            (3, leaf),
            (5, from clauses in Gen.Choose(1, 4).SelectMany(count => Gen.ArrayOf(clause, count))
                from atLeast in Gen.Choose(0, 2)
                select Combined(clauses, atLeast)),
            (1, inner.Select(static query => query with { Name = $"constant({query.Name})", Create = () => new ConstantScoreQuery(query.Create(), 2f) })),
            (1, inner.Select(static query => query with { Name = $"by price({query.Name})", Create = () => new FunctionScoreQuery(query.Create(), "price", ScoreMode.Sum) })),
            (1, Gen.ArrayOf(inner, 2).Select(static queries => new QuerySpec($"best of({queries[0].Name}; {queries[1].Name})",
                () => new DisjunctionMaxQuery(0.3f).Add(queries[0].Create()).Add(queries[1].Create()),
                document => queries.Any(query => query.Matches(document)), AnyMarks(queries)))));
    }

    private static QuerySpec Combined((Occur Occur, QuerySpec Query)[] clauses, int atLeast)
    {
        QuerySpec[] With(Occur occur) => [.. clauses.Where(clause => clause.Occur == occur).Select(static clause => clause.Query)];
        QuerySpec[] must = With(Occur.Must), should = With(Occur.Should), mustNot = With(Occur.MustNot);
        // Clauses that only exclude match nothing, and optional clauses are needed when nothing is required.
        int needed = Math.Max(atLeast, must.Length == 0 ? 1 : 0);
        string name = string.Join(' ', clauses.Select(static clause => $"{clause.Occur switch { Occur.Must => "+", Occur.MustNot => "-", _ => "" }}({clause.Query.Name})"));
        return new QuerySpec(
            atLeast == 0 ? name : $"{name} at least {atLeast.ToString(CultureInfo.InvariantCulture)}",
            () =>
            {
                var builder = new BooleanQuery.Builder().SetMinimumNumberShouldMatch(atLeast);
                foreach (var (occur, query) in clauses)
                    builder.Add(query.Create(), occur);
                return builder.Build();
            },
            document => must.All(query => query.Matches(document)) && !mustNot.Any(query => query.Matches(document))
                && should.Count(query => query.Matches(document)) >= needed,
            AnyMarks([.. must, .. should]));
    }

    private static Func<string, bool>? AnyMarks(QuerySpec[] queries)
        => queries.All(static query => query.Marks is not null) ? word => queries.Any(query => query.Marks!(word)) : null;
}
