using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Checks MultiPhrase queries with one or more than two slots, which take the general path,
/// against a brute-force match over the indexed tokens across segments and deletions.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class MultiPhraseGeneralPathTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly string[] Vocabulary = ["amber", "birch", "cedar", "delta", "ember", "fjord"];

    public static TheoryData<string[][], int[]?, int> Queries => new()
    {
        { [["amber", "birch"]], null, 0 },
        { [["amber"], ["birch", "cedar"], ["delta"]], null, 0 },
        { [["amber", "ember"], ["birch"], ["cedar", "fjord"]], null, 2 },
        { [["cedar"], ["cedar", "delta"], ["amber"], ["birch", "ember"]], null, 3 },
        { [["delta"], ["amber"], ["delta"]], [0, 2, 3], 1 },
        { [["fjord", "amber"], ["fjord", "amber"], ["fjord", "amber"]], null, 0 },
        { [["birch"], ["birch"], ["birch"]], [0, 0, 1], 0 },
    };

    [Theory(DisplayName = "MultiPhraseQuery: General Path Matches Brute Force")]
    [MemberData(nameof(Queries))]
    public void GeneralPath_MatchesBruteForce(string[][] groups, int[]? positions, int slop)
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var random = new Random(4_101); // NOSONAR S2245: deterministic test data
        var bodies = new Dictionary<string, string[]>(StringComparer.Ordinal);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            for (int docId = 0; docId < 400; docId++)
            {
                string id = docId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                string[] tokens = new string[random.Next(1, 12)];
                for (int i = 0; i < tokens.Length; i++)
                    tokens[i] = Vocabulary[random.Next(Vocabulary.Length)];
                bodies[id] = tokens;
                var document = new LeanDocument();
                document.Add(new StringField("id", id));
                document.Add(new TextField("body", string.Join(' ', tokens)));
                writer.AddDocument(document);
                if (docId % 97 == 96)
                    writer.Commit();
            }

            for (int docId = 5; docId < 400; docId += 13)
            {
                string id = docId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                writer.DeleteDocuments(new TermQuery("id", id));
                bodies.Remove(id);
            }

            writer.Commit();
        }

        int[] expectedPositions = positions ?? Enumerable.Range(0, groups.Length).ToArray();
        string[] expected = bodies
            .Where(pair => Matches(pair.Value, groups, expectedPositions, slop))
            .Select(static pair => pair.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();

        using var searcher = new IndexSearcher(directory);
        Assert.True(searcher.GetSegmentReaders().Count > 1);
        var results = searcher.Search(new MultiPhraseQuery("body", groups, positions, slop), 1_000);
        string[] actual = results.ScoreDocs
            .Select(scoreDoc => searcher.GetStoredFields(scoreDoc.DocId)["id"][0])
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(expected);
        Assert.Equal(expected.Length, results.TotalHits);
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// One non-decreasing position per slot whose summed deviation from the query offsets is within
    /// the slop. This is the MultiPhrase rule, which ADR044 leaves outside phrase slop semantics.
    /// </summary>
    private static bool Matches(string[] tokens, string[][] groups, int[] expectedPositions, int slop)
    {
        var selected = new int[groups.Length];
        return Select(0);

        bool Select(int slot)
        {
            for (int position = 0; position < tokens.Length; position++)
            {
                if (!groups[slot].Contains(tokens[position], StringComparer.Ordinal)
                    || (slot > 0 && position < selected[slot - 1]))
                {
                    continue;
                }

                selected[slot] = position;
                if (slot + 1 < groups.Length)
                {
                    if (Select(slot + 1))
                        return true;
                    continue;
                }

                int deviation = 0;
                for (int i = 1; i < groups.Length; i++)
                    deviation += Math.Abs(selected[i] - selected[i - 1] - (expectedPositions[i] - expectedPositions[i - 1]));
                if (deviation <= slop)
                    return true;
            }

            return false;
        }
    }
}
