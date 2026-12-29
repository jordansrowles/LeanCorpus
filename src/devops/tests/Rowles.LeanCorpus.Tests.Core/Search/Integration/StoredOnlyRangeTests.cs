using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search.Integration;

/// <summary>Number ranges on a field that is only stored, which read the text of its values.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class StoredOnlyRangeTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Fact(DisplayName = "Stored ranges: Any value of a field can match")]
    public void AnyValue_CanMatch()
    {
        using var directory = new MMapDirectory(Path.Combine(fixture.Path, "stored-range"));
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            foreach (string[] values in new string[][] { ["1", "5"], ["5", "1"], ["1", "9"], ["none", "5"], ["none"], [] })
            {
                var document = new LeanDocument();
                document.Add(new StringField("kind", "book"));
                foreach (string value in values)
                    document.Add(new StoredField("price", value));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Query[] ranges = [new RangeQuery("price", 4, 6), new Int64RangeQuery("price", 4, 6)];
        foreach (Query range in ranges)
            Assert.Equal([0, 1, 3], searcher.Search(range, 10, TestContext.Current.CancellationToken).ScoreDocs.Select(static hit => hit.DocId).Order());
    }
}
