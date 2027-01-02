using System.Globalization;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search.Integration;

/// <summary>Searches with <see cref="TextFoldingFilter"/> on an index that is written to disk and opened again.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class TextFoldingSearchTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.NewPath("tests", "text_folding_");

    public TextFoldingSearchTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>The folding, one text for each document, the search, and the numbers of the documents it finds.</summary>
    public static TheoryData<string, string, string, int[]> Searches => new()
    {
        { "general", "Café in York|cafe in Leeds|CAFÉ in Bath|coffee in Hull", "cafe", [0, 1, 2] },
        { "general", "Café in York|cafe in Leeds|CAFÉ in Bath|coffee in Hull", "CAFÉ", [0, 1, 2] },
        { "general", "Café in York|cafe in Leeds|CAFÉ in Bath|coffee in Hull", "\"café in leeds\"", [1] },
        { "general", "Café in York|cafe in Leeds|CAFÉ in Bath|coffee in Hull", "Caf\u00C9*", [0, 1, 2] },
        { "general", "Café in York|cafe in Leeds|CAFÉ in Bath|coffee in Hull", "*FÉ", [0, 1, 2] },
        { "general", "Café in York|cafe in Leeds|CAFÉ in Bath|coffee in Hull", "+café -leeds", [0, 2] },
        { "general", "ὁ λόγος|ο λογος|Ο ΛΟΓΟΣ|η λογική", "λόγος", [0, 1, 2] },
        { "general", "ὁ λόγος|ο λογος|Ο ΛΟΓΟΣ|η λογική", "ΛΟΓΟΣ", [0, 1, 2] },
        { "general", "ὁ λόγος|ο λογος|Ο ΛΟΓΟΣ|η λογική", "λόγ*", [0, 1, 2, 3] },
        { "general", "Straße|Strasse|Strand", "straße", [0, 1] },
        { "general", "Łódź|Lodz|Leeds", "[lodz TO łódź]", [0, 1] },
        { "general", "कुल|कल", "कुल", [0] },
        { "general", "กระดาษ ผิด|กระดาษ ผัด", "ผิด", [0] },
        { "general", "ガス|ｶﾞｽ|カス", "ガス", [0, 1] },
        { "general", "مُحَمَّد|محمد|أحمد", "محمد", [0, 1] },
        { "general", "un año|un ano", "año", [0, 1] },
        { "spanish", "un año|un ano|una canción|una cancion", "año", [0] },
        { "spanish", "un año|un ano|una canción|una cancion", "canción", [2, 3] },
        { "german", "Herr Müller|Herr Mueller|Herr Muller|Herr Miller", "müller", [0, 1, 2] },
        { "german", "Herr Müller|Herr Mueller|Herr Muller|Herr Miller", "Mue*", [0, 1, 2] },
        { "german", "Neue Häuser|Neue Haeuser|Alte Hauser", "neue", [0, 1] },
        { "swedish-finnish", "räka|raka|Malmö café", "raka", [1] },
        { "swedish-finnish", "räka|raka|Malmö café", "malmö +cafe", [2] },
        { "danish-norwegian", "bønder|bonder|Tromsø café", "bønder", [0] },
        { "danish-norwegian", "bønder|bonder|Tromsø café", "tromsø +cafe", [2] },
    };

    [Theory(DisplayName = "Text folding: searches find the right documents, also in merged segments")]
    [MemberData(nameof(Searches))]
    public void Search_FindsTheRightDocuments(string preset, string texts, string search, int[] expected)
    {
        TextFolding folding = new[] { TextFolding.General, TextFolding.German, TextFolding.Spanish, TextFolding.SwedishAndFinnish, TextFolding.DanishAndNorwegian }
            .Single(each => each.Identity!.Contains($"/{preset}/", StringComparison.Ordinal));
        Analyser analyser = CreateAnalyser(new TextFoldingFilter(folding));
        var parser = new AnalysingQueryParser("body", analyser);
        using var directory = new MMapDirectory(_root);
        // One commit for each document gives one segment for each.
        foreach (string text in texts.Split('|'))
            Write(directory, analyser, text);

        Assert.Equal(expected, Find(directory, parser, search));
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser }))
            writer.ForceMerge(1);
        Assert.Equal(expected, Find(directory, parser, search));
    }

    [Fact(DisplayName = "Text folding: the original word can be kept beside the folded one")]
    public void KeepOriginal_FindsBothForms()
    {
        using var directory = new MMapDirectory(_root);
        Analyser analyser = CreateAnalyser(new TextFoldingFilter(TextFolding.General, keepOriginal: true));
        Write(directory, analyser, "Café society");
        Write(directory, analyser, "Cafe society");

        Assert.Equal([0, 1], Find(directory, new AnalysingQueryParser("body", CreateAnalyser(new TextFoldingFilter())), "\"café society\""));
        Assert.Equal([0], Find(directory, new AnalysingQueryParser("body", CreateAnalyser()), "\"café society\""));
    }

    [Fact(DisplayName = "Text folding: accents only continues an index of the accent filter")]
    public void AccentsOnly_ContinuesAnOlderIndex()
    {
#pragma warning disable CS0618 // The index of someone who moves from the obsolete filter.
        Analyser older = CreateAnalyser(new AccentFoldingFilter());
#pragma warning restore CS0618
        Analyser newer = CreateAnalyser(new TextFoldingFilter(TextFolding.AccentsOnly));
        using var directory = new MMapDirectory(_root);
        Write(directory, older, "Café Ørsted λόγος");
        Write(directory, newer, "Café Ørsted λόγος");

        foreach (string search in new[] { "café", "ørsted", "λόγος" })
        {
            Assert.Equal([0, 1], Find(directory, new AnalysingQueryParser("body", newer), search));
            Assert.Equal([0, 1], Find(directory, new AnalysingQueryParser("body", older), search));
        }
        Assert.Equal([], Find(directory, new AnalysingQueryParser("body", newer), "orsted"));
    }

    [Fact(DisplayName = "Text folding: the highlighter marks the original words")]
    public void Highlighter_MarksOriginalWords()
    {
        Analyser analyser = CreateAnalyser(new TextFoldingFilter());
        var highlighter = new Highlighter("[", "]", analyser);
        var parser = new AnalysingQueryParser("body", analyser);

        Assert.Equal("A [Café] and a [cafe\u0301] in York", highlighter.GetBestFragment("A Café and a cafe\u0301 in York", parser.Parse("cafe")));
        Assert.Equal("Ὁ [λόγος] και οι [λόγοι]", highlighter.GetBestFragment("Ὁ λόγος και οι λόγοι", parser.Parse("ΛΟΓ*")));
    }

    private static Analyser CreateAnalyser(params ISpanTokenFilter[] filters) =>
        new(new Tokeniser(), [new LowercaseFilter(), .. filters]);

    private static void Write(MMapDirectory directory, Analyser analyser, string text)
    {
        using var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser });
        var document = new LeanDocument();
        document.Add(new TextField("body", text));
        writer.AddDocument(document);
        writer.Commit();
    }

    private static int[] Find(MMapDirectory directory, QueryParser parser, string search)
    {
        using var searcher = new IndexSearcher(directory);
        return [.. searcher.Search(parser.Parse(search), 100, TestContext.Current.CancellationToken).ScoreDocs.Select(static hit => hit.DocId).Order()];
    }
}
