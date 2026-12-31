using Rowles.LeanCorpus.Tests.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search.Integration;

/// <summary>Wildcard and range searches with <see cref="AnalysingQueryParser"/> on fields with a language analyser.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class LanguageWildcardTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.NewPath("tests", "language_wildcards_");

    public LanguageWildcardTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>The language, one word for each document, the search, and the numbers of the documents it finds.</summary>
    public static TheoryData<string, string, string, int[]> Searches => new()
    {
        { "en", "universities university union York", "universit*", [0, 1] },
        { "en", "universities university union York", "Univers*", [0, 1] },
        { "en", "universities university union York", "UNI*", [0, 1, 2] },
        { "en", "universities university union York", "*VERS*", [0, 1] },
        { "en", "universities university union York", "Y?rk", [3] },
        { "en", "universities university union York", "universities*", [] },
        { "fr", "télévisions téléphone cheval Paris", "TÉLÉ*", [0, 1] },
        { "fr", "télévisions téléphone cheval Paris", "Cheva*", [2] },
        { "fr", "télévisions téléphone cheval Paris", "tele*", [] },
        { "de", "Häuser Haus Hauptstadt Bremen Straße", "Häus*", [0, 1] },
        { "de", "Häuser Haus Hauptstadt Bremen Straße", "HAEUS*", [0, 1] },
        { "de", "Häuser Haus Hauptstadt Bremen Straße", "hau*", [0, 1, 2] },
        { "de", "Häuser Haus Hauptstadt Bremen Straße", "*Raß", [4] },
        { "de", "Häuser Haus Hauptstadt Bremen Straße", "H?us", [0, 1] },
        { "es", "corazón corazones coral niño", "Corazón*", [0, 1] },
        { "es", "corazón corazones coral niño", "corazon*", [0, 1] },
        { "es", "corazón corazones coral niño", "*AZÓ*", [0, 1] },
        { "es", "corazón corazones coral niño", "niñ*", [3] },
        { "es", "corazón corazones coral niño", "nin*", [] },
        { "es", "conferencia coral", "conferen*", [0] },
        { "es", "conferencia coral", "conferenc*", [] },
        { "it", "príncipe principe Roma", "PRÍNC*", [0] },
        { "it", "príncipe principe Roma", "Rom*", [2] },
        { "pt", "nações nacional Lisboa", "NAÇ*", [0] },
        { "pt", "nações nacional Lisboa", "Lisb*", [2] },
        { "nl", "coördinatie coöperatie Amsterdam", "COÖ*", [0, 1] },
        { "nl", "coördinatie coöperatie Amsterdam", "Amster*", [2] },
        { "ru", "книги книга кино ёлка", "Книг*", [0, 1] },
        { "ru", "книги книга кино ёлка", "Ёл*", [3] },
        { "ar", "أحمد احمد محمد", "أحم*", [0, 1] },
        { "ar", "أحمد احمد محمد", "مُحم*", [2] },
        { "el", "λόγος λόγοι λογική Αθήνα", "λόγ*", [0, 1, 2] },
        { "el", "λόγος λόγοι λογική Αθήνα", "ΛΟΓ*", [0, 1, 2] },
        { "el", "λόγος λόγοι λογική Αθήνα", "*θήν*", [3] },
        { "el", "λόγος λόγοι λογική Αθήνα", "λόγος*", [] },
        { "cs", "město městech příliš Dvořák", "MĚS*", [0, 1] },
        { "cs", "město městech příliš Dvořák", "pril*", [2] },
        { "cs", "město městech příliš Dvořák", "*vořá*", [3] },
        { "pl", "książka książki Łódź", "KSIĄ*", [0, 1] },
        { "pl", "książka książki Łódź", "lod*", [2] },
        { "hu", "könyvek könyvben Győr", "KÖNY*", [0, 1] },
        { "hu", "könyvek könyvben Győr", "gyo*", [2] },
        { "ro", "orașul oraşului Țara", "ORAŞ*", [0, 1] },
        { "ro", "orașul oraşului Țara", "ţar*", [2] },
        { "sv", "böcker böckerna boken Åsa", "BÖC*", [0, 1] },
        { "sv", "böcker böckerna boken Åsa", "åsa*", [3] },
        { "sv", "böcker böckerna boken Åsa", "asa*", [] },
        { "da", "bøger bøgerne Ærø", "BØG*", [0, 1] },
        { "da", "bøger bøgerne Ærø", "ær*", [2] },
        { "no", "bøker bøkene Ålesund", "BØK*", [0, 1] },
        { "no", "bøker bøkene Ålesund", "ÅLE*", [2] },
        { "fi", "talossa talojen yöt", "TALO*", [0, 1] },
        { "fi", "talossa talojen yöt", "YÖ*", [2] },
        { "sk", "mačka mačky myš", "MAČ*", [0, 1] },
        { "zh", "北京 北海 上海", "北*", [0, 1] },
        { "zh", "北京 北海 上海", "*海", [1, 2] },
        { "zh", "中国 北京", "中国*", [0] },
        { "ja", "東京 東北 大阪", "東*", [0, 1] },
        { "ko", "서울 서산 부산", "서*", [0, 1] },
        { "th", "กรุงเทพ กรุง เชียงใหม่", "กรุง*", [0, 1] },
        { "lo", "ວຽງຈັນ ປາກເຊ", "ວຽງ*", [0] },
        { "my", "ရန်ကုန် မန္တလေး", "ရန်*", [0] },
        { "km", "ភ្នំពេញ សៀមរាប", "ភ្នំ*", [0] },
    };

    [Theory(DisplayName = "Wildcards: typed text finds the indexed words of every language")]
    [MemberData(nameof(Searches))]
    public void Wildcard_FindsIndexedWords(string language, string words, string search, int[] expected)
    {
        using var directory = Index(language, words);
        using var searcher = new IndexSearcher(directory);
        IAnalyser analyser = LexiconFixtures.CreateAnalyser(language);

        Assert.Equal(expected, Find(searcher, new AnalysingQueryParser("body", analyser), search));
        Assert.Equal(expected, Find(searcher, new AnalysingQueryParser("body", () => LexiconFixtures.CreateAnalyser(language)), search));
    }

    [Fact(DisplayName = "Wildcards: every built-in language is covered")]
    public void Searches_CoverEveryLanguage() =>
        Assert.Equal(AnalyserFactory.SupportedLanguages.Order(), Searches.Select(static row => row.Data.Item1).Distinct().Order());

    [Fact(DisplayName = "Ranges: bounds get the letters of the index")]
    public void Range_BoundsAreNormalised()
    {
        using var directory = Index("de", "Äpfel Birne Kirsche Zitrone");
        using var searcher = new IndexSearcher(directory);
        var parser = new AnalysingQueryParser("body", AnalyserFactory.Create("de"));

        Assert.Equal([0, 1], Find(searcher, parser, "[Ä TO C]"));
        Assert.Equal([2, 3], Find(searcher, parser, "[C TO Zz]"));
    }

    [Fact(DisplayName = "Wildcards: whole words are found in a second field without a stemmer")]
    public void SecondFieldWithoutStemmer_FindsWholeWords()
    {
        using var directory = new MMapDirectory(_root);
        var config = new IndexWriterConfig
        {
            FieldAnalysers =
            {
                ["body"] = AnalyserFactory.Create("en"),
                ["body_words"] = new StandardAnalyser()
            }
        };
        using (var writer = new IndexWriter(directory, config))
        {
            string[] texts = ["Universities of Leeds", "University of York"];
            for (int number = 0; number < texts.Length; number++)
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", texts[number]));
                document.Add(new TextField("body_words", texts[number]));
                document.Add(new StringField("number", number.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                writer.AddDocument(document);
            }
            writer.Commit();
        }
        using var searcher = new IndexSearcher(directory);

        Assert.Equal([], Find(searcher, new AnalysingQueryParser("body", AnalyserFactory.Create("en")), "Universities*"));
        Assert.Equal([0], Find(searcher, new AnalysingQueryParser("body_words", new StandardAnalyser()), "Universities*"));
        Assert.Equal([0], Find(searcher, new AnalysingQueryParser("body_words", new StandardAnalyser()), "*sities"));
    }

    [Fact(DisplayName = "QueryParser gives wildcard text the letters of the index")]
    public void QueryParser_PreparesTheText()
    {
        using var directory = Index("es", "corazón corazones coral");
        using var searcher = new IndexSearcher(directory);
        var parser = new QueryParser("body", AnalyserFactory.Create("es"));

        Assert.Equal([0, 1], Find(searcher, parser, "corazon*"));
        Assert.Equal([0, 1], Find(searcher, parser, "Corazon*"));
        Assert.Equal([0, 1], Find(searcher, parser, "corazón*"));
    }

    private MMapDirectory Index(string language, string words)
    {
        var directory = new MMapDirectory(_root);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = LexiconFixtures.CreateAnalyser(language) });
        int number = 0;
        foreach (string word in words.Split(' '))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", word));
            document.Add(new StringField("number", (number++).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            writer.AddDocument(document);
        }
        writer.Commit();
        return directory;
    }

    private static int[] Find(IndexSearcher searcher, QueryParser parser, string search) =>
        [.. searcher.Search(parser.Parse(search), 100).ScoreDocs
            .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["number"][0], System.Globalization.CultureInfo.InvariantCulture))
            .Order()];
}
