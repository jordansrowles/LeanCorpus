using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Compares results grouped by a field with the same groups made from the plain results.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
[Scope(TestScope.Mutation)]
public sealed class CollapseReferenceTests : IDisposable
{
    private readonly TestDirectoryFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact(DisplayName = "Grouped results: Every group is represented by its best or lowest document, in the usual order")]
    public void Groups_AreRepresentedByTheRightDocument()
    {
        var random = new Random(20261224); // NOSONAR: S2245, repeatable test data, not security.
        string?[] names = ["a", "b", "c", "d", "__null__", "", null];
        var groups = new List<string?>();
        using var directory = new MMapDirectory(_fixture.Path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MergePolicy = NoMergePolicy.Instance }))
        {
            for (int i = 0; i < 150; i++)
            {
                string? group = names[random.Next(names.Length)];
                groups.Add(group);
                var document = new LeanDocument();
                document.Add(new NumericField("rank", random.Next(1, 6)));
                document.Add(new StringField("kind", i % 4 == 0 ? "other" : "wanted"));
                if (group is not null)
                    document.Add(new StringField("group", group));
                writer.AddDocument(document);
                if (i % 50 == 49)
                    writer.Commit();
            }
        }

        using var searcher = new IndexSearcher(directory);
        var query = new FunctionScoreQuery(new TermQuery("kind", "wanted"), "rank", ScoreMode.Replace);
        ScoreDoc[] all = searcher.Search(query, 1_000).ScoreDocs;
        Assert.Equal(groups.Where((_, i) => i % 4 != 0).Count(), all.Length);
        Assert.True(all.Select(hit => hit.Score).Distinct().Count() is > 2 and < 7);

        foreach (var mode in Enum.GetValues<CollapseMode>())
        {
            ScoreDoc[] expected =
            [
                .. all.GroupBy(hit => groups[hit.DocId] ?? "\0")
                    .Select(group => mode == CollapseMode.TopScore
                        ? group.OrderByDescending(hit => hit.Score).ThenBy(hit => hit.DocId).First()
                        : group.OrderBy(hit => hit.Score).ThenBy(hit => hit.DocId).First())
                    .OrderByDescending(hit => hit.Score).ThenBy(hit => hit.DocId),
            ];
            Assert.Equal(names.Length, expected.Length);

            foreach (int count in new[] { 1, 2, 3, names.Length, 100, int.MaxValue / 10 + 1, int.MaxValue })
            {
                var results = searcher.SearchWithCollapse(query, count, new CollapseField("group", mode));
                Assert.Equal(names.Length, results.TotalHits);
                Assert.Equal(expected.Take(count), results.ScoreDocs);
            }
        }

        Assert.Equal(0, searcher.SearchWithCollapse(new TermQuery("kind", "nothing"), 5, new CollapseField("group", CollapseMode.TopScore)).TotalHits);
    }
}
