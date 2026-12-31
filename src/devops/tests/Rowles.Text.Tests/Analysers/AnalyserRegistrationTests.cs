using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Stemmers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;
using Xunit;

namespace Rowles.Text.Tests;

/// <summary>
/// Analysers that an application registers by name. Registrations last for the life of the process, so every test uses
/// names of its own.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Analysers)]
public sealed class AnalyserRegistrationTests
{
    [Fact(DisplayName = "Analyser registration: a registered analyser is created by its name, in any case")]
    public void Create_ReturnsTheRegisteredAnalyser()
    {
        AnalyserFactory.Register("Shop.Products", "tests/shop-products/1", Folding);

        foreach (string name in new[] { "Shop.Products", "shop.products", "SHOP.PRODUCTS" })
        {
            var analyser = AnalyserFactory.Create(name);
            Assert.Equal(["creme", "brulee"], Terms(analyser, "Crème BRÛLÉE"));
            Assert.Equal("tests/shop-products/1", AnalysisIdentity.Of(analyser));
            Assert.Equal("tests/shop-products/1", AnalyserFactory.GetDefaultAnalysisId(name));
        }
    }

    [Fact(DisplayName = "Analyser registration: the function runs for each analyser, and not at registration")]
    public void Create_CallsTheFunctionEachTime()
    {
        int calls = 0;
        AnalyserFactory.Register("calls.counted", "tests/calls-counted/1", () =>
        {
            calls++;
            return Folding();
        });
        Assert.Equal(0, calls);
        _ = AnalyserFactory.GetDefaultAnalysisId("calls.counted");
        Assert.Equal(0, calls);

        Assert.NotSame(AnalyserFactory.Create("calls.counted"), AnalyserFactory.Create("calls.counted"));
        Assert.Equal(2, calls);
    }

    [Fact(DisplayName = "Analyser registration: thread-local copies keep the identity and the output")]
    public void ThreadLocalCopies_KeepTheIdentity()
    {
        AnalyserFactory.Register("copies.kept", "tests/copies-kept/1", Folding);

        var copy = Assert.IsAssignableFrom<IThreadLocalAnalyser>(AnalyserFactory.Create("copies.kept")).CreateThreadLocalAnalyser();

        Assert.Equal("tests/copies-kept/1", AnalysisIdentity.Of(copy));
        Assert.Equal(["cafe"], Terms(copy, "Café"));
        Assert.True(Assert.IsAssignableFrom<ITermNormaliser>(copy).TryNormalise("Café", out string normalised));
        Assert.Equal("cafe", normalised);
    }

    [Fact(DisplayName = "Analyser registration: the list has every registered name and is a copy")]
    public void RegisteredAnalysers_ListsTheNames()
    {
        AnalyserFactory.Register("listed.b", "tests/listed-b/1", Folding);
        var before = AnalyserFactory.RegisteredAnalysers;
        AnalyserFactory.Register("Listed.A", "tests/listed-a/1", Folding);
        var after = AnalyserFactory.RegisteredAnalysers;

        Assert.DoesNotContain("Listed.A", before);
        Assert.Equal(["Listed.A", "listed.b"], after.Where(static name => name.StartsWith("listed", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain("listed.b", AnalyserFactory.SupportedLanguages);
    }

    #region Collisions

    [Fact(DisplayName = "Analyser registration: the same name and identity again keeps the first function")]
    public void SameNameAndIdentity_DoesNothing()
    {
        AnalyserFactory.Register("again.same", "tests/again-same/1", Folding);
        AnalyserFactory.Register("AGAIN.same", "tests/again-same/1", static () => throw new InvalidOperationException("The second function was used."));

        Assert.Equal(["cafe"], Terms(AnalyserFactory.Create("again.same"), "Café"));
        Assert.Single(AnalyserFactory.RegisteredAnalysers, static name => name.Equals("again.same", StringComparison.OrdinalIgnoreCase));
    }

    [Theory(DisplayName = "Analyser registration: a name cannot get another identity")]
    [InlineData("tests/name-taken/2")]
    [InlineData("tests/Name-Taken/1")]
    public void SameName_AnotherIdentity_IsRefused(string identity)
    {
        AnalyserFactory.Register("name.taken", "tests/name-taken/1", Folding);

        var exception = Assert.Throws<InvalidOperationException>(() => AnalyserFactory.Register("NAME.taken", identity, Folding));

        Assert.Contains("name.taken", exception.Message, StringComparison.Ordinal);
        Assert.Contains("tests/name-taken/1", exception.Message, StringComparison.Ordinal);
        Assert.Contains(identity, exception.Message, StringComparison.Ordinal);
        Assert.Equal("tests/name-taken/1", AnalyserFactory.GetDefaultAnalysisId("name.taken"));
    }

    [Fact(DisplayName = "Analyser registration: two names cannot share an identity")]
    public void SameIdentity_AnotherName_IsRefused()
    {
        AnalyserFactory.Register("identity.first", "tests/identity-shared/1", Folding);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            AnalyserFactory.Register("identity.second", "tests/identity-shared/1", static () => new KeywordAnalyser()));

        Assert.Contains("identity.first", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("identity.second", AnalyserFactory.RegisteredAnalysers);
        Assert.Throws<NotSupportedException>(() => AnalyserFactory.Create("identity.second"));

        // The refused name is still free.
        AnalyserFactory.Register("identity.second", "tests/identity-second/1", Folding);
        Assert.Equal("tests/identity-second/1", AnalysisIdentity.Of(AnalyserFactory.Create("identity.second")));
    }

    [Fact(DisplayName = "Analyser registration: no name that stands for a built-in language is accepted")]
    public void BuiltInLanguages_CannotBeTaken()
    {
        foreach (string language in AnalyserFactory.SupportedLanguages.Concat(["nb", "nn"]))
        {
            string? before = IdentityOrNull(language, AnalyserFactory.GetDefaultAnalysisId);
            foreach (string name in new[] { language, language.ToUpperInvariant(), language + "-products", language + "-" })
            {
                var exception = Assert.Throws<ArgumentException>("name", () => AnalyserFactory.Register(name, "tests/taken-" + name + "/1", Folding));
                Assert.Contains("built-in language", exception.Message, StringComparison.Ordinal);
            }
            Assert.Equal(before, IdentityOrNull(language, static code => AnalysisIdentity.Of(AnalyserFactory.Create(code))));
        }
    }

    [Theory(DisplayName = "Analyser registration: a language may come after the first hyphen")]
    [InlineData("products-en")]
    [InlineData("english")]
    [InlineData("tr")]
    [InlineData("myapp")]
    public void NamesThatAreNotALanguage_AreAccepted(string name)
    {
        AnalyserFactory.Register(name, $"tests/accepted-{name}/1", Folding);
        Assert.Equal($"tests/accepted-{name}/1", AnalysisIdentity.Of(AnalyserFactory.Create(name)));
    }

    [Theory(DisplayName = "Analyser registration: standard and keyword are taken")]
    [InlineData("standard")]
    [InlineData("Standard")]
    [InlineData("keyword")]
    [InlineData("KEYWORD")]
    public void ReservedNames_AreRefused(string name) =>
        Assert.Throws<ArgumentException>("name", () => AnalyserFactory.Register(name, "tests/reserved/1", Folding));

    [Fact(DisplayName = "Analyser registration: no built-in identity is accepted")]
    public void BuiltInIdentities_CannotBeTaken()
    {
        string[] identities =
        [
            .. AnalyserFactory.SupportedLanguages.Select(static language => IdentityOrNull(language, AnalyserFactory.GetDefaultAnalysisId)).OfType<string>(),
            AnalyserFactory.GetAnalysisId("zh", LanguageLexicon.FromStream("zh", static () => new MemoryStream("狗 1\n"u8.ToArray()), "tests-words")),
            AnalysisIdentity.Of(new StandardAnalyser())!,
            AnalysisIdentity.Of(new StemmedAnalyser())!,
            "Rowles-Analysis/de/3.2.0",
            "rowles-analysis/products/1"
        ];
        foreach (string identity in identities)
            Assert.Throws<ArgumentException>("analysisId", () => AnalyserFactory.Register("identity.builtin", identity, Folding));
        Assert.DoesNotContain("identity.builtin", AnalyserFactory.RegisteredAnalysers);
    }

    [Fact(DisplayName = "Analyser registration: an analyser that declares another identity is refused")]
    public void AnalyserWithAnotherIdentity_IsRefused()
    {
        AnalyserFactory.Register("declares.old", "tests/declares/2", static () => AnalysisIdentity.Assign(Folding(), "tests/declares/1"));
        AnalyserFactory.Register("declares.german", "tests/declares-german/1", static () => AnalyserFactory.Create("de"));

        var old = Assert.Throws<InvalidOperationException>(() => AnalyserFactory.Create("declares.old"));
        Assert.Contains("tests/declares/1", old.Message, StringComparison.Ordinal);
        Assert.Contains("tests/declares/2", old.Message, StringComparison.Ordinal);
        // Its output changes with the built-in identity, which the application's own would hide.
        Assert.Throws<InvalidOperationException>(() => AnalyserFactory.Create("declares.german"));
    }

    [Fact(DisplayName = "Analyser registration: an analyser that declares the same identity is returned as it is")]
    public void AnalyserWithTheSameIdentity_IsReturned()
    {
        var own = AnalysisIdentity.Assign(Folding(), "tests/declares-same/1");
        AnalyserFactory.Register("declares.same", "tests/declares-same/1", () => own);
        Assert.Same(own, AnalyserFactory.Create("declares.same"));
    }

    [Fact(DisplayName = "Analyser registration: when threads race for a name, one identity wins")]
    public async Task RacingForAName_OneIdentityWins()
    {
        const int Threads = 8;
        for (int round = 0; round < 50; round++)
        {
            string name = $"race.name.{round}";
            bool[] won = await RaceAsync(Threads, thread => AnalyserFactory.Register(name, $"tests/race-name-{round}/{thread}", Folding));
            int winner = Assert.Single(Enumerable.Range(0, Threads), thread => won[thread]);
            Assert.Equal($"tests/race-name-{round}/{winner}", AnalyserFactory.GetDefaultAnalysisId(name));
        }
    }

    [Fact(DisplayName = "Analyser registration: when threads race for an identity, one name wins")]
    public async Task RacingForAnIdentity_OneNameWins()
    {
        const int Threads = 8;
        for (int round = 0; round < 50; round++)
        {
            string prefix = $"race.identity.{round}.";
            bool[] won = await RaceAsync(Threads, thread => AnalyserFactory.Register(prefix + thread, $"tests/race-identity/{round}", Folding));
            int winner = Assert.Single(Enumerable.Range(0, Threads), thread => won[thread]);
            Assert.Equal(prefix + winner, Assert.Single(AnalyserFactory.RegisteredAnalysers, name => name.StartsWith(prefix, StringComparison.Ordinal)));
        }
    }

    #endregion

    #region Mistakes

    [Theory(DisplayName = "Analyser registration: a name that is not valid is refused")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("two words")]
    [InlineData("tab\tname")]
    [InlineData("line\n")]
    [InlineData("null\0")]
    public void InvalidNames_AreRefused(string name) =>
        Assert.Throws<ArgumentException>("name", () => AnalyserFactory.Register(name, "tests/invalid-name/1", Folding));

    [Fact(DisplayName = "Analyser registration: the longest name is 128 characters")]
    public void NameLength_HasALimit()
    {
        string longest = "length." + new string('x', AnalyserFactory.MaxNameLength - 7);
        AnalyserFactory.Register(longest, "tests/length/1", Folding);
        Assert.NotNull(AnalyserFactory.Create(longest));
        Assert.Throws<ArgumentException>("name", () => AnalyserFactory.Register(longest + "x", "tests/length/2", Folding));
    }

    [Theory(DisplayName = "Analyser registration: an identity that is not valid is refused")]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData(AnalysisIdentity.Unidentified)]
    public void InvalidIdentities_AreRefused(string identity) =>
        Assert.Throws<ArgumentException>("analysisId", () => AnalyserFactory.Register("identity.invalid", identity, Folding));

    [Fact(DisplayName = "Analyser registration: null is refused")]
    public void Null_IsRefused()
    {
        Assert.Throws<ArgumentNullException>("name", () => AnalyserFactory.Register(null!, "tests/null/1", Folding));
        Assert.Throws<ArgumentNullException>("analysisId", () => AnalyserFactory.Register("null.identity", null!, Folding));
        Assert.Throws<ArgumentNullException>("create", () => AnalyserFactory.Register("null.create", "tests/null/1", null!));
        Assert.Throws<ArgumentNullException>(() => AnalyserFactory.Create(null!));
        Assert.Throws<ArgumentNullException>(() => AnalyserFactory.GetDefaultAnalysisId(null!));
    }

    [Fact(DisplayName = "Analyser registration: a function that returns null or throws fails when it is used")]
    public void FailingFunctions_FailOnCreate()
    {
        AnalyserFactory.Register("fails.null", "tests/fails-null/1", static () => null!);
        AnalyserFactory.Register("fails.throws", "tests/fails-throws/1", static () => throw new IOException("The word list is missing."));

        Assert.Contains("fails.null", Assert.Throws<InvalidOperationException>(() => AnalyserFactory.Create("fails.null")).Message, StringComparison.Ordinal);
        Assert.Throws<IOException>(() => AnalyserFactory.Create("fails.throws"));
        // The failure left nothing locked or lost.
        Assert.Equal("tests/fails-throws/1", AnalyserFactory.GetDefaultAnalysisId("fails.throws"));
    }

    [Fact(DisplayName = "Analyser registration: a function that uses the factory does not hold others up")]
    public async Task SlowFunction_DoesNotBlockTheFactory()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AnalyserFactory.Register("slow.function", "tests/slow-function/1", () =>
        {
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(60), cancellation))
                throw new TimeoutException("The function was not released.");
            return Folding();
        });
        // Threads of their own: the pool can take many seconds to start one while other tests block it.
        var slow = Task.Factory.StartNew(() => AnalyserFactory.Create("slow.function"), cancellation, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellation);
            await Task.Factory.StartNew(() =>
            {
                AnalyserFactory.Register("slow.other", "tests/slow-other/1", Folding);
                Assert.Equal(["cafe"], Terms(AnalyserFactory.Create("slow.other"), "Café"));
            }, cancellation, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(20), cancellation);
        }
        finally
        {
            release.Set();
        }
        Assert.Equal("tests/slow-function/1", AnalysisIdentity.Of(await slow));
    }

    [Fact(DisplayName = "Analyser registration: an unknown name says how to register one")]
    public void UnknownName_SaysWhatToDo()
    {
        var exception = Assert.Throws<NotSupportedException>(() => AnalyserFactory.Create("unknown.products"));
        Assert.Contains("unknown.products", exception.Message, StringComparison.Ordinal);
        Assert.Contains("AnalyserFactory.Register", exception.Message, StringComparison.Ordinal);
        // Only the whole name counts, unlike a language's region.
        AnalyserFactory.Register("whole", "tests/whole/1", Folding);
        Assert.Throws<NotSupportedException>(() => AnalyserFactory.Create("whole-name"));
    }

    [Fact(DisplayName = "Analyser registration: a stemmer or a lexicon is for languages only")]
    public void StemmerAndLexicon_AreForLanguages()
    {
        AnalyserFactory.Register("no.stemmer", "tests/no-stemmer/1", Folding);
        var lexicon = LanguageLexicon.FromStream("zh", static () => new MemoryStream("狗 1\n"u8.ToArray()), "tests-words");

        foreach (Action action in new Action[]
        {
            static () => AnalyserFactory.Create("no.stemmer", new EnglishStemmer()),
            static () => AnalyserFactory.Create("no.stemmer", stemmer: null),
            () => AnalyserFactory.CreateWithLexicon("no.stemmer", lexicon),
            () => AnalyserFactory.GetAnalysisId("no.stemmer", lexicon)
        })
        {
            Assert.Contains("is a registered analyser", Assert.Throws<NotSupportedException>(action).Message, StringComparison.Ordinal);
        }
    }

    #endregion

    /// <summary>Chinese has no analyser until a lexicon is registered.</summary>
    private static string? IdentityOrNull(string language, Func<string, string?> identity)
    {
        try
        {
            return identity(language);
        }
        catch (InvalidOperationException) when (language == "zh")
        {
            return null;
        }
    }

    private static IAnalyser Folding() => new Analyser(new Tokeniser(), new LowercaseFilter(), new TextFoldingFilter(TextFolding.General));

    private static string[] Terms(IAnalyser analyser, string text)
    {
        var sink = new MaterialisingTokenSink();
        analyser.Analyse(text, sink);
        return [.. sink.Tokens.Select(static token => token.Text)];
    }

    /// <summary>Runs the action on several threads at the same moment and tells which ones were not refused.</summary>
    private static async Task<bool[]> RaceAsync(int threads, Action<int> action)
    {
        using var start = new Barrier(threads);
        return await Task.WhenAll(Enumerable.Range(0, threads).Select(thread => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait(TimeSpan.FromSeconds(30));
            try
            {
                action(thread);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
    }
}
