using System.Security.Cryptography;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Analysis;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core;

/// <summary>
/// Language packs through Core's source-included analysis (ADR021, ADR056): the same inputs give the
/// same tokens as in Rowles.Text, codecs read through the Store, and lexicon identities are
/// enforced by the index (ADR051). The pack tests need the data from <c>./devops lexicon build</c>.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.TextIntegration)]
public sealed class LanguagePackIntegrationTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public LanguagePackIntegrationTests(TestDirectoryFixture fixture) => _fixture = fixture;

    public static TheoryData<string> Languages() => new(LexiconFixtures.Languages);

    [Theory(DisplayName = "Language packs: Core produces the tokens Rowles.Text records")]
    [MemberData(nameof(Languages))]
    public void PackPipeline_ProducesTheRecordedTokens(string code)
    {
        var (_, text, expected) = LexiconFixtures.PackCases.Single(item => item.Code == code);
        var sink = new MaterialisingTokenSink();
        AnalyserFactory.CreateWithLexicon(code, LexiconFixtures.Pack(code)).Analyse(text, sink);

        Assert.Equal(expected, sink.Tokens.Select(static token => $"{token.Text} {token.StartOffset} {token.EndOffset}"));
    }

    [Fact(DisplayName = "Language packs: the compiler gives Core and Rowles.Text the same bytes")]
    public void Compiler_GivesTheSameBytesInBothBuilds()
    {
        Assert.Equal(LexiconFixtures.JapaneseFixtureCodecSha256, Convert.ToHexStringLower(SHA256.HashData(LexiconFixtures.Codec("ja"))));
        Assert.Equal(LexiconFixtures.KoreanFixtureCodecSha256, Convert.ToHexStringLower(SHA256.HashData(LexiconFixtures.Codec("ko"))));
    }

    [Fact(DisplayName = "Language packs: the Core compiler discards UniDic empty-surface rows")]
    public void Compiler_DiscardsEmptySurfaceRows()
    {
        string source = Path.Combine(LexiconFixtures.Root, "ja-mecab");
        string temporary = SubDir("empty-surface");
        foreach (string file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(temporary, Path.GetFileName(file)));
        File.WriteAllText(Path.Combine(temporary, "empty.csv"), ",1,2,100,ignored\n");
        using var output = new MemoryStream();
        MeCabDictionaryCompiler.Compile(temporary, output, LexiconFixtures.CompilerOptions("ja"));
        var lexicon = LanguageLexicon.FromStream("ja", () => new MemoryStream(output.ToArray()), "empty-surface-fixture");
        var sink = new MaterialisingTokenSink();
        AnalyserFactory.CreateWithLexicon("ja", lexicon).Analyse("日本語の窓から", sink);

        Assert.Equal(["日本語", "窓"], sink.Tokens.Select(static token => token.Text));
    }

    [Fact(DisplayName = "Language packs: a codec file is read through the Store")]
    public void CodecFile_ReadsThroughTheStore()
    {
        string path = Path.Combine(SubDir("codec-file"), "fixture.jlc");
        File.WriteAllBytes(path, LexiconFixtures.Codec("ko"));

        var lexicon = LanguageLexicon.FromFile("ko", path);
        var sink = new MaterialisingTokenSink();
        AnalyserFactory.CreateWithLexicon("ko", lexicon).Analyse("가곡역에서 친구를", sink);

        Assert.StartsWith("fixture-ko/1+sha256:", lexicon.Identity, StringComparison.Ordinal);
        Assert.Equal(["가곡", "역", "친구"], sink.Tokens.Select(static token => token.Text));
    }

    [Fact(DisplayName = "Language packs: an index finds pack-segmented words and records the lexicon identity")]
    public void Index_SearchesAndEnforcesTheLexiconIdentity()
    {
        var pack = LexiconFixtures.Pack("zh");
        var analyser = AnalyserFactory.CreateWithLexicon("zh", pack);
        string path = SubDir("zh-pack");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = analyser }))
        {
            writer.AddDocument(Doc("tsinghua", "我来到北京清华大学"));
            writer.AddDocument(Doc("prc", "中华人民共和国成立了"));
            writer.Commit();
        }

        using (var directory = new MMapDirectory(path))
        {
            using var searcher = new IndexSearcher(directory);
            var parser = new QueryParser("body", analyser);
            Assert.Equal(["tsinghua"], Ids(searcher, parser.Parse("清华大学")));
            Assert.Equal(["prc"], Ids(searcher, parser.Parse("中华人民共和国")));
            Assert.Equal(AnalyserFactory.GetAnalysisId("zh", pack), IndexAnalysisIdentities.Read(directory)!["body"]);

            // A different lexicon is a different identity, so the index refuses it.
            var fixture = AnalyserFactory.CreateWithLexicon("zh", LexiconFixtures.Fixture("zh"));
            Assert.Throws<AnalysisIdentityMismatchException>(() => new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = fixture }));
        }
    }

    private static string[] Ids(IndexSearcher searcher, Query query)
        => searcher.Search(query, 100, TestContext.Current.CancellationToken).ScoreDocs
            .Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0]).Order(StringComparer.Ordinal).ToArray();

    private static LeanDocument Doc(string id, string body)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id, stored: true));
        document.Add(new TextField("body", body));
        return document;
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }
}
