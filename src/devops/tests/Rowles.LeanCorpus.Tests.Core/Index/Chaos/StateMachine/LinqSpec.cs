using System.Linq.Expressions;
using FsCheck;
using FsCheck.Fluent;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

using Books = IQueryable<ModelDocument>;

/// <summary>A LINQ query that runs in the same way over an index and over the model's documents.</summary>
internal sealed record LinqSpec(IReadOnlyList<LinqStep> Steps)
{
    private static readonly string[] s_wanted = ["alpha", "updated"];
    private static readonly HashSet<int> s_prices = [3, 20, 37, 54, 71, 88];

    private static readonly LinqStep[] Filters =
    [
        Where(document => document.Category == "alpha"),
        Where(document => document.Category != "updated"),
        Where(document => !(document.Category == "beta") && document.Price > 30),
        Where(document => document.Price >= 20 && document.Price < 70),
        Where(document => document.Price != 3 || document.Category == "gamma"),
        Where(document => document.Price < 0),
        Where(document => s_wanted.Contains(document.Category)),
        Where(document => !s_prices.Contains(document.Price)),
        Where(document => document.Category.StartsWith("up") || document.Category.EndsWith("a")),
        Where(document => document.Body.Contains("place")),
        Where(document => !document.Body.Contains("bet")),
        Where(document => document.Id.EndsWith("1")),
    ];

    // Every order ends with the unique ID, so that there is only one right answer.
    private static readonly LinqStep[] Orders =
    [
        new("OrderBy(Id)", source => source.OrderBy(document => document.Id, StringComparer.Ordinal)),
        new("OrderByDescending(Id)", source => source.OrderByDescending(document => document.Id, StringComparer.Ordinal)),
        new("OrderBy(Price).ThenBy(Id)", source => source.OrderBy(document => document.Price).ThenBy(document => document.Id, StringComparer.Ordinal)),
        new("OrderByDescending(Category).ThenBy(Price).ThenByDescending(Id)", source => source
            .OrderByDescending(document => document.Category, StringComparer.Ordinal).ThenBy(document => document.Price).ThenByDescending(document => document.Id, StringComparer.Ordinal)),
    ];

    private static readonly LinqStep[] Windows =
    [
        .. new[] { 0, 1, 2, 5 }.SelectMany(count => new LinqStep[]
        {
            new($"Skip({count})", source => source.Skip(count)),
            new($"Take({count})", source => source.Take(count)),
        }),
    ];

    /// <summary>Each answer that one query is asked for.</summary>
    private static readonly (string Name, Func<Books, object?> Run)[] Answers =
    [
        ("ToList", source => string.Join('\n', source.ToList())),
        ("Select", source => string.Join('\n', source.Select(document => new { document.Id, Double = document.Price * 2 }).ToList())),
        ("Count", source => source.Count()),
        ("Any", source => source.Any()),
        ("First", source => source.First()),
        ("LastOrDefault", source => source.LastOrDefault()),
        ("SingleOrDefault", source => source.SingleOrDefault()),
        ("ElementAtOrDefault(2)", source => source.ElementAtOrDefault(2)),
    ];

    public static Gen<LinqSpec> Generator { get; } =
        from filters in Some(Filters, 2)
        from order in Gen.Elements(Orders)
        from windows in Some(Windows, 2)
        select new LinqSpec([.. filters, order, .. windows]);

    public void AssertSameAnswers(Books actual, Books expected)
    {
        foreach (var step in Steps)
            (actual, expected) = (step.Apply(actual), step.Apply(expected));
        foreach (var (name, run) in Answers)
        {
            object? wanted = Answer(run, expected), found = Answer(run, actual);
            Assert.True(Equals(wanted, found), $"{this}.{name}\nExpected: {wanted ?? "null"}\nActual:   {found ?? "null"}");
        }
    }

    public override string ToString() => string.Join('.', Steps.Select(static step => step.Name));

    private static LinqStep Where(Expression<Func<ModelDocument, bool>> predicate)
        => new($"Where({predicate.Body})", source => source.Where(predicate));

    private static Gen<LinqStep[]> Some(LinqStep[] steps, int most)
        => Gen.Choose(0, most).SelectMany(count => Gen.ArrayOf(Gen.Elements(steps), count));

    private static object? Answer(Func<Books, object?> run, Books source)
    {
        try { return run(source); }
        catch (InvalidOperationException) { return nameof(InvalidOperationException); }
    }
}

internal sealed record LinqStep(string Name, Func<IQueryable<ModelDocument>, IQueryable<ModelDocument>> Apply);
