using System.Security.Cryptography;
using System.Text;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Tests.Analysis;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;
using Xunit;

namespace Rowles.Text.Tests;

/// <summary>Lexicon registration and lexicon identities (ADR056).</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Analysers)]
[Collection(LexiconRegistryCollection.Name)]
public sealed class LanguageLexiconTests : IDisposable
{
    public LanguageLexiconTests() => AnalyserFactory.ResetLexicons();

    public void Dispose() => AnalyserFactory.ResetLexicons();

    [Theory]
    [InlineData("zh")]
    [InlineData("zh-Hans")]
    [InlineData("ZH-cn")]
    public void ChineseWithoutRegisteredLexicon_RejectsImplicitCreationAndIdentity(string language)
    {
        Action[] calls =
        [
            () => AnalyserFactory.Create(language),
            () => AnalyserFactory.Create(language, stemmer: null),
            () => AnalyserFactory.GetDefaultAnalysisId(language),
        ];
        foreach (var call in calls)
        {
            var error = Assert.Throws<InvalidOperationException>(call);
            Assert.Contains("UseLexicon", error.Message, StringComparison.Ordinal);
            Assert.Contains("CreateWithLexicon", error.Message, StringComparison.Ordinal);
        }

        var lexicon = LexiconFixtures.Fixture("zh");
        var analyser = AnalyserFactory.CreateWithLexicon(language, lexicon);
        Assert.Equal(AnalyserFactory.GetAnalysisId(language, lexicon), AnalysisIdentity.Of(analyser));
        Assert.Null(AnalyserFactory.GetLexicon(language));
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
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
            unrelated = Task.Run(() =>
            {
                Assert.NotNull(AnalyserFactory.Create("en"));
                Assert.NotEmpty(AnalyserFactory.GetDefaultAnalysisId("en"));
            }, cancellation);
            await unrelated.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
        }
        finally
        {
            release.Set();
            await registration.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
            if (unrelated is not null)
                await unrelated.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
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
    public void Registration_EnablesChineseDefaultPipelineAndIdentity()
    {
        Assert.Throws<InvalidOperationException>(() => AnalyserFactory.GetDefaultAnalysisId("zh"));
        var lexicon = LexiconFixtures.Fixture("zh");

        AnalyserFactory.UseLexicon(lexicon);

        string expected = AnalyserFactory.GetAnalysisId("zh", lexicon);
        Assert.StartsWith("rowles-analysis/zh-lexicon/", expected, StringComparison.Ordinal);
        Assert.EndsWith("+fixture-zh", expected, StringComparison.Ordinal);
        Assert.Equal(expected, AnalyserFactory.GetDefaultAnalysisId("zh-Hans"));
        Assert.Equal(expected, AnalysisIdentity.Of(AnalyserFactory.Create("ZH")));
        Assert.Same(lexicon, AnalyserFactory.GetLexicon("zh-CN"));

        const string text = "敏捷的狐狸跳过了懒惰的狗";
        Assert.Equal(Describe(AnalyserFactory.CreateWithLexicon("zh", lexicon), text), Describe(AnalyserFactory.Create("zh"), text));
        Assert.Equal(["敏捷", "狐狸", "跳过", "懒惰", "狗"], Analyse(AnalyserFactory.Create("zh"), text));
        // The stemmer overload keeps the registered tokeniser.
        Assert.Equal(Describe(AnalyserFactory.Create("zh"), text), Describe(AnalyserFactory.Create("zh", stemmer: null), text));
        // Other languages are unaffected.
        Assert.Equal("rowles-analysis/ja/0.3.0", AnalyserFactory.GetDefaultAnalysisId("ja"));
    }

    [Fact]
    public void Registration_IsOncePerLanguage()
    {
        AnalyserFactory.UseLexicon(LexiconFixtures.Fixture("th"));

        // The same identity again does nothing; a different one is refused.
        AnalyserFactory.UseLexicon(LanguageLexicon.FromFile("th", Path.Combine(LexiconFixtures.Root, "th.txt"), "fixture-th"));
        var exception = Assert.Throws<InvalidOperationException>(() =>
            AnalyserFactory.UseLexicon(LanguageLexicon.FromFile("th", Path.Combine(LexiconFixtures.Root, "th.txt"), "other")));
        Assert.Contains("fixture-th", exception.Message, StringComparison.Ordinal);

        // Another language has its own.
        AnalyserFactory.UseLexicon(LexiconFixtures.Fixture("lo"));
        Assert.Equal("fixture-lo", AnalyserFactory.GetLexicon("lo")!.Identity);
        Assert.Equal("fixture-th", AnalyserFactory.GetLexicon("th")!.Identity);

        AnalyserFactory.ResetLexicons();
        Assert.Null(AnalyserFactory.GetLexicon("th"));
        Assert.Equal("rowles-analysis/th/0.1.0", AnalyserFactory.GetDefaultAnalysisId("th"));
    }

    [Fact]
    public void RegistrationOnDemand_LoadsTheDataAtFirstUseAndOnce()
    {
        int opened = 0;
        AnalyserFactory.UseLexiconOnDemand(LanguageLexicon.FromStream("zh", () =>
        {
            opened++;
            return new MemoryStream("狐狸 5\n狗 1\n"u8.ToArray());
        }, "on-demand"));

        // Asking what is registered, or for the identity that an index records, needs no data.
        Assert.Equal("on-demand", AnalyserFactory.GetLexicon("zh")!.Identity);
        Assert.EndsWith("+on-demand", AnalyserFactory.GetDefaultAnalysisId("zh"), StringComparison.Ordinal);
        Assert.NotNull(AnalyserFactory.Create("en"));
        Assert.Equal(0, opened);

        Assert.Equal(["狐狸", "狗"], Analyse(AnalyserFactory.Create("zh"), "狐狸狗"));
        Assert.Equal(["狗"], Analyse(AnalyserFactory.Create("zh"), "狗"));
        Assert.Equal(1, opened);
        Assert.Throws<InvalidOperationException>(() =>
            AnalyserFactory.UseLexiconOnDemand(LanguageLexicon.FromStream("zh", () => Stream.Null, "other")));
    }

    [Fact]
    public void RegistrationOnDemand_ReportsMalformedDataWhenTheLanguageIsUsed()
    {
        AnalyserFactory.UseLexiconOnDemand(LanguageLexicon.FromStream("zh", () => new MemoryStream(Encoding.UTF8.GetBytes("狗 many\n")), "bad"));

        Assert.NotNull(AnalyserFactory.Create("en"));
        Assert.Throws<InvalidDataException>(() => AnalyserFactory.Create("zh"));
    }

    [Fact]
    public void Registration_ValidatesTheDataBeforeRegistering()
    {
        var malformed = LanguageLexicon.FromStream("zh", () => new MemoryStream(Encoding.UTF8.GetBytes("狗 many\n")), "bad");

        Assert.Throws<InvalidDataException>(() => AnalyserFactory.UseLexicon(malformed));
        Assert.Null(AnalyserFactory.GetLexicon("zh"));
        Assert.Throws<InvalidDataException>(() => AnalyserFactory.UseLexicon(
            "ja", () => new MemoryStream(Encoding.UTF8.GetBytes("not a codec")), "bad"));
        Assert.Null(AnalyserFactory.GetLexicon("ja"));
    }

    [Fact]
    public void Lexicon_ValidatesItsLanguageAndIdentity()
    {
        Assert.Throws<NotSupportedException>(() => LanguageLexicon.FromStream("en", () => Stream.Null, "x"));
        Assert.Throws<ArgumentException>(() => LanguageLexicon.FromStream("zh", () => Stream.Null, "has space"));
        Assert.Throws<ArgumentException>(() => LanguageLexicon.FromStream("zh", () => Stream.Null, ""));
        Assert.Throws<ArgumentException>(() => LanguageLexicon.FromStream("zh", () => Stream.Null, "a\u0001b"));
        Assert.Throws<ArgumentException>(() => LanguageLexicon.FromStream("zh", () => Stream.Null, new string('x', LanguageLexicon.MaxIdentityLength + 1)));
        Assert.Throws<ArgumentNullException>(() => LanguageLexicon.FromStream("zh", null!, "x"));
        Assert.Throws<ArgumentException>(() => AnalyserFactory.CreateWithLexicon("zh", LexiconFixtures.Fixture("th")));
        Assert.Throws<ArgumentException>(() => AnalyserFactory.GetAnalysisId("ja", LexiconFixtures.Fixture("ko")));
        Assert.Equal("zh", LanguageLexicon.FromStream("ZH-Hant-TW", () => Stream.Null, "x").LanguageCode);
    }

    [Fact]
    public void FileLexicon_DefaultIdentity_IsTheContentHashOrTheCodecIdentity()
    {
        string text = Path.Combine(LexiconFixtures.Root, "zh.txt");
        string hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(text)))[..16];
        Assert.Equal($"sha256:{hash}", LanguageLexicon.FromFile("zh", text).Identity);

        string codec = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), $"lexicon_{Guid.NewGuid():N}.jlc");
        File.WriteAllBytes(codec, LexiconFixtures.Codec("ja"));
        try
        {
            var lexicon = LanguageLexicon.FromFile("ja", codec);
            // The compiler gives a dictionary its identity, from its sources.
            string identity = MeCabDictionaryCompiler.Compile(Path.Combine(LexiconFixtures.Root, "ja-mecab"), new MemoryStream(), LexiconFixtures.CompilerOptions("ja"));
            Assert.StartsWith("fixture-ja/1+sha256:", identity, StringComparison.Ordinal);
            Assert.Equal(identity, lexicon.Identity);
            Assert.Equal(["日本語", "窓"], Analyse(AnalyserFactory.CreateWithLexicon("ja", lexicon), "日本語の窓から"));
        }
        finally
        {
            // The lexicon keeps the file open for the life of the process on some platforms.
            try { File.Delete(codec); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void LexiconPipelines_UseTheLanguagesStopWordsWithoutStemming()
    {
        // の and から are Japanese stop words.
        Assert.Equal(["日本語", "窓"], Analyse(AnalyserFactory.CreateWithLexicon("ja", LexiconFixtures.Fixture("ja")), "日本語の窓から"));
        Assert.Equal(["ภาษา", "ไทย"], Analyse(AnalyserFactory.CreateWithLexicon("th", LexiconFixtures.Fixture("th")), "ภาษาไทย"));
        Assert.Equal(["ภาษาไทย"], Analyse(AnalyserFactory.Create("th"), "ภาษาไทย"));
        // Every word of each word list comes out as it is, unless it is a stop word.
        foreach (string code in new[] { "zh", "th", "lo", "my", "km" })
        {
            var analyser = AnalyserFactory.CreateWithLexicon(code, LexiconFixtures.Fixture(code));
            string[] words = [.. File.ReadAllLines(Path.Combine(LexiconFixtures.Root, $"{code}.txt"))
                .Where(static line => line.Length > 0 && line[0] != '#').Select(static line => line.Split(' '))
                // A word with a frequency of nought is not a word.
                .Where(static parts => parts.Length < 2 || parts[1] != "0").Select(static parts => parts[0])];
            // Only Chinese of these has stop words.
            var stopWords = StopWords.ForLanguage(code) ?? [];
            Assert.Equal(code == "zh", words.Any(stopWords.Contains));
            Assert.All(words, word => Assert.Equal(stopWords.Contains(word) ? [] : [word], Analyse(analyser, word)));
        }
    }

    private static string[] Analyse(IAnalyser analyser, string text)
    {
        var sink = new MaterialisingTokenSink();
        analyser.Analyse(text, sink);
        return sink.Tokens.Select(static token => token.Text).ToArray();
    }

    private static string[] Describe(IAnalyser analyser, string text)
    {
        var sink = new MaterialisingTokenSink();
        analyser.Analyse(text, sink);
        return sink.Tokens.Select(static token => $"{token.Text} {token.StartOffset} {token.EndOffset} {token.PositionIncrement}").ToArray();
    }
}

/// <summary>Serialises tests that register process-wide lexicons.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LexiconRegistryCollection
{
    public const string Name = "Lexicon registry";
}
