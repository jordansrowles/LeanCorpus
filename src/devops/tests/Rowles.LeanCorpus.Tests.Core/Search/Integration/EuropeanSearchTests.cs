using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search.Integration;

/// <summary>Searches of an index in Czech, Polish, Hungarian, Romanian, Swedish, Danish, Norwegian and Finnish.</summary>
[Area(TestArea.Search)]
[Category(TestCategory.Integration)]
public sealed class EuropeanSearchTests : IDisposable
{
    private static readonly Dictionary<string, string[]> s_texts = new()
    {
        ["cs"] = ["Stará kniha o městě", "Nové knihy v Praze", "Město Brno je na Moravě", "Příliš mnoho vody"],
        ["pl"] = ["Stara książka o Łodzi", "Nowe książki w Krakowie", "Dom w Łodzi", "Dwa domy nad Wisłą"],
        ["hu"] = ["Régi könyv Budapestről", "Új könyvek Győrben", "A város könyvtára", "Hideg víz"],
        ["ro"] = ["Orașul vechi", "Oraşul nou din Moldova", "O carte despre țară", "Apă rece"],
        ["sv"] = ["En flicka i Göteborg", "Flickorna läser böcker", "Gamla vapen", "Stadens våpet"],
        ["da"] = ["En dreng i Århus", "Drengene læser bøger", "Gamle både", "Byen ved havet"],
        ["no"] = ["En gutt i Ålesund", "Guttene leser bøker", "Gamle båter", "Byen ved havet"],
        ["fi"] = ["Vanha talo Turussa", "Talojen katot", "Kirjan kansi", "Kylmä vesi"],
    };

    private readonly string _root = RepositoryTemporaryStorage.NewPath("tests", "european_search_");

    public EuropeanSearchTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory(DisplayName = "European languages: searches find the right documents, also in merged segments")]
    [InlineData("cs", "kniha", new[] { 0, 1 })]
    [InlineData("cs", "mesto", new[] { 0, 2 })]
    [InlineData("cs", "PŘÍLIŠ", new[] { 3 })]
    [InlineData("cs", "prilis", new[] { 3 })]
    [InlineData("cs", "\"nové knihy\"", new[] { 1 })]
    [InlineData("pl", "książkę", new[] { 0, 1 })]
    [InlineData("pl", "domu", new[] { 2, 3 })]
    [InlineData("pl", "+domy -Łodzi", new[] { 3 })]
    [InlineData("pl", "w", new int[0])]
    [InlineData("hu", "KÖNYVET", new[] { 0, 1 })]
    [InlineData("hu", "viz", new[] { 3 })]
    [InlineData("ro", "oraș", new[] { 0, 1 })]
    [InlineData("ro", "orasul", new[] { 0, 1 })]
    [InlineData("ro", "tara", new[] { 2 })]
    [InlineData("sv", "flickor", new[] { 0, 1 })]
    [InlineData("sv", "vapen", new[] { 2 })]
    [InlineData("sv", "våpet", new[] { 3 })]
    [InlineData("sv", "bocker", new int[0])]
    [InlineData("da", "DRENGEN", new[] { 0, 1 })]
    [InlineData("da", "bøgerne", new[] { 1 })]
    [InlineData("no", "gutter", new[] { 0, 1 })]
    [InlineData("no", "bøkene", new[] { 1 })]
    [InlineData("fi", "talossa", new[] { 0, 1 })]
    [InlineData("fi", "kirja", new[] { 2 })]
    public void Search_FindsTheRightDocuments(string language, string search, int[] expected)
    {
        using var directory = new MMapDirectory(_root);
        var analyser = AnalyserFactory.Create(language);
        // One commit for each document gives one segment for each.
        foreach (string text in s_texts[language])
        {
            using var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser });
            var document = new LeanDocument();
            document.Add(new TextField("body", text));
            writer.AddDocument(document);
            writer.Commit();
        }

        Assert.Equal(expected, Find(directory, language, search));
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser }))
            writer.ForceMerge(1);
        Assert.Equal(expected, Find(directory, language, search));
    }

    private static int[] Find(MMapDirectory directory, string language, string search)
    {
        using var searcher = new IndexSearcher(directory);
        var query = new AnalysingQueryParser("body", AnalyserFactory.Create(language)).Parse(search);
        return [.. searcher.Search(query, 100, TestContext.Current.CancellationToken).ScoreDocs.Select(static hit => hit.DocId).Order()];
    }
}
