using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Linq;
using Rowles.LeanCorpus.Mapping;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Search.Linq;

/// <summary>
/// Chaos / property-based tests for the LINQ queryable layer.
/// Verifies that randomly-generated queries produce deterministic results
/// and that edge cases do not crash the expression visitor.
/// </summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Search)]
public sealed class LinqChaosTests
{

    private static string CreatePath(string suffix) =>
        Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), "LeanCorpusLinqChaos", $"{suffix}_{Guid.NewGuid():N}");

    #region Test model

    private sealed class Widget
    {
        public string? Name { get; set; }
        public string? Colour { get; set; }
        public int Quantity { get; set; }
    }

    private sealed class WidgetMap : LeanDocumentMap<Widget>
    {
        public override string DocumentName => "widget";
        public override bool StrictSchema => true;
        public override IReadOnlyList<LeanFieldBinding<Widget>> Fields { get; } = new[]
        {
            new LeanFieldBinding<Widget>("name", FieldType.Text, true, true, true),
            new LeanFieldBinding<Widget>("colour", FieldType.String, true, true, true),
            new LeanFieldBinding<Widget>("qty", FieldType.Numeric, true, true, true),
        };
        public override LeanDocument ToDocument(Widget w) => throw new NotSupportedException();
        public override Widget FromStoredDocument(StoredDocument d) => new()
        {
            Name = d.GetFirst("name"),
            Colour = d.GetFirst("colour"),
            Quantity = d.GetFirst("qty") is { } s && int.TryParse(s, out var q) ? q : 0,
        };
        public override IndexSchema CreateSchema(bool strict)
        {
            var s = new IndexSchema { StrictMode = strict };
            foreach (var f in Fields) s.Add(new FieldMapping(f.Name, f.FieldType) { IsStored = f.IsStored, IsIndexed = f.IsIndexed, IsRequired = f.IsRequired });
            return s;
        }
    }

    private static readonly IFieldDescriptor NameDesc   = new SimpleDescriptor("name",   FieldType.Text,    true, true, true);
    private static readonly IFieldDescriptor ColourDesc = new SimpleDescriptor("colour", FieldType.String,  true, true, true);
    private static readonly IFieldDescriptor QtyDesc    = new SimpleDescriptor("qty",    FieldType.Numeric, true, true, true);

    private static readonly Func<string, IFieldDescriptor?> Resolver = name => name switch
    {
        "Name"     => NameDesc,
        "Colour"   => ColourDesc,
        "Quantity" => QtyDesc,
        _ => null,
    };

    private static int _indexCounter;

    /// <summary>What <see cref="BuildIndex"/> put in the index, in order.</summary>
    private readonly List<Widget> _widgets = [];

    private static string[] InOrder(IEnumerable<Widget> widgets) => [.. widgets.Select(static w => $"{w.Name}/{w.Colour}/{w.Quantity}")];

    private static string[] Sorted(IEnumerable<Widget> widgets) => [.. InOrder(widgets).Order(StringComparer.Ordinal)];

    private LeanQueryable<Widget> BuildIndex(string name, int docCount)
    {
        var path = CreatePath(name + "_" + Interlocked.Increment(ref _indexCounter));
        Directory.CreateDirectory(path);
        var dir = new MMapDirectory(path);
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var rng = new Random(42);
        string[] colours = ["red", "green", "blue", "yellow"];
        string[] names = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta"];

        for (int i = 0; i < docCount; i++)
        {
            var widget = new Widget { Name = names[rng.Next(names.Length)], Colour = colours[rng.Next(colours.Length)], Quantity = rng.Next(1, 100) };
            _widgets.Add(widget);
            var doc = new LeanDocument();
            doc.Add(new TextField("name", widget.Name, stored: true));
            doc.Add(new StringField("colour", widget.Colour, stored: true));
            doc.Add(new NumericField("qty", widget.Quantity, stored: true));
            writer.AddDocument(doc);
        }
        writer.Commit();

        var searcher = new IndexSearcher(dir);
        return new WidgetMap().AsQueryable(searcher, Resolver);
    }

    #endregion

    #region Determinism

    [Fact(DisplayName = "LINQ Chaos: repeated queries return identical results")]
    public void RepeatedQueries_ReturnIdenticalResults()
    {
        var queryable = BuildIndex(nameof(RepeatedQueries_ReturnIdenticalResults), 50);

        var first = queryable
            .Where(w => w.Colour == "red" && w.Quantity > 20)
            .ToList();

        var second = queryable
            .Where(w => w.Colour == "red" && w.Quantity > 20)
            .ToList();

        Assert.Equal(InOrder(first), InOrder(second));
        Assert.Equal(Sorted(_widgets.Where(w => w.Colour == "red" && w.Quantity > 20)), Sorted(first));
    }

    [Fact(DisplayName = "LINQ Chaos: compound OR returns union")]
    public void CompoundOr_ReturnsUnion()
    {
        var queryable = BuildIndex(nameof(CompoundOr_ReturnsUnion), 30);

        var results = queryable
            .Where(w => w.Colour == "red" || w.Colour == "blue")
            .ToList();

        Assert.NotEmpty(results);
        Assert.Contains(results, static w => w.Colour == "red");
        Assert.Contains(results, static w => w.Colour == "blue");
        Assert.Equal(Sorted(_widgets.Where(static w => w.Colour is "red" or "blue")), Sorted(results));
    }

    [Fact(DisplayName = "LINQ Chaos: NOT excludes matching documents")]
    public void Not_ExcludesMatchingDocuments()
    {
        var queryable = BuildIndex(nameof(Not_ExcludesMatchingDocuments), 30);

        var all = queryable.ToList();
        var excluded = queryable.Where(w => w.Colour != "red").ToList();

        Assert.Equal(Sorted(_widgets), Sorted(all));
        Assert.InRange(excluded.Count, 1, all.Count - 1);
        Assert.Equal(Sorted(_widgets.Where(static w => w.Colour != "red")), Sorted(excluded));
    }

    [Fact(DisplayName = "LINQ Chaos: Take and Skip are deterministic")]
    public void TakeAndSkip_Deterministic()
    {
        var queryable = BuildIndex(nameof(TakeAndSkip_Deterministic), 30);

        var first = queryable.Where(w => w.Quantity > 10).Take(3).ToList();
        var second = queryable.Where(w => w.Quantity > 10).Take(3).ToList();

        string[] matching = InOrder(_widgets.Where(static w => w.Quantity > 10));
        Assert.Equal(matching[..3], InOrder(first));
        Assert.Equal(matching[..3], InOrder(second));
        Assert.Equal(matching[2..6], InOrder(queryable.Where(w => w.Quantity > 10).Skip(2).Take(4).ToList()));
        Assert.Equal(matching[^2..], InOrder(queryable.Where(w => w.Quantity > 10).Skip(matching.Length - 2).Take(4).ToList()));
    }

    [Fact(DisplayName = "LINQ Chaos: chained Where returns the intersection")]
    public void ChainedWhere_ReturnsIntersection()
    {
        var queryable = BuildIndex(nameof(ChainedWhere_ReturnsIntersection), 200);
        string[] expected = Describe(queryable.Take(1_000).ToList().Where(w => w.Colour == "green" && w.Quantity > 30));
        Assert.InRange(expected.Length, 10, 100);

        Assert.Equal(expected, Search());
        Assert.Equal(expected, Search());

        string[] Search() => Describe(queryable
            .Where(w => w.Colour == "green")
            .Where(w => w.Quantity > 30)
            .Take(1_000)
            .ToList());

        static string[] Describe(IEnumerable<Widget> widgets) =>
            [.. widgets.Select(static w => $"{w.Name}/{w.Colour}/{w.Quantity}").Order(StringComparer.Ordinal)];
    }

    #endregion

    #region Edge cases

    [Fact(DisplayName = "LINQ Chaos: empty result set does not throw")]
    public void EmptyResultSet_DoesNotThrow()
    {
        var queryable = BuildIndex(nameof(EmptyResultSet_DoesNotThrow), 10);

        var results = queryable
            .Where(w => w.Name == "nonexistent-value-xyz")
            .ToList();

        Assert.Empty(results);
    }

    [Fact(DisplayName = "LINQ Chaos: Count on empty result returns zero")]
    public void CountOnEmpty_ReturnsZero()
    {
        var queryable = BuildIndex(nameof(CountOnEmpty_ReturnsZero), 10);

        var count = queryable
            .Where(w => w.Name == "nonexistent-value-xyz")
            .Count();

        Assert.Equal(0, count);
    }

    [Fact(DisplayName = "LINQ Chaos: Any on empty result returns false")]
    public void AnyOnEmpty_ReturnsFalse()
    {
        var queryable = BuildIndex(nameof(AnyOnEmpty_ReturnsFalse), 10);

        var any = queryable
            .Where(w => w.Name == "nonexistent-value-xyz")
            .Any();

        Assert.False(any);
    }

    [Fact(DisplayName = "LINQ Chaos: expression visitor does not throw on valid trees")]
    public void ExpressionVisitor_ValidTrees_DoesNotThrow()
    {
        var resolver = Resolver;
        var visitor = new LeanExpressionVisitor(resolver);

        // Test a variety of expression shapes.
        visitor.Translate((System.Linq.Expressions.Expression<Func<Widget, bool>>)(w => w.Colour == "red"));
        visitor.Translate((System.Linq.Expressions.Expression<Func<Widget, bool>>)(w => w.Quantity > 50));
        visitor.Translate((System.Linq.Expressions.Expression<Func<Widget, bool>>)(w => w.Quantity >= 1));
        visitor.Translate((System.Linq.Expressions.Expression<Func<Widget, bool>>)(w => w.Quantity < 100));
        visitor.Translate((System.Linq.Expressions.Expression<Func<Widget, bool>>)(w => w.Quantity <= 99));
        visitor.Translate((System.Linq.Expressions.Expression<Func<Widget, bool>>)(w => w.Colour == "red" && w.Quantity > 20));
        visitor.Translate((System.Linq.Expressions.Expression<Func<Widget, bool>>)(w => w.Colour == "red" || w.Colour == "blue"));
        visitor.Translate((System.Linq.Expressions.Expression<Func<Widget, bool>>)(w => !(w.Colour == "red")));
        visitor.Translate((System.Linq.Expressions.Expression<Func<Widget, bool>>)(w => w.Name!.Contains("ph")));
        visitor.Translate((System.Linq.Expressions.Expression<Func<Widget, bool>>)(w => w.Name!.StartsWith("al")));
        visitor.Translate((System.Linq.Expressions.Expression<Func<Widget, bool>>)(w => w.Name!.EndsWith("ta")));
    }

    [Fact(DisplayName = "LINQ Chaos: unsupported expressions throw NotSupportedException")]
    public void UnsupportedExpressions_ThrowNotSupported()
    {
        var resolver = Resolver;
        var visitor = new LeanExpressionVisitor(resolver);

        System.Linq.Expressions.Expression<Func<Widget, bool>>[] expressions =
        [
            w => w.Name == null!,
            w => w.Quantity % 2 == 0,
            w => w.Quantity + 1 > 5,
            w => w.Name!.Length > 3,
            w => w.Name!.ToUpperInvariant() == "ALPHA",
            w => w.Name!.Trim().Contains("al"),
            w => w.Name == w.Colour,
        ];
        Assert.All(expressions, expression => Assert.Throws<NotSupportedException>(() => visitor.Translate(expression)));
    }

    private sealed class SimpleDescriptor : IFieldDescriptor
    {
        public string Name { get; }
        public FieldType FieldType { get; }
        public bool IsStored { get; }
        public bool IsIndexed { get; }
        public bool IsRequired { get; }

        public SimpleDescriptor(string name, FieldType fieldType, bool isStored, bool isIndexed, bool isRequired)
        {
            Name = name;
            FieldType = fieldType;
            IsStored = isStored;
            IsIndexed = isIndexed;
            IsRequired = isRequired;
        }
    }

    #endregion
}
