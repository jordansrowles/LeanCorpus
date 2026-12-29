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
[Collection(LanguagePackRegistryCollection.Name)]
public sealed class LanguagePackIntegrationTests : IClassFixture<TestDirectoryFixture>, IDisposable
{
    private readonly TestDirectoryFixture _fixture;

    public LanguagePackIntegrationTests(TestDirectoryFixture fixture)
    {
        _fixture = fixture;
        AnalyserFactory.ResetLexicons();
    }

    public void Dispose() => AnalyserFactory.ResetLexicons();

    [Fact]
    public void ChineseDefault_RequiresRegistrationAndRecordsTheLexiconIdentity()
    {
        Assert.Throws<InvalidOperationException>(() => AnalyserFactory.Create("zh"));
        Assert.Throws<InvalidOperationException>(() => AnalyserFactory.Create("zh-Hans", stemmer: null));
        Assert.Throws<InvalidOperationException>(() => AnalyserFactory.GetDefaultAnalysisId("zh"));

        var lexicon = LexiconFixtures.Fixture("zh");
        var explicitAnalyser = AnalyserFactory.CreateWithLexicon("zh", lexicon);
        Assert.Equal(AnalyserFactory.GetAnalysisId("zh", lexicon), AnalysisIdentity.Of(explicitAnalyser));
        Assert.Null(AnalyserFactory.GetLexicon("zh"));

        AnalyserFactory.UseLexicon(lexicon);
        Assert.Equal(AnalysisIdentity.Of(explicitAnalyser), AnalysisIdentity.Of(AnalyserFactory.Create("zh-Hans")));
        Assert.Equal(AnalysisIdentity.Of(explicitAnalyser), AnalyserFactory.GetDefaultAnalysisId("zh"));
    }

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

    [Theory]
    [InlineData("ja", "日本語の窓から", "日本語|窓")]
    [InlineData("ko", "가곡역", "가곡|역")]
    public void Review_MappedViewStreamsUseTheCopyFallback(string code, string text, string expected)
    {
        byte[] bytes = LexiconFixtures.Codec(code);
        using var mapping = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(null, bytes.Length);
        using (var output = mapping.CreateViewStream())
            output.Write(bytes);
        using var view = mapping.CreateViewStream(0, bytes.Length, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
        var lexicon = LanguageLexicon.FromStream(code, () => view, "mapped-fixture");
        var sink = new MaterialisingTokenSink();
        AnalyserFactory.CreateWithLexicon(code, lexicon).Analyse(text, sink);
        Assert.Equal(expected.Split('|'), sink.Tokens.Select(static token => token.Text));
        Assert.False(view.CanRead);
    }

    [Theory]
    [InlineData("zh", "")]
    [InlineData("zh", "# comment\n  \n")]
    [InlineData("th", "")]
    [InlineData("th", "# comment\n  \n")]
    public void Review_EmptyStreamDataIsInvalidData(string code, string content)
    {
        var lexicon = LanguageLexicon.FromStream(code,
            () => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)), "empty-fixture");
        Assert.Throws<InvalidDataException>(() => AnalyserFactory.CreateWithLexicon(code, lexicon));
    }

    [Theory]
    [InlineData("count")]
    [InlineData("empty-component")]
    [InlineData("truncated-component")]
    [InlineData("odd-section")]
    public void Review_CrcValidMalformedDecompositionsAreRejectedAtOpen(string corruption)
    {
        byte[] bytes = (byte[])LexiconFixtures.Codec("ko").Clone();
        int sections = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
        for (int i = 0; i < sections; i++)
        {
            var descriptor = bytes.AsSpan(JapaneseLanguageCodec.HeaderSize + i * JapaneseLanguageCodec.EntrySize,
                JapaneseLanguageCodec.EntrySize);
            if (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(descriptor) != (int)JapaneseCodecSection.Decompositions)
                continue;
            int offset = checked((int)System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(descriptor[8..]));
            int length = checked((int)System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(descriptor[16..]));
            if (corruption == "odd-section")
            {
                length--;
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(descriptor[16..], length);
            }
            else
            {
                int field = corruption == "count" ? offset : offset + sizeof(char);
                ushort value = corruption == "truncated-component" ? ushort.MaxValue : (ushort)0;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(field), value);
            }
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(descriptor[24..],
                JapaneseCrc32.Compute(bytes.AsSpan(offset, length)));
        }
        using var stream = new MemoryStream(bytes);
        var error = Assert.Throws<InvalidDataException>(() => new KoreanDictionary(stream));
        Assert.Contains("decomposition", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Review_RegistrationLoadingDoesNotBlockOtherLanguages()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellation = TestContext.Current.CancellationToken;
        var lexicon = LanguageLexicon.FromStream("zh", () =>
        {
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(60), cancellation))
                throw new TimeoutException("The fixture load was not released.");
            return new MemoryStream("狗 1\n"u8.ToArray());
        }, "blocked-fixture");
        var registration = Task.Run(() => AnalyserFactory.UseLexicon(lexicon), cancellation);
        Task? unrelated = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(50), cancellation);
            unrelated = Task.Run(() =>
            {
                Assert.NotNull(AnalyserFactory.Create("en"));
                Assert.NotEmpty(AnalyserFactory.GetDefaultAnalysisId("en"));
            }, cancellation);
            await unrelated.WaitAsync(TimeSpan.FromSeconds(50), cancellation);
        }
        finally
        {
            release.Set();
            await registration.WaitAsync(TimeSpan.FromSeconds(50), cancellation);
            if (unrelated is not null)
                await unrelated.WaitAsync(TimeSpan.FromSeconds(50), cancellation);
        }
    }

    [Fact]
    public async Task Review_RegistrationRechecksAfterLoading()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellation = TestContext.Current.CancellationToken;
        var delayed = LanguageLexicon.FromStream("zh", () =>
        {
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(60), cancellation))
                throw new TimeoutException("The fixture load was not released.");
            return new MemoryStream("狗 1\n"u8.ToArray());
        }, "delayed-fixture");
        var registration = Task.Run(() => AnalyserFactory.UseLexicon(delayed), cancellation);
        Task? winner = null;
        Exception? registrationFailure;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
            winner = Task.Run(() => AnalyserFactory.UseLexicon("zh",
                () => new MemoryStream("猫 1\n"u8.ToArray()), "winning-fixture"), cancellation);
            await winner.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
        }
        finally
        {
            release.Set();
            registrationFailure = await Record.ExceptionAsync(() =>
                registration.WaitAsync(TimeSpan.FromSeconds(10), cancellation));
            if (winner is not null)
                await Record.ExceptionAsync(() => winner.WaitAsync(TimeSpan.FromSeconds(10), cancellation));
        }
        Assert.IsType<InvalidOperationException>(registrationFailure);
        Assert.Equal("winning-fixture", AnalyserFactory.GetLexicon("zh")!.Identity);
    }

    [Fact]
    public void Review_DuplicateExplicitRegistrationDoesNotOpenUnusedData()
    {
        AnalyserFactory.UseLexicon("zh", () => new MemoryStream("狗 1\n"u8.ToArray()), "duplicate-fixture");
        AnalyserFactory.UseLexicon("zh", () => throw new IOException("Unused duplicate was opened."), "duplicate-fixture");
        Assert.Equal("duplicate-fixture", AnalyserFactory.GetLexicon("zh")!.Identity);
    }

    [Fact]
    public void Review_LoadFailuresAreCached_AndAFreshInstanceCanRetry()
    {
        int opens = 0;
        Stream Open()
        {
            if (++opens == 1)
                throw new IOException("Transient fixture failure.");
            return new MemoryStream("狗 1\n"u8.ToArray());
        }
        var first = LanguageLexicon.FromStream("zh", Open, "retry-fixture");
        Assert.Throws<IOException>(() => AnalyserFactory.CreateWithLexicon("zh", first));
        Assert.Throws<IOException>(() => AnalyserFactory.CreateWithLexicon("zh", first));
        Assert.Equal(1, opens);
        var retry = LanguageLexicon.FromStream("zh", Open, "retry-fixture");
        Assert.NotNull(AnalyserFactory.CreateWithLexicon("zh", retry));
        Assert.Equal(2, opens);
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

    [Fact(DisplayName = "Language packs: the compiler in Core gives the bytes that Rowles.Text gives")]
    public void Compiler_GivesTheSameBytesInBothBuilds()
    {
        // Compiler_IsDeterministic in the tests of Rowles.Text checks its build against the same two values.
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

        // The row leaves nothing behind: without it only the recorded hash of the sources differs, which has a fixed length.
        File.Delete(Path.Combine(temporary, "empty.csv"));
        using var without = new MemoryStream();
        MeCabDictionaryCompiler.Compile(temporary, without, LexiconFixtures.CompilerOptions("ja"));
        Assert.Equal(without.Length, output.Length);
    }

    [Fact(DisplayName = "Language packs: a codec file is read through the Store")]
    public void CodecFile_ReadsThroughTheStore()
    {
        string path = Path.Combine(SubDir("codec-file"), "fixture.jlc");
        File.WriteAllBytes(path, LexiconFixtures.Codec("ko"));

        Assert.Equal("IndexInputStorage", LexiconStorage.OpenFile(path).GetType().Name);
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

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LanguagePackRegistryCollection
{
    public const string Name = "Language pack registry";
}
