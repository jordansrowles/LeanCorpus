using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search.Integration;

/// <summary>Searches with the Greek analyser on an index that is written to disk and opened again.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class GreekSearchTests : IDisposable
{
    private static readonly string[] s_texts =
    [
        "Ο λόγος του ανθρώπου στην πόλη",
        "ΟΙ ΛΟΓΟΙ ΤΩΝ ΑΝΘΡΩΠΩΝ",
        "ο λογος και η θαλασσα",
        "ὁ ἄνθρωπος καὶ ἡ θάλασσα",
        "Η λογική στις πόλεις",
        "Το ίδιο μουσείο στο York",
        "Ο ιστός του ιού",
    ];

    private readonly string _root = RepositoryTemporaryStorage.NewPath("tests", "greek_search_");

    public GreekSearchTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>The search, and the numbers of the documents it finds.</summary>
    public static TheoryData<string, int[]> Searches => new()
    {
        { "λόγος", [0, 1, 2] },
        { "λογος", [0, 1, 2] },
        { "ΛΟΓΟΣ", [0, 1, 2] },
        { "λόγου", [0, 1, 2] },
        { "λογική", [4] },
        { "άνθρωποι", [0, 1, 3] },
        { "ἄνθρωπος", [0, 1, 3] },
        { "πόλη", [0, 4] },
        { "θάλασσες", [2, 3] },
        { "\"λόγος του ανθρώπου\"", [0, 1] },
        { "\"ανθρώπου λόγος\"", [] },
        { "+λόγος -πόλη", [1, 2] },
        { "λόγ*", [0, 1, 2, 4] },
        { "ΆΝΘΡ*", [0, 1, 3] },
        { "μουσεία", [5] },
        { "york", [5] },
        { "ίδιο", [5] }, // Snowball leaves nothing of these words. They must not find each other.
        { "ιστός", [6] },
        { "ιού", [6] },
        { "του", [] },
    };

    [Theory(DisplayName = "Greek: searches find the right documents, also in merged segments")]
    [MemberData(nameof(Searches))]
    public void Search_FindsTheRightDocuments(string search, int[] expected)
    {
        using var directory = new MMapDirectory(_root);
        // One commit for each document gives one segment for each.
        foreach (string text in s_texts)
            Write(directory, AnalyserFactory.Create("el"), text);

        Assert.Equal(expected, Find(directory, search));
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = AnalyserFactory.Create("el") }))
            writer.ForceMerge(1);
        Assert.Equal(expected, Find(directory, search));
    }

    [Fact(DisplayName = "Greek: an index of another analyser is refused until the change is accepted")]
    public void OlderIndex_IsRefusedUntilAccepted()
    {
        using var directory = new MMapDirectory(_root);
        Write(directory, new StandardAnalyser(), s_texts[0]);

        var refused = Assert.ThrowsAny<InvalidOperationException>(() => Write(directory, AnalyserFactory.Create("el"), s_texts[1]));
        Assert.Contains("rowles-analysis/el/3.2.0", refused.Message, StringComparison.Ordinal);
        Assert.Empty(Find(directory, "ΛΟΓΟΣ"));

        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = AnalyserFactory.Create("el"), AcceptAnalysisIdentityChanges = true }))
        {
            writer.AddDocument(Body(s_texts[1]));
            writer.Commit();
        }
        // The first document keeps its old terms.
        Assert.Equal([1], Find(directory, "ΛΟΓΟΣ"));
    }

    private static void Write(MMapDirectory directory, IAnalyser analyser, string text)
    {
        using var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser });
        writer.AddDocument(Body(text));
        writer.Commit();
    }

    private static LeanDocument Body(string text)
    {
        var document = new LeanDocument();
        document.Add(new TextField("body", text));
        return document;
    }

    private static int[] Find(MMapDirectory directory, string search)
    {
        using var searcher = new IndexSearcher(directory);
        var query = new AnalysingQueryParser("body", AnalyserFactory.Create("el")).Parse(search);
        return [.. searcher.Search(query, 100, TestContext.Current.CancellationToken).ScoreDocs.Select(static hit => hit.DocId).Order()];
    }
}
