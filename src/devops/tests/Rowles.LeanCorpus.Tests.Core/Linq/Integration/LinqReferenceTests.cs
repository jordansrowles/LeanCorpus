using System.Collections.Frozen;
using System.Globalization;
using System.Linq.Expressions;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Linq;
using Rowles.LeanCorpus.Mapping;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Linq;

/// <summary>
/// Runs each query twice, against an index and against the same documents in a list, and compares the answers.
/// A query that the provider cannot answer has to be refused, never answered differently.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Linq)]
[Scope(TestScope.Mutation)]
public sealed class LinqReferenceTests : IClassFixture<LinqReferenceTests.Shelf>
{
    private readonly Shelf _shelf;

    public LinqReferenceTests(Shelf shelf) => _shelf = shelf;

    private IQueryable<Book> Index => _shelf.Index;
    private IQueryable<Book> List => _shelf.List;

    #region Predicates

    public static TheoryData<string> PredicateNames => new(Predicates.Keys);

    private static readonly decimal[] Costs = [0, 1.234567890123456789m, 1.3m, 2.345678901234567891m, 3.456789012345678912m, 4];
    private static readonly int s_two = 2;
    private static readonly double s_twoAndAHalf = 2.5;
    private static readonly long s_long = 3;
    private static readonly string s_status = "draft";
    private static readonly decimal s_cost = Costs[3];
    private static readonly List<decimal> s_costs = [Costs[1], Costs[4]];
    private static readonly List<Binding> s_bindings = [Binding.Paper, Binding.Cloth];
    private static readonly DateOnly s_day = new(2026, 3, 4);
    private static readonly List<DateOnly> s_days = [new(2026, 3, 2), new(2026, 3, 5)];
    private static readonly TimeOnly s_opens = new(9, 3);
    private static readonly DateTimeOffset s_added = new(2026, 3, 1, 12, 0, 5, TimeSpan.Zero);
    private static readonly DateTimeOffset s_addedAndABit = s_added.AddMilliseconds(250);
    private static readonly DateTimeOffset s_addedElsewhere = s_added.ToOffset(TimeSpan.FromHours(5));
    private static readonly int[] s_years = [2001, 2004];
    private static readonly List<int> s_yearList = [2001, 2004];
    private static readonly HashSet<int> s_yearSet = [2001, 2004];
    private static readonly List<long> s_ids = [3, 5, long.MaxValue];
    private static readonly List<double> s_prices = [2.5, 3];
    private static readonly List<string> s_statuses = ["draft", "sold"];
    private static readonly List<string> s_none = [];

    private static readonly Dictionary<string, Expression<Func<Book, bool>>> Predicates = new()
    {
        ["equal"] = book => book.Status == "draft",
        ["equal, value first"] = book => "draft" == book.Status,
        ["equal, captured"] = book => book.Status == s_status,
        ["not equal"] = book => book.Status != "draft",
        ["not"] = book => !(book.Status == "draft"),
        ["not not"] = book => !!(book.Status == "draft"), // NOSONAR: S2761, the predicate under test.
        ["number equal"] = book => book.Year == 2003,
        ["number not equal"] = book => book.Year != 2003,
        ["greater"] = book => book.Year > 2003,
        ["greater, value first"] = book => 2003 < book.Year,
        ["at least"] = book => book.Year >= 2003,
        ["at least, value first"] = book => 2003 <= book.Year,
        ["less"] = book => book.Year < 2003,
        ["less, value first"] = book => 2003 > book.Year,
        ["at most"] = book => book.Year <= 2003,
        ["at most, value first"] = book => 2003 >= book.Year,
        ["price over a double"] = book => book.Price > 2.5,
        ["price over a captured double"] = book => book.Price > s_twoAndAHalf,
        ["price over a captured int"] = book => book.Price > s_two,
        ["price under a captured int"] = book => book.Price < s_two,
        ["price over a truncated value"] = book => book.Price > (int)s_twoAndAHalf,
        ["price under a value first"] = book => 2.5 > book.Price,
        ["price not over"] = book => !(book.Price > 2.5),
        ["price over NaN"] = book => book.Price > double.NaN, // NOSONAR: S2688, the predicate under test.
        ["price over the largest"] = book => book.Price > double.MaxValue,
        ["price under the smallest"] = book => book.Price < double.MinValue,
        ["id over"] = book => book.Id > 7,
        ["id over a captured value"] = book => book.Id > s_long,
        ["id under, value first"] = book => 7 > book.Id,
        ["id over the largest"] = book => book.Id > long.MaxValue,
        ["id under the smallest"] = book => book.Id < long.MinValue,
        ["id at least the largest"] = book => book.Id >= long.MaxValue,
        ["id at most the smallest"] = book => book.Id <= long.MinValue,
        ["id equal"] = book => book.Id == 7,
        ["and"] = book => book.Status == "draft" && book.Year > 2003,
        ["or"] = book => book.Status == "draft" || book.Year > 2003,
        ["or with not"] = book => book.Status != "draft" || book.Year > 2003,
        ["and with not"] = book => book.Status != "draft" && book.Year != 2003,
        ["not and"] = book => !(book.Status == "draft" && book.Year > 2003),
        ["not or"] = book => !(book.Status == "draft" || book.Year > 2003),
        ["window"] = book => book.Price > 1 && book.Price <= 3,
        ["contains"] = book => book.Code.Contains("b"),
        ["contains, ordinal"] = book => book.Code.Contains("b", StringComparison.Ordinal),
        ["contains character"] = book => book.Code.Contains('b'),
        ["contains star"] = book => book.Code.Contains("*"),
        ["contains question mark"] = book => book.Code.Contains("?"),
        ["contains backslash"] = book => book.Code.Contains("\\"),
        ["contains nothing"] = book => book.Code.Contains(""),
        ["starts with"] = book => book.Code.StartsWith("a"),
        ["starts with star"] = book => book.Code.StartsWith("*"),
        ["starts with, ordinal"] = book => book.Code.StartsWith("a", StringComparison.Ordinal),
        ["ends with"] = book => book.Code.EndsWith("b"),
        ["ends with question mark"] = book => book.Code.EndsWith("?"),
        ["ends with backslash"] = book => book.Code.EndsWith("\\"),
        ["ends with star, ordinal"] = book => book.Code.EndsWith("*", StringComparison.Ordinal),
        ["equal with pattern"] = book => book.Code == "a*b",
        ["in an array"] = book => new[] { "draft", "sold" }.Contains(book.Status),
        ["numbers in an array"] = book => s_years.Contains(book.Year),
        ["numbers in a list"] = book => s_yearList.Contains(book.Year),
        ["numbers in a set"] = book => s_yearSet.Contains(book.Year),
        ["ids in a list"] = book => s_ids.Contains(book.Id),
        ["prices in a list"] = book => s_prices.Contains(book.Price),
        ["text in a list"] = book => s_statuses.Contains(book.Status),
        ["in an empty list"] = book => s_none.Contains(book.Status),
        ["tags contain"] = book => book.Tags.Contains("red"),
        ["tags do not contain"] = book => !book.Tags.Contains("red"),
        ["marks contain"] = book => book.Marks.Contains(3),
        ["marks do not contain"] = book => !book.Marks.Contains(3),
        ["year over a fraction"] = book => book.Year > 2003.5,
        ["year equal to a fraction"] = book => book.Year == 2003.5, // NOSONAR: S1244, the predicate under test.
        ["year over a long"] = book => book.Year > s_long,
        ["copies over a fraction"] = book => book.Copies > 2.5,
        ["copies at least a fraction"] = book => book.Copies >= 2.5,
        ["copies under a fraction"] = book => book.Copies < 2.5,
        ["copies at most a fraction"] = book => book.Copies <= 2.5,
        ["copies under a negative fraction"] = book => book.Copies < -0.5,
        ["copies equal to a fraction"] = book => book.Copies == 2.5, // NOSONAR: S1244, the predicate under test.
        ["copies not equal to a fraction"] = book => book.Copies != 2.5, // NOSONAR: S1244, the predicate under test.
        ["copies over a huge number"] = book => book.Copies > 1e300,
        ["copies under a huge number"] = book => book.Copies < 1e300,
        ["copies over a hugely negative number"] = book => book.Copies > -1e300,
        ["copies under NaN"] = book => book.Copies < double.NaN, // NOSONAR: S2688, the predicate under test.
        ["copies not equal to NaN"] = book => book.Copies != double.NaN, // NOSONAR: S2688, S1244, the predicate under test.
        ["copies over a decimal"] = book => book.Copies > 1.5m,
        ["discount equal"] = book => book.Discount == 0,
        ["discount not equal"] = book => book.Discount != 0,
        ["discount over"] = book => book.Discount > 0,
        ["discount not over"] = book => !(book.Discount > 0),
        ["price not equal to NaN"] = book => book.Price != double.NaN, // NOSONAR: S2688, S1244, the predicate under test.
        ["price equal to zero"] = book => book.Price == 0,
        ["price at least the smallest"] = book => book.Price >= double.MinValue,
        ["cost equal, 19 digits"] = book => book.Cost == s_cost,
        ["cost not equal, 19 digits"] = book => book.Cost != s_cost,
        ["cost over, 19 digits"] = book => book.Cost > s_cost,
        ["cost at most, 19 digits"] = book => book.Cost <= s_cost,
        ["costs in a list, 19 digits"] = book => s_costs.Contains(book.Cost),
        ["binding equal"] = book => book.Binding == Binding.Cloth,
        ["binding not equal"] = book => book.Binding != Binding.Cloth,
        ["bindings in a list"] = book => s_bindings.Contains(book.Binding),
        ["day equal"] = book => book.Day == s_day,
        ["day not equal"] = book => book.Day != s_day,
        ["day after"] = book => book.Day > s_day,
        ["days in a list"] = book => s_days.Contains(book.Day),
        ["opens before"] = book => book.Opens < s_opens,
        ["added at"] = book => book.Added == s_added,
        ["added after"] = book => book.Added > s_added,
        ["added after part of a second"] = book => book.Added > s_addedAndABit,
        ["added at least part of a second"] = book => book.Added >= s_addedAndABit,
        ["added before part of a second"] = book => book.Added < s_addedAndABit,
        ["added at most part of a second"] = book => book.Added <= s_addedAndABit,
        ["added at part of a second"] = book => book.Added == s_addedAndABit,
        ["added in another time zone"] = book => book.Added == s_addedElsewhere,
    };

    [Theory(DisplayName = "LINQ reference: A predicate finds the same documents as in memory")]
    [MemberData(nameof(PredicateNames))]
    public void Predicate_FindsTheSameDocuments(string name)
    {
        var predicate = Predicates[name];
        long[] expected = [.. List.Where(predicate).Select(book => book.Id).Order()];

        Assert.Equal(expected, Index.Where(predicate).AsEnumerable().Select(book => book.Id).Order());
        Assert.Equal(expected.Length, Index.Count(predicate));
        Assert.Equal(expected.Length, Index.Where(predicate).LongCount());
        Assert.Equal(expected.Length > 0, Index.Any(predicate));
    }

    #endregion

    #region Sequences

    [Fact(DisplayName = "LINQ reference: Random chains of operators give the same answers as in memory")]
    public void RandomChains_GiveTheSameAnswers()
    {
        var random = new Random(20261224); // NOSONAR: S2245, repeatable test data, not security.
        string[] names = [.. Predicates.Keys];
        for (int round = 0; round < 1_500; round++)
        {
            var steps = new List<(string Name, Func<IQueryable<Book>, IQueryable<Book>> Apply)>();
            for (int filter = random.Next(3); filter > 0; filter--)
            {
                string name = names[random.Next(names.Length)];
                steps.Add(($"Where({name})", source => source.Where(Predicates[name])));
            }

            steps.Insert(random.Next(steps.Count + 1), Order(random));
            for (int window = random.Next(4); window > 0; window--)
            {
                int count = random.Next(-1, 9);
                steps.Add(random.Next(2) == 0
                    ? ($"Skip({count})", source => source.Skip(count))
                    : ($"Take({count})", source => source.Take(count)));
            }

            var index = steps.Aggregate(Index, (source, step) => step.Apply(source));
            var list = steps.Aggregate(List, (source, step) => step.Apply(source));
            string description = string.Join('.', steps.Select(step => step.Name));

            Same(description, () => list.ToList().Select(book => book.Id).ToArray(), () => index.ToList().Select(book => book.Id).ToArray());
            Same(description + ".Select(Id)", () => list.Select(book => book.Id).ToArray(), () => index.Select(book => book.Id).ToArray());
            Same(description + ".Count", () => list.Count(), () => index.Count());
            Same(description + ".LongCount", () => list.LongCount(), () => index.LongCount());
            Same(description + ".Any", () => list.Any(), () => index.Any());
            Same(description + ".First", () => list.First().Id, () => index.First().Id);
            Same(description + ".FirstOrDefault", () => list.FirstOrDefault()?.Id, () => index.FirstOrDefault()?.Id);
            Same(description + ".Last", () => list.Last().Id, () => index.Last().Id);
            Same(description + ".LastOrDefault", () => list.LastOrDefault()?.Id, () => index.LastOrDefault()?.Id);
            Same(description + ".Single", () => list.Single().Id, () => index.Single().Id);
            Same(description + ".SingleOrDefault", () => list.SingleOrDefault()?.Id, () => index.SingleOrDefault()?.Id);
            int position = random.Next(-1, 6);
            Same($"{description}.ElementAt({position})", () => list.ElementAt(position).Id, () => index.ElementAt(position).Id);
            Same($"{description}.ElementAtOrDefault({position})", () => list.ElementAtOrDefault(position)?.Id, () => index.ElementAtOrDefault(position)?.Id);
        }
    }

    /// <summary>Every order ends with the unique number, so that the answer is fixed.</summary>
    private static (string, Func<IQueryable<Book>, IQueryable<Book>>) Order(Random random) => random.Next(13) switch
    {
        0 => ("OrderBy(Id)", source => source.OrderBy(book => book.Id)),
        1 => ("OrderByDescending(Id)", source => source.OrderByDescending(book => book.Id)),
        2 => ("OrderBy(Year).ThenByDescending(Id)", source => source.OrderBy(book => book.Year).ThenByDescending(book => book.Id)),
        3 => ("OrderByDescending(Status).ThenBy(Year).ThenBy(Id)", source => source.OrderByDescending(book => book.Status, StringComparer.Ordinal).ThenBy(book => book.Year).ThenBy(book => book.Id)),
        5 => ("OrderBy(Discount).ThenBy(Id)", source => source.OrderBy(book => book.Discount).ThenBy(book => book.Id)),
        6 => ("OrderByDescending(Discount).ThenBy(Id)", source => source.OrderByDescending(book => book.Discount).ThenBy(book => book.Id)),
        7 => ("OrderByDescending(Copies).ThenByDescending(Day).ThenBy(Id)", source => source.OrderByDescending(book => book.Copies).ThenByDescending(book => book.Day).ThenBy(book => book.Id)),
        8 => ("OrderBy(Loans).ThenBy(Id)", source => source.OrderBy(book => book.Loans).ThenBy(book => book.Id)),
        9 => ("OrderByDescending(Loans).ThenBy(Id)", source => source.OrderByDescending(book => book.Loans).ThenBy(book => book.Id)),
        10 => ("OrderBy(Borrower).ThenBy(Id)", source => source.OrderBy(book => book.Borrower, StringComparer.Ordinal).ThenBy(book => book.Id)),
        11 => ("OrderByDescending(Borrower).ThenByDescending(Loans).ThenBy(Id)", source => source.OrderByDescending(book => book.Borrower, StringComparer.Ordinal).ThenByDescending(book => book.Loans).ThenBy(book => book.Id)),
        4 => ("OrderBy(Id).OrderBy(Year)", source => source.OrderBy(book => book.Id).OrderBy(book => book.Year)),
        _ => ("OrderBy(Status).OrderByDescending(Year).ThenBy(Id)", source => source.OrderBy(book => book.Status, StringComparer.Ordinal).OrderByDescending(book => book.Year).ThenBy(book => book.Id)),
    };

    [Fact(DisplayName = "LINQ reference: Single results use their own predicate and default")]
    public void SingleResults_UsePredicateAndDefault()
    {
        var fallback = new Book { Id = -1 };
        var index = Index.OrderBy(book => book.Id);
        var list = List.OrderBy(book => book.Id);

        Same("First", () => list.First(book => book.Status == "sold").Id, () => index.First(book => book.Status == "sold").Id);
        Same("First none", () => list.First(book => book.Status == "none").Id, () => index.First(book => book.Status == "none").Id);
        Same("FirstOrDefault", () => list.FirstOrDefault(book => book.Year == 2004)?.Id, () => index.FirstOrDefault(book => book.Year == 2004)?.Id);
        Same("Last", () => list.Last(book => book.Status == "sold").Id, () => index.Last(book => book.Status == "sold").Id);
        Same("LastOrDefault", () => list.LastOrDefault(book => book.Status == "none")?.Id, () => index.LastOrDefault(book => book.Status == "none")?.Id);
        Same("Single", () => list.Single(book => book.Id == 7).Id, () => index.Single(book => book.Id == 7).Id);
        Same("Single many", () => list.Single(book => book.Status == "sold").Id, () => index.Single(book => book.Status == "sold").Id);
        Same("SingleOrDefault", () => list.SingleOrDefault(book => book.Id == 7)?.Id, () => index.SingleOrDefault(book => book.Id == 7)?.Id);
        Same("Any after projection", () => list.Select(book => book.Status).Any(status => status == "sold"), () => index.Select(book => book.Status).Any(status => status == "sold"));

        Assert.Same(fallback, index.FirstOrDefault(book => book.Status == "none", fallback));
        Assert.Same(fallback, index.Where(book => book.Status == "none").FirstOrDefault(fallback));
        Assert.Same(fallback, index.LastOrDefault(book => book.Status == "none", fallback));
        Assert.Same(fallback, index.Where(book => book.Status == "none").LastOrDefault(fallback));
        Assert.Same(fallback, index.SingleOrDefault(book => book.Status == "none", fallback));
        Assert.Same(fallback, index.Where(book => book.Status == "none").SingleOrDefault(fallback));
        Assert.Equal(7, index.FirstOrDefault(book => book.Id == 7, fallback).Id); // NOSONAR: S2259, the fallback is not null.
        Assert.Equal(-1, index.Where(book => book.Status == "none").Select(book => book.Year).FirstOrDefault(-1));
    }

    [Fact(DisplayName = "LINQ reference: More than 10,000 documents are all returned")]
    public void ManyDocuments_AreAllReturned()
    {
        const int Count = 10_050;
        using var shelf = new Shelf(Enumerable.Range(0, Count).Select(id => new Book { Id = id, Status = "one", Code = "a", Year = 2000, Added = DateTimeOffset.UnixEpoch }));
        var ordered = shelf.Index.OrderBy(book => book.Id);

        Assert.Equal(Enumerable.Range(0, Count).Select(id => (long)id), ordered.Select(book => book.Id).ToList());
        Assert.Equal(Count, shelf.Index.ToList().Count);
        Assert.Equal(Count, shelf.Index.Where(book => book.Status == "one").AsEnumerable().Select(book => book.Id).Distinct().Count());
        Assert.Equal([10_000L, 10_001L], ordered.Skip(10_000).Take(2).Select(book => book.Id).ToList());
        Assert.Equal(Count - 1, ordered.Last().Id);
        Assert.Equal(10_049, ordered.ElementAt(10_049).Id);
        Assert.Equal(49, ordered.Skip(10_001).Count());
        Assert.Equal(Count - 1, ordered.Take(int.MaxValue).Skip(1).Take(int.MaxValue).Count());
    }

    [Fact(DisplayName = "LINQ reference: Documents come back whole, with their binary fields")]
    public void Documents_ComeBackWhole()
        => Assert.Equal(
            List.OrderBy(book => book.Id).AsEnumerable().Select(Describe),
            Index.OrderBy(book => book.Id).AsEnumerable().Select(Describe));

    private static string Describe(Book book)
        => FormattableString.Invariant($"{book.Id} {book.Status} {book.Code} {book.Year} {book.Price} {book.Discount} {book.Copies} {book.Loans} {book.Borrower ?? "nobody"} {book.Day} {book.Opens} {book.Added:O} {Convert.ToHexString(book.Cover)}");

    [Fact(DisplayName = "LINQ reference: A value captured in an outer scope can be used")]
    public void OuterScopeValue_CanBeUsed()
    {
        int year = 2003;
        for (int i = 0; i < 2; i++)
        {
            string status = i == 0 ? "draft" : "sold";
            Same(status, () => List.Count(book => book.Year == year && book.Status == status), () => Index.Count(book => book.Year == year && book.Status == status));
        }
    }

    #endregion

    #region Projections

    private sealed record Summary(string Title, int Year);

    [Fact(DisplayName = "LINQ reference: Projections give the same values as in memory")]
    public void Projections_GiveTheSameValues()
    {
        var index = Index.OrderBy(book => book.Id);
        var list = List.OrderBy(book => book.Id);

        Same("record", () => list.Select(book => new Summary(book.Code, book.Year)).ToArray(), () => index.Select(book => new Summary(book.Code, book.Year)).ToArray());
        Same("anonymous", () => list.Select(book => new { book.Code, Half = book.Year / 2 }).ToArray(), () => index.Select(book => new { book.Code, Half = book.Year / 2 }).ToArray());
        Same("nullable", () => list.Select(book => book.Year > 2003 ? (int?)book.Year : null).ToArray(), () => index.Select(book => book.Year > 2003 ? (int?)book.Year : null).ToArray());
        Same("enum", () => list.Select(book => (DayOfWeek)(book.Year % 7)).ToArray(), () => index.Select(book => (DayOfWeek)(book.Year % 7)).ToArray());
        Same("chained", () => list.Select(book => book.Code).Select(code => code.Length).ToArray(), () => index.Select(book => book.Code).Select(code => code.Length).ToArray());
        Same("chained thrice", () => list.Select(book => new { book.Year }).Select(item => item.Year + 1).Select(year => $"{year}").ToArray(), () => index.Select(book => new { book.Year }).Select(item => item.Year + 1).Select(year => $"{year}").ToArray());
        Same("same type", () => list.Select(book => new Book { Id = book.Id, Code = "hidden" }).ToArray().Select(book => $"{book.Id} {book.Code} {book.Status}").ToArray(), () => index.Select(book => new Book { Id = book.Id, Code = "hidden" }).ToArray().Select(book => $"{book.Id} {book.Code} {book.Status}").ToArray());
        Same("same type, first", () => list.Select(book => new Book { Code = "hidden" }).First().Code, () => index.Select(book => new Book { Code = "hidden" }).First().Code);
        Same("same type, page", () => list.Select(book => new Book { Code = "hidden" }).Take(1).ToArray()[0].Code, () => index.Select(book => new Book { Code = "hidden" }).Take(1).ToArray()[0].Code);
        Same("identity", () => list.Select(book => book).Select(book => book.Id).ToArray(), () => index.Select(book => book).Select(book => book.Id).ToArray());
        Same("record, first", () => list.Select(book => new Summary(book.Code, book.Year)).First(), () => index.Select(book => new Summary(book.Code, book.Year)).First());
        Same("record, page", () => list.Select(book => new Summary(book.Code, book.Year)).Skip(2).Take(3).ToArray(), () => index.Select(book => new Summary(book.Code, book.Year)).Skip(2).Take(3).ToArray());
    }

    [Fact(DisplayName = "LINQ reference: A filter or order after a projection uses the projected values")]
    public void FilterAndOrder_AfterProjection_UseTheProjectedValues()
    {
        var index = Index.OrderBy(book => book.Id);
        var list = List.OrderBy(book => book.Id);

        // The projection gives the code the name of another mapped field.
        Same("renamed", () => list.Select(book => new { Status = book.Code, book.Id }).Where(item => item.Status == "ab").Select(item => item.Id).ToArray(),
            () => index.Select(book => new { Status = book.Code, book.Id }).Where(item => item.Status == "ab").Select(item => item.Id).ToArray());
        Same("text", () => list.Select(book => book.Code).Where(code => code.StartsWith("a")).ToArray(), () => index.Select(book => book.Code).Where(code => code.StartsWith("a")).ToArray());
        Same("number", () => list.Select(book => book.Year).Where(year => year > 2002).ToArray(), () => index.Select(book => book.Year).Where(year => year > 2002).ToArray());
        Same("counted", () => list.Select(book => book.Year).Count(year => year > 2002), () => index.Select(book => book.Year).Count(year => year > 2002));
        Same("ordered", () => list.Select(book => new { Key = book.Id }).OrderByDescending(item => item.Key).ToArray(), () => index.Select(book => new { Key = book.Id }).OrderByDescending(item => item.Key).ToArray());
    }

    #endregion

    #region Refusals

    public static TheoryData<string> RefusalNames => new(Refusals.Keys);

    private static readonly Dictionary<string, Func<IQueryable<Book>, object?>> Refusals = new()
    {
        ["Distinct"] = books => books.Distinct().ToList(),
        ["Reverse"] = books => books.Reverse().ToList(),
        ["Concat"] = books => books.Concat(books).ToList(),
        ["Union"] = books => books.Union(books).ToList(),
        ["Except"] = books => books.Except(books).ToList(),
        ["Append"] = books => books.Append(new Book()).ToList(),
        ["TakeWhile"] = books => books.TakeWhile(book => book.Year == 1).ToList(),
        ["SkipWhile"] = books => books.SkipWhile(book => book.Year == 1).ToList(),
        ["TakeLast"] = books => books.TakeLast(1).ToList(),
        ["SkipLast"] = books => books.SkipLast(1).ToList(),
        ["DistinctBy"] = books => books.DistinctBy(book => book.Status).ToList(),
        ["GroupBy"] = books => books.GroupBy(book => book.Status).ToList(),
        ["SelectMany"] = books => books.SelectMany(book => book.Tags).ToList(),
        ["OfType"] = books => books.OfType<Book>().ToList(),
        ["Cast"] = books => books.Cast<object>().ToList(),
        ["DefaultIfEmpty"] = books => books.DefaultIfEmpty().ToList(),
        ["Distinct, counted"] = books => books.Distinct().Count(),
        ["Distinct, first"] = books => books.Distinct().First(),
        ["Distinct of a projection"] = books => books.Select(book => book.Status).Distinct().ToList(),
        ["Distinct and Take"] = books => books.Distinct().Take(3).ToList(),
        ["Sum"] = books => books.Sum(book => book.Year),
        ["Max"] = books => books.Max(book => book.Year),
        ["All"] = books => books.All(book => book.Year > 0),
        ["Contains"] = books => books.Contains(new Book()),
        ["Take range"] = books => books.Take(1..2).ToList(),
        ["ElementAt from the end"] = books => books.ElementAt(^1),
        ["Where with a position"] = books => books.Where((_, position) => position > 1).ToList(),
        ["Select with a position"] = books => books.Select((book, position) => position).ToList(),
        ["Where after Take"] = books => books.Take(3).Where(book => book.Year > 2003).ToList(),
        ["Where after Skip"] = books => books.Skip(3).Where(book => book.Year > 2003).ToList(),
        ["Count of a page with a predicate"] = books => books.Take(3).Count(book => book.Year > 2003),
        ["First of a page with a predicate"] = books => books.Skip(1).First(book => book.Year > 2003),
        ["Order after Take"] = books => books.Take(3).OrderBy(book => book.Year).ToList(),
        ["Order with a comparer"] = books => books.OrderBy(book => book.Status, StringComparer.OrdinalIgnoreCase).ToList(),
        ["Then by with a comparer"] = books => books.OrderBy(book => book.Year).ThenBy(book => book.Status, StringComparer.OrdinalIgnoreCase).ToList(),
        ["Contains ignoring case"] = books => books.Where(book => book.Code.Contains("B", StringComparison.OrdinalIgnoreCase)).ToList(),
        ["StartsWith ignoring case"] = books => books.Where(book => book.Code.StartsWith("A", StringComparison.OrdinalIgnoreCase)).ToList(),
        ["EndsWith ignoring case"] = books => books.Where(book => book.Code.EndsWith("B", true, null)).ToList(),
        ["Text contains the field"] = books => books.Where(book => "draft sold".Contains(book.Status)).ToList(),
        ["Null number"] = books => books.Where(book => book.Discount == null).ToList(),
        ["Not null number"] = books => books.Where(book => book.Discount != null).ToList(),
        ["Null text"] = books => books.Where(book => book.Status == null).ToList(),
        ["Field of another object"] = books => books.Where(book => s_other.Status == book.Status).ToList(),
        ["Nested field with a mapped name"] = books => books.Where(book => book.Sequel!.Status == "draft").ToList(),
        ["A choice stored as text"] = books => books.Where(book => book.Lent == Binding.Cloth).ToList(),
        ["A number stored as text"] = books => books.Where(book => book.Weight == 1.5m).ToList(),
        ["A list with a missing value"] = books => books.Where(book => s_withNull.Contains(book.Discount)).ToList(),
        ["A set that ignores case"] = books => books.Where(book => s_ignoringCase.Contains(book.Status)).ToList(),
        ["Whole numbers with a comparer of their own"] = books => books.Where(book => s_sameParity.Contains(book.Id)).ToList(),
        ["Frozen numbers with a comparer of their own"] = books => books.Where(book => s_sameParity.ToFrozenSet(s_sameParity.Comparer).Contains(book.Id)).ToList(),
        ["A cast that changes the number"] = books => books.Where(book => (int)book.Price == 2).ToList(),
        ["A long compared as a double"] = books => books.Where(book => book.Id > 2.5).ToList(),
        ["Another query"] = books => books.Where(book => books.Any()).ToList(),
        ["Two fields"] = books => books.Where(book => book.Status == book.Code).ToList(),
        ["Filter on a computed value"] = books => books.Select(book => book.Year + 1).Where(year => year == 2004).ToList(),
    };

    private static readonly List<double?> s_withNull = [0, null];
    private static readonly HashSet<string> s_ignoringCase = new(StringComparer.OrdinalIgnoreCase) { "DRAFT" };
    private static readonly HashSet<long> s_sameParity = new(EqualityComparer<long>.Create(static (a, b) => a % 2 == b % 2, static a => (int)(a % 2))) { 1 };
    private static readonly Book s_other = new() { Status = "draft" };

    [Theory(DisplayName = "LINQ reference: An operator that cannot be answered is refused, not ignored")]
    [MemberData(nameof(RefusalNames))]
    public void Unsupported_IsRefused(string name)
        => Assert.Throws<NotSupportedException>(() => Refusals[name](Index.Where(book => book.Status == "draft")));

    [Fact(DisplayName = "LINQ reference: An index kept in the order asked for gives whole pages")]
    public void IndexInTheOrderAskedFor_GivesWholePages()
    {
        using var shelf = new Shelf(_shelf.Books, new IndexSort(SortField.Int64("id")));
        foreach (var options in new[] { null, SearchOptions.WithTimeout(TimeSpan.FromMinutes(5)) })
        {
            var sold = shelf.Open(options).Where(book => book.Status == "sold").OrderBy(book => book.Id);
            var expected = List.Where(book => book.Status == "sold").OrderBy(book => book.Id);
            Assert.Equal(expected.Take(3).Select(book => book.Id), sold.Take(3).Select(book => book.Id).ToList());
            Assert.Equal(expected.Select(book => book.Id), sold.Select(book => book.Id).ToList());
            Assert.Equal(expected.Last().Id, sold.Last().Id);
        }
    }

    [Fact(DisplayName = "LINQ reference: A cancelled query throws instead of returning part of the answer")]
    public void Cancelled_Throws()
    {
        using var cancellation = new CancellationTokenSource();
        var books = _shelf.Open(new SearchOptions { CancellationToken = cancellation.Token });
        Assert.Equal(List.Count(), books.Count());
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => books.ToList());
        Assert.Throws<OperationCanceledException>(() => books.Select(book => book.Id).ToList());
        Assert.Throws<OperationCanceledException>(() => books.OrderBy(book => book.Id).First());
        Assert.Throws<OperationCanceledException>(() => books.Count());
        Assert.Throws<OperationCanceledException>(() => books.Any());
        Assert.Throws<OperationCanceledException>(() => books.SingleOrDefault(book => book.Id == 7));
    }

    [Fact(DisplayName = "LINQ reference: A query that runs out of time throws instead of returning part of the answer")]
    public void TimedOut_Throws()
    {
        var books = _shelf.Open(new SearchOptions { Timeout = TimeSpan.Zero });

        Assert.Throws<TimeoutException>(() => books.ToList());
        Assert.Throws<TimeoutException>(() => books.OrderBy(book => book.Id).Select(book => book.Id).ToList());
        Assert.Throws<TimeoutException>(() => books.Count());
        Assert.Throws<TimeoutException>(() => books.Any());
        Assert.Throws<TimeoutException>(() => books.First());
        Assert.Throws<TimeoutException>(() => books.FirstOrDefault());
        Assert.Throws<TimeoutException>(() => books.SingleOrDefault(book => book.Id == 7));
        Assert.Throws<TimeoutException>(() => books.Last());
        Assert.Throws<TimeoutException>(() => books.ElementAtOrDefault(3));
    }

    #endregion

    #region Helpers

    private static void Same<T>(string query, Func<T> expected, Func<T> actual)
    {
        object? Try(Func<T> answer)
        {
            try { return answer(); }
            catch (Exception error) when (error is InvalidOperationException or ArgumentOutOfRangeException) { return error.GetType(); }
        }

        try { Assert.Equal(Try(expected), Try(actual)); }
        catch (Exception difference) { throw new Xunit.Sdk.XunitException($"{query}\n{difference}"); }
    }

    public enum Binding : byte { Paper, Cloth, Leather }

    public sealed class Book
    {
        public long Id { get; set; }
        public string Status { get; set; } = "";
        public string Code { get; set; } = "";
        public int Year { get; set; }
        public double Price { get; set; }
        public double? Discount { get; set; }
        public int Copies { get; set; }
        public long? Loans { get; set; }
        public string? Borrower { get; set; }
        public DateOnly Day { get; set; }
        public TimeOnly Opens { get; set; }
        public DateTimeOffset Added { get; set; }
        public byte[] Cover { get; set; } = [];
        public decimal Cost { get; set; }
        public Binding Binding { get; set; }
        public Binding Lent { get; set; }
        public decimal Weight { get; set; }
        public Book? Sequel { get; set; }
        public List<string> Tags { get; set; } = [];
        public List<int> Marks { get; set; } = [];
    }

    private sealed class BookMap : LeanDocumentMap<Book>
    {
        public override string DocumentName => "book";
        public override bool StrictSchema => false;
        public override IReadOnlyList<LeanFieldBinding<Book>> Fields { get; } =
        [
            new("id", FieldType.Int64, true, true, true),
            new("status", FieldType.String, true, true, true),
            new("code", FieldType.String, true, true, true),
            new("year", FieldType.Numeric, true, true, true),
            new("price", FieldType.Numeric, true, true, true),
            new("discount", FieldType.Numeric, true, true, false),
            new("copies", FieldType.Int64, true, true, true),
            new("loans", FieldType.Int64, true, true, false),
            new("borrower", FieldType.String, true, true, false),
            new("day", FieldType.Numeric, true, true, true),
            new("opens", FieldType.Numeric, true, true, true),
            new("added", FieldType.Numeric, true, true, true),
            new("cost", FieldType.Numeric, true, true, true),
            new("binding", FieldType.Int64, true, true, true),
            new("cover", FieldType.Binary, true, false, false),
            new("tags", FieldType.String, true, true, false),
            new("marks", FieldType.Numeric, true, true, false),
        ];

        public override LeanDocument ToDocument(Book value)
        {
            var document = new LeanDocument();
            document.Add(new Int64Field("id", value.Id, stored: true));
            document.Add(new StringField("status", value.Status, stored: true));
            document.Add(new StringField("code", value.Code, stored: true));
            document.Add(new NumericField("year", value.Year, stored: true));
            document.Add(new NumericField("price", value.Price, stored: true));
            if (value.Discount is { } discount)
                document.Add(new NumericField("discount", discount, stored: true));
            document.Add(new Int64Field("copies", value.Copies, stored: true));
            if (value.Loans is { } loans)
                document.Add(new Int64Field("loans", loans, stored: true));
            if (value.Borrower is { } borrower)
                document.Add(new StringField("borrower", borrower, stored: true));
            document.Add(new NumericField("day", LeanNumericEncoders.ToDayNumber(value.Day), stored: true));
            document.Add(new NumericField("opens", LeanNumericEncoders.ToTimeOnlyTicks(value.Opens), stored: true));
            document.Add(new NumericField("added", LeanNumericEncoders.ToUnixSeconds(value.Added), stored: true));
            document.Add(new NumericField("cost", (double)value.Cost, stored: true));
            document.Add(new Int64Field("binding", (long)value.Binding, stored: true));
            document.Add(new BinaryField("cover", value.Cover));
            foreach (string tag in value.Tags)
                document.Add(new StringField("tags", tag, stored: true));
            foreach (int mark in value.Marks)
                document.Add(new NumericField("marks", mark, stored: true));
            return document;
        }

        public override Book FromStoredDocument(StoredDocument document) => new()
        {
            Id = long.Parse(document.GetFirst("id")!, CultureInfo.InvariantCulture),
            Status = document.GetFirst("status") ?? "",
            Code = document.GetFirst("code") ?? "",
            Year = (int)Number(document, "year")!.Value,
            Price = Number(document, "price")!.Value,
            Discount = Number(document, "discount"),
            Copies = (int)Number(document, "copies")!.Value,
            Loans = document.GetFirst("loans") is { } loans ? long.Parse(loans, CultureInfo.InvariantCulture) : null,
            Borrower = document.GetFirst("borrower"),
            Day = LeanNumericEncoders.FromDayNumber(Number(document, "day")!.Value),
            Opens = LeanNumericEncoders.FromTimeOnlyTicks(Number(document, "opens")!.Value),
            Added = LeanNumericEncoders.FromUnixSeconds(Number(document, "added")!.Value),
            Cover = document.GetFirstBinary("cover") ?? [],
        };

        private static double? Number(StoredDocument document, string name)
            => document.GetFirst(name) is { } text ? double.Parse(text, CultureInfo.InvariantCulture) : null;

        public override IndexSchema CreateSchema(bool strict) => new();
    }

    private sealed record Field(string Name, FieldType FieldType, bool IsStored = true, bool IsIndexed = true, bool IsRequired = false, LeanNumericEncoding NumericEncoding = LeanNumericEncoding.None) : IFieldDescriptor;

    /// <summary>The same books in an index of several segments and in a list.</summary>
    public sealed class Shelf : IDisposable
    {
        private readonly TestDirectoryFixture _fixture = new();
        private readonly MMapDirectory _directory;
        private readonly IndexSearcher _searcher;

        public Shelf() : this(CreateBooks()) { }

        internal Shelf(IEnumerable<Book> books, IndexSort? order = null)
        {
            Books = [.. books];
            _directory = new MMapDirectory(_fixture.Path);
            var map = new BookMap();
            using (var writer = new IndexWriter(_directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance, IndexSort = order, Schema = FieldUsageSchemas.SortAndFacet }))
            {
                for (int i = 0; i < Books.Count; i++)
                {
                    writer.AddDocument(map.ToDocument(Books[i]));
                    if (Books.Count < 100 && i % 7 == 6)
                        writer.Commit();
                }
                writer.Commit();
            }

            _searcher = new IndexSearcher(_directory);
        }

        internal List<Book> Books { get; }
        internal IQueryable<Book> Index => Open(null);
        internal IQueryable<Book> List => Books.AsQueryable();

        internal IQueryable<Book> Open(SearchOptions? options) => new LeanQueryable<Book>(_searcher, new BookMap(), static name => name switch
        {
            "Id" => new Field("id", FieldType.Int64),
            "Status" => new Field("status", FieldType.String),
            "Code" => new Field("code", FieldType.String),
            "Year" => new Field("year", FieldType.Numeric),
            "Price" => new Field("price", FieldType.Numeric),
            "Discount" => new Field("discount", FieldType.Numeric),
            "Copies" => new Field("copies", FieldType.Int64),
            "Loans" => new Field("loans", FieldType.Int64),
            "Borrower" => new Field("borrower", FieldType.String),
            "Day" => new Field("day", FieldType.Numeric),
            "Opens" => new Field("opens", FieldType.Numeric),
            "Added" => new Field("added", FieldType.Numeric, NumericEncoding: LeanNumericEncoding.UnixSeconds),
            "Cost" => new Field("cost", FieldType.Numeric),
            "Binding" => new Field("binding", FieldType.Int64),
            "Lent" => new Field("lent", FieldType.String),
            "Weight" => new Field("weight", FieldType.String),
            "Tags" => new Field("tags", FieldType.String),
            "Marks" => new Field("marks", FieldType.Numeric),
            _ => null,
        }, options);

        private static IEnumerable<Book> CreateBooks()
        {
            string[] statuses = ["draft", "sold", "Draft"], tags = ["red", "blue", "green"];
            string[] codes = ["a", "b", "ab", "ba", "a*b", "*", "b?", "?a", "a\\", "\\b", "aXb"];
            double[] prices = [0, 0.5, 2, 2.5, 3, 4, -1, -0d];
            yield return new Book { Id = long.MinValue, Status = "sold", Code = "a", Year = 1999, Price = double.MinValue, Added = DateTimeOffset.UnixEpoch };
            for (int i = 0; i < 44; i++)
            {
                yield return new Book
                {
                    Id = i,
                    Status = statuses[i % 3],
                    Code = codes[i % codes.Length],
                    Year = 2000 + i * 5 % 7,
                    Price = prices[i * 3 % prices.Length],
                    Discount = i % 5 == 0 ? null : i % 5 - 2,
                    Copies = i % 9 - 3,
                    // Numbers and texts next to the ones that stand for a missing value elsewhere.
                    Loans = (i % 6) switch { 0 => null, 1 => long.MinValue, 2 => long.MaxValue, var other => other - 4 },
                    Borrower = (i % 5) switch { 0 => null, 1 => "", 2 => "Asha", 3 => "asha", _ => "Rhys" },
                    Day = new DateOnly(2026, 3, 1 + i % 6),
                    Opens = new TimeOnly(9, i % 7),
                    Added = new DateTimeOffset(2026, 3, 1, 12, 0, i % 11, TimeSpan.Zero),
                    Cost = Costs[i % Costs.Length],
                    Binding = (Binding)(i % 3),
                    Cover = [.. Enumerable.Range(0, i % 4).Select(value => (byte)(value + i))],
                    Tags = [.. tags.Where((_, tag) => (i >> tag & 1) == 1)],
                    Marks = [.. Enumerable.Range(1, i % 4)],
                };
            }

            yield return new Book { Id = long.MaxValue, Status = "draft", Code = "b", Year = 2010, Price = double.MaxValue, Added = DateTimeOffset.UnixEpoch };
        }

        public void Dispose()
        {
            _searcher.Dispose();
            _directory.Dispose();
            _fixture.Dispose();
        }
    }

    #endregion
}
