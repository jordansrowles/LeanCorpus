using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>A sort finds a value in its column or among the stored fields, and many documents may have neither.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SortOnMissingValuesTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int Documents = 3_000;

    private static IField Field(string kind, string name, int value, bool stored, bool column)
    {
        string text = value.ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
        return (kind, column) switch
        {
            (_, false) => new StoredField(name, text),
            ("number", _) => new NumericField(name, value, stored),
            ("long", _) => new Int64Field(name, value, stored),
            _ => new StringField(name, text, stored),
        };
    }

    private static SortField Sort(string kind, string name, bool descending) => kind switch
    {
        "number" => SortField.Numeric(name, descending),
        "long" => SortField.Int64(name, descending),
        _ => SortField.String(name, descending)
    };

    [Theory(DisplayName = "Sort: Values are found in the column or the stored fields, wherever they are missing")]
    [InlineData("number")]
    [InlineData("long")]
    [InlineData("string")]
    public void Sort_FindsValuesWhereverTheyAre(string kind)
    {
        var random = new Random(11); // NOSONAR: S2245, repeatable test data.
        int?[] values = new int?[Documents];
        using var directory = NewDirectory(kind);
        using (var writer = NewWriter(directory))
        {
            for (int i = 0; i < Documents; i++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("id", $"{i}"));
                // The first segments never store the field, the next ones have one document in its column, the last mix all.
                int way = i < 1_000 ? random.Next(2) * 2 : i >= 2_000 ? random.Next(4) : i % 500 == 0 ? 2 : random.Next(2);
                if (way != 0)
                {
                    values[i] = random.Next(1, 400);
                    document.Add(Field(kind, "value", values[i]!.Value, stored: way != 2, column: way != 1));
                }
                writer.AddDocument(document);
                if (i % 500 == 499)
                    writer.Commit();
            }
        }

        using var searcher = new IndexSearcher(directory);
        foreach (bool descending in new[] { false, true })
        {
            var all = Enumerable.Range(0, Documents);
            int[] expected = [.. (descending ? all.OrderByDescending(i => values[i] ?? 0) : all.OrderBy(i => values[i] ?? 0)).ThenBy(static i => i)];
            var found = searcher.Search(new MatchAllDocsQuery(), Documents, Sort(kind, "value", descending));
            Assert.Equal(expected, found.ScoreDocs.Select(static hit => hit.DocId));
        }
    }

    [Theory(DisplayName = "Sort: Documents without the field cost next to nothing")]
    [InlineData("number", true)]
    [InlineData("number", false)]
    [InlineData("long", true)]
    [InlineData("long", false)]
    [InlineData("string", true)]
    [InlineData("string", false)]
    public void Sort_DoesNotLoadDocumentsWithoutTheField(string kind, bool stored)
    {
        using var directory = NewDirectory($"{kind}-{stored}");
        using (var writer = NewWriter(directory))
        {
            for (int i = 0; i < Documents; i++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("id", $"{i}"));
                if (i % 10 == 0)
                    document.Add(Field(kind, "value", i % 400, stored, column: true));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { MaxConcurrency = 1, EnableQueryCache = false });
        var sort = Sort(kind, "value", descending: true);
        searcher.Search(new MatchAllDocsQuery(), 10, sort);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var found = searcher.Search(new MatchAllDocsQuery(), 10, sort);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal([390, 790, 1190, 1590, 1990, 2390, 2790, 380, 780, 1180], found.ScoreDocs.Select(static hit => hit.DocId));
        Assert.InRange(allocated, 1, Documents * 50);
    }

    private static IndexWriter NewWriter(MMapDirectory directory)
        => new(directory, new IndexWriterConfig { DurableCommits = false, MergePolicy = NoMergePolicy.Instance, Schema = FieldUsageSchemas.SortAndFacet });

    private MMapDirectory NewDirectory(string name)
    {
        string path = Path.Combine(fixture.Path, name);
        Directory.CreateDirectory(path);
        return new MMapDirectory(path);
    }
}
