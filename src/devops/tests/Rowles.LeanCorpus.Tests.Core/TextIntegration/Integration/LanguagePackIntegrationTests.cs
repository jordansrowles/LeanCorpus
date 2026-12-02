using Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;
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

    [Fact]
    public void EmbeddedStorage_RejectsAPositionBeyondTheStream_AndClosesIt()
    {
        var stream = Assert.IsAssignableFrom<UnmanagedMemoryStream>(LexiconFixtures.OpenPack("ja"));
        stream.Position = stream.Length + 1;
        Assert.Throws<InvalidDataException>(() => LexiconStorage.FromStream(stream));
        Assert.False(stream.CanRead);
    }

    [Theory]
    [InlineData(65536, 65536)]
    [InlineData(32768, 32768)]
    public void Compiler_RejectsMatrixDimensionsThatExceedTheCodecLimit(int forward, int backward)
    {
        string temporary = Path.Combine(_fixture.Path, $"matrix_limit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporary);
        try
        {
            foreach (string file in Directory.GetFiles(Path.Combine(LexiconFixtures.Root, "ja-mecab")))
                File.Copy(file, Path.Combine(temporary, Path.GetFileName(file)));
            File.WriteAllText(Path.Combine(temporary, "matrix.def"), $"{forward} {backward}\n");
            using var output = new MemoryStream();
            var error = Assert.Throws<InvalidDataException>(() =>
                MeCabDictionaryCompiler.Compile(temporary, output, LexiconFixtures.CompilerOptions("ja")));
            Assert.Contains("matrix.def", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
    }

    [Fact]
    public void EmbeddedStorage_RejectsReadsAfterDisposal()
    {
        var stream = Assert.IsAssignableFrom<UnmanagedMemoryStream>(LexiconFixtures.OpenPack("ja"));
        using var storage = LexiconStorage.FromStream(stream);
        Assert.Equal("JLC1"u8.ToArray(), storage.Read(0, 4).ToArray());
        storage.Dispose();
        Assert.Throws<ObjectDisposedException>(() => storage.Read(0, 4));
    }

    [Theory]
    [InlineData(-1L, 1)]
    [InlineData(0L, -1)]
    [InlineData(long.MaxValue, 1)]
    [InlineData(0L, int.MaxValue)]
    public void EmbeddedStorage_RejectsOutOfBoundsReads(long offset, int count)
    {
        using var storage = LexiconStorage.FromStream(LexiconFixtures.OpenPack("ja"));
        Assert.Throws<EndOfStreamException>(() => storage.Read(offset, count));
        Assert.Empty(storage.Read(storage.Length, 0).ToArray());
        Assert.Throws<EndOfStreamException>(() => storage.Read(storage.Length, 1));
    }

    [Fact]
    public async Task DictionaryLease_ReleasesTheLockWhenATokenSinkThrows()
    {
        using var dictionary = new JapaneseDictionary(new MemoryStream(LexiconFixtures.Codec("ja")));
        var tokeniser = new JapaneseTokeniser(dictionary);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Task.Run(() => tokeniser.Tokenise("日本語", new ThrowingSink()), TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        await Task.Run(dictionary.Dispose, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            Task.Run(() => tokeniser.Tokenise("日本語", new ThrowingSink()), TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        // The failed entry on a disposed dictionary must also release its read lock.
        await Task.Run(dictionary.Dispose, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private sealed class ThrowingSink : ISpanTokenSink
    {
        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset,
            string type = Token.DefaultType, int positionIncrement = 1, byte[]? payload = null)
            => throw new InvalidOperationException("Test sink failure.");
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
