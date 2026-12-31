using System.Text.Json;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core;

/// <summary>
/// ADR051: an index records the analysis identity of every analysed field and refuses to write a
/// field under a different one, including content written before identities were recorded.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class AnalysisIdentityEnforcementTests : IClassFixture<TestDirectoryFixture>
{
    private static readonly string German = AnalyserFactory.GetDefaultAnalysisId("de");
    private static readonly string French = AnalyserFactory.GetDefaultAnalysisId("fr");
    private static readonly string Standard = AnalysisIdentity.Of(new StandardAnalyser())!;

    private readonly TestDirectoryFixture _fixture;

    public AnalysisIdentityEnforcementTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Fact(DisplayName = "Analysis identity: each analysed field records its analyser's identity")]
    public void Commit_RecordsEachAnalysedFieldsIdentity()
    {
        using var directory = Directory("records");
        Write(directory, GermanBody(), Doc("1", body: "Tomaten und Zwiebeln", title: "Suppe"));

        var identities = IndexAnalysisIdentities.Read(directory);
        Assert.NotNull(identities);
        Assert.Equal(German, identities["body"]);
        Assert.Equal(Standard, identities["title"]);
        Assert.False(identities.ContainsKey("id"), "A string field is not analysed and has no identity.");
    }

    [Fact(DisplayName = "Analysis identity: reopening with the same analysers keeps writing")]
    public void Reopen_WithTheSameAnalysers_Succeeds()
    {
        using var directory = Directory("same");
        Write(directory, GermanBody(), Doc("1", body: "Tomaten"));
        Write(directory, GermanBody(), Doc("2", body: "Tomate"));

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(2, searcher.Search(new TermQuery("body", "tomat"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Analysis identity: a changed analyser fails when the writer opens")]
    public void Reopen_WithADifferentAnalyser_FailsOnOpen()
    {
        using var directory = Directory("changed");
        Write(directory, GermanBody(), Doc("1", body: "Tomaten"));

        var exception = Assert.Throws<AnalysisIdentityMismatchException>(
            () => new IndexWriter(directory, Config(("body", AnalyserFactory.Create("fr")))));
        Assert.Equal("body", exception.FieldName);
        Assert.Equal(German, exception.RecordedIdentity);
        Assert.Equal(French, exception.CurrentIdentity);

        // The failed open left the index unchanged and writable with the recorded analyser.
        Write(directory, GermanBody(), Doc("2", body: "Tomate"));
        Assert.Equal(German, IndexAnalysisIdentities.Read(directory)!["body"]);
    }

    [Fact(DisplayName = "Analysis identity: a changed default analyser fails for every recorded field")]
    public void Reopen_WithADifferentDefaultAnalyser_Fails()
    {
        using var directory = Directory("default-changed");
        Write(directory, new IndexWriterConfig(), Doc("1", title: "Soup"));

        var exception = Assert.Throws<AnalysisIdentityMismatchException>(
            () => new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = new StemmedAnalyser() }));
        Assert.Equal("title", exception.FieldName);
        Assert.Equal(Standard, exception.RecordedIdentity);
    }

    [Fact(DisplayName = "Analysis identity: accepting a change records the new identity")]
    public void AcceptAnalysisIdentityChanges_RecordsTheNewIdentity()
    {
        using var directory = Directory("accept");
        Write(directory, GermanBody(), Doc("1", body: "Tomaten"));

        var accepting = Config(("body", AnalyserFactory.Create("fr")));
        accepting.AcceptAnalysisIdentityChanges = true;
        Write(directory, accepting, Doc("2", body: "chats"));

        Assert.Equal(French, IndexAnalysisIdentities.Read(directory)!["body"]);
        // From now on the French analyser is the recorded one.
        Write(directory, Config(("body", AnalyserFactory.Create("fr"))), Doc("3", body: "chiens"));
        Assert.Throws<AnalysisIdentityMismatchException>(() => new IndexWriter(directory, GermanBody()));
    }

    [Fact(DisplayName = "Analysis identity: unidentified analysers are recorded and their replacement is detected")]
    public void UnidentifiedAnalyser_IsRecorded_AndAnIdentifiedReplacementIsDetected()
    {
        using var directory = Directory("unidentified");
        Write(directory, Config(("body", AnalyserFactory.Create("de", stemmer: null))), Doc("1", body: "Tomaten"));
        Assert.Equal(AnalysisIdentity.Unidentified, IndexAnalysisIdentities.Read(directory)!["body"]);

        var exception = Assert.Throws<AnalysisIdentityMismatchException>(() => new IndexWriter(directory, GermanBody()));
        Assert.Equal(AnalysisIdentity.Unidentified, exception.RecordedIdentity);
        Assert.Equal(German, exception.CurrentIdentity);
    }

    [Fact(DisplayName = "Analysis identity: an assigned identity is recorded and enforced")]
    public void AssignedIdentity_IsRecordedAndEnforced()
    {
        using var directory = Directory("assigned");
        var v1 = Config(("body", AnalysisIdentity.Assign(AnalyserFactory.Create("de", stemmer: null), "test/de-exact/1")));
        Write(directory, v1, Doc("1", body: "Tomaten"));
        Assert.Equal("test/de-exact/1", IndexAnalysisIdentities.Read(directory)!["body"]);

        var v2 = Config(("body", AnalysisIdentity.Assign(AnalyserFactory.Create("de", stemmer: null), "test/de-exact/2")));
        Assert.Throws<AnalysisIdentityMismatchException>(() => new IndexWriter(directory, v2));
    }

    [Fact(DisplayName = "Analysis identity: writer character filters make fields unidentified")]
    public void CharFilters_MakeFieldsUnidentified()
    {
        using var directory = Directory("char-filters");
        var config = GermanBody();
        config.CharFilters = [new HtmlStripCharFilter()];
        Write(directory, config, Doc("1", body: "<b>Tomaten</b>"));

        Assert.Equal(AnalysisIdentity.Unidentified, IndexAnalysisIdentities.Read(directory)!["body"]);
        Assert.Throws<AnalysisIdentityMismatchException>(() => new IndexWriter(directory, GermanBody()));
    }

    [Fact(DisplayName = "Analysis identity: content written before identities were recorded is refused")]
    public void LegacyContent_IsRefusedUntilAccepted()
    {
        using var directory = Directory("legacy");
        Write(directory, GermanBody(), Doc("1", body: "Tomaten"));
        RemoveRecordedIdentities(directory);
        Assert.Null(IndexAnalysisIdentities.Read(directory));

        // Opening succeeds: nothing is known to check until a field is written.
        using (var writer = new IndexWriter(directory, GermanBody()))
        {
            var exception = Assert.Throws<AnalysisIdentityMismatchException>(() => writer.AddDocument(Doc("2", body: "Tomate")));
            Assert.Equal("body", exception.FieldName);
            Assert.Null(exception.RecordedIdentity);
            Assert.Equal(German, exception.CurrentIdentity);
            Assert.Contains("before analysis identities were recorded", exception.Message, StringComparison.Ordinal);

            // A field without analysis is unaffected.
            var keywordOnly = new LeanDocument();
            keywordOnly.Add(new StringField("id", "3", stored: true));
            writer.AddDocument(keywordOnly);
            writer.Commit();
        }

        var accepting = GermanBody();
        accepting.AcceptAnalysisIdentityChanges = true;
        Write(directory, accepting, Doc("4", body: "Tomate"));
        Assert.Equal(German, IndexAnalysisIdentities.Read(directory)!["body"]);
        Write(directory, GermanBody(), Doc("5", body: "Zwiebel"));
    }

    [Fact(DisplayName = "Analysis identity: a pre-identity commit with no segments constrains nothing")]
    public void LegacyCommitWithoutSegments_IsNotRestricted()
    {
        using var directory = Directory("legacy-empty");
        using (var writer = new IndexWriter(directory, GermanBody()))
            writer.Commit();
        RemoveRecordedIdentities(directory);

        Write(directory, GermanBody(), Doc("1", body: "Tomaten"));
        Assert.Equal(German, IndexAnalysisIdentities.Read(directory)!["body"]);
    }

    [Theory(DisplayName = "Analysis identity: once every document has gone, a field may be analysed differently")]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovingEveryDocument_LiftsTheRestriction(bool addAnother)
    {
        using var directory = Directory("emptied" + addAnother);
        Write(directory, GermanBody(), Doc("1", body: "Tomaten"));
        using (var writer = new IndexWriter(directory, GermanBody()))
        {
            RemoveEverything(writer);
            if (addAnother)
            {
                writer.AddDocument(Doc("2", title: "Suppe"));
                writer.Commit();
            }
        }

        Write(directory, Config(("body", AnalyserFactory.Create("fr"))), Doc("3", body: "tomates"));
        Assert.Equal(French, IndexAnalysisIdentities.Read(directory)!["body"]);
        Assert.Equal(addAnother, IndexAnalysisIdentities.Read(directory)!.ContainsKey("title"));
        Assert.Throws<AnalysisIdentityMismatchException>(() => new IndexWriter(directory, GermanBody()));
    }

    [Fact(DisplayName = "Analysis identity: removing content from before identities were recorded lifts its restriction")]
    public void RemovingLegacyContent_LiftsItsRestriction()
    {
        using var directory = Directory("legacy-emptied");
        Write(directory, GermanBody(), Doc("1", body: "Tomaten"));
        RemoveRecordedIdentities(directory);

        using var writer = new IndexWriter(directory, GermanBody());
        Assert.Throws<AnalysisIdentityMismatchException>(() => writer.AddDocument(Doc("2", body: "Tomate")));
        RemoveEverything(writer);
        writer.AddDocument(Doc("2", body: "Tomate"));
        writer.Commit();
        Assert.Equal(German, IndexAnalysisIdentities.Read(directory)!["body"]);
    }

    private static void RemoveEverything(IndexWriter writer)
    {
        writer.DeleteDocuments(new MatchAllDocsQuery());
        writer.ForceMerge(1);
        Assert.Empty(writer.CommittedSegments);
    }

    [Fact(DisplayName = "Analysis identity: a query analyser is checked against the recorded identity")]
    public void EnsureCompatible_ChecksAQueryAnalyser()
    {
        using var directory = Directory("query");
        Write(directory, Config(("body", AnalyserFactory.Create("de")), ("exact", AnalyserFactory.Create("de", stemmer: null))),
            Doc("1", body: "Tomaten", exact: "Tomaten"));

        IndexAnalysisIdentities.EnsureCompatible(directory, "body", AnalyserFactory.Create("de-AT"));
        IndexAnalysisIdentities.EnsureCompatible(directory, "never-written", AnalyserFactory.Create("fr"));
        IndexAnalysisIdentities.EnsureCompatible(directory, "exact", AnalyserFactory.Create("fr"));

        var exception = Assert.Throws<AnalysisIdentityMismatchException>(
            () => IndexAnalysisIdentities.EnsureCompatible(directory, "body", AnalyserFactory.Create("fr")));
        Assert.Equal(German, exception.RecordedIdentity);

        RemoveRecordedIdentities(directory);
        Assert.Throws<AnalysisIdentityMismatchException>(
            () => IndexAnalysisIdentities.EnsureCompatible(directory, "body", AnalyserFactory.Create("de")));
    }

    [Fact(DisplayName = "Analysis identity: an index with no commit reads as empty")]
    public void Read_WithoutACommit_IsEmpty()
    {
        using var directory = Directory("no-commit");
        Assert.Empty(IndexAnalysisIdentities.Read(directory)!);
        IndexAnalysisIdentities.EnsureCompatible(directory, "body", AnalyserFactory.Create("de"));
    }

    [Fact(DisplayName = "Analysis identity: identities survive merges and later commits")]
    public void Identities_SurviveMergesAndLaterCommits()
    {
        using var directory = Directory("merge");
        using (var writer = new IndexWriter(directory, GermanBody()))
        {
            for (int i = 0; i < 5; i++)
            {
                writer.AddDocument(Doc(i.ToString(System.Globalization.CultureInfo.InvariantCulture), body: "Tomaten"));
                writer.Commit();
            }
            writer.ForceMerge(1);
            writer.Commit();
        }

        Assert.Equal(German, IndexAnalysisIdentities.Read(directory)!["body"]);
        Assert.Throws<AnalysisIdentityMismatchException>(() => new IndexWriter(directory, Config(("body", AnalyserFactory.Create("fr")))));
    }

    [Fact(DisplayName = "Analysis identity: concurrent indexing records each field once")]
    public void ConcurrentIndexing_RecordsEachFieldOnce()
    {
        using var directory = Directory("concurrent");
        var config = GermanBody();
        config.IndexingConcurrency = 4;
        using (var writer = new IndexWriter(directory, config))
        {
            Parallel.For(0, 200, i => writer.AddDocument(Doc(i.ToString(System.Globalization.CultureInfo.InvariantCulture), body: "Tomaten", title: "Suppe")));
            writer.Commit();
        }

        var identities = IndexAnalysisIdentities.Read(directory)!;
        Assert.Equal(German, identities["body"]);
        Assert.Equal(Standard, identities["title"]);
    }

    #region Imports

    [Fact(DisplayName = "Analysis identity: an import records the identities of its fields")]
    public void Import_WithTheSameAnalysers_RecordsIdentities()
    {
        using var source = Directory("import-same-source");
        using var target = Directory("import-same-target");
        Write(source, GermanBody(), Doc("1", body: "Tomaten", title: "Suppe"));

        using (var writer = new IndexWriter(target, GermanBody()))
        {
            writer.AddIndexes(source);
            writer.Commit();
        }

        var identities = IndexAnalysisIdentities.Read(target)!;
        Assert.Equal(German, identities["body"]);
        Assert.Equal(Standard, identities["title"]);
        Assert.Throws<AnalysisIdentityMismatchException>(() => new IndexWriter(target, Config(("body", AnalyserFactory.Create("fr")))));
    }

    [Theory(DisplayName = "Analysis identity: an import analysed differently is refused and changes nothing")]
    [InlineData(true)]
    [InlineData(false)]
    public void Import_WithADifferentAnalyser_IsRefused(bool targetHasDocuments)
    {
        using var source = Directory("import-different-source-" + targetHasDocuments);
        using var target = Directory("import-different-target-" + targetHasDocuments);
        Write(source, Config(("body", AnalyserFactory.Create("fr"))), Doc("1", body: "tomates", title: "Soupe"));

        int kept = targetHasDocuments ? 2 : 1;
        using (var writer = new IndexWriter(target, GermanBody()))
        {
            if (targetHasDocuments)
                writer.AddDocument(Doc("2", body: "Tomaten"));

            var exception = Assert.Throws<AnalysisIdentityMismatchException>(() => writer.AddIndexes(source));
            Assert.Equal("body", exception.FieldName);
            Assert.Equal(French, exception.RecordedIdentity);
            Assert.Equal(German, exception.CurrentIdentity);

            // The writer stays usable, and nothing from the source was recorded.
            writer.AddDocument(Doc("3", body: "Tomate"));
            writer.Commit();
        }

        Assert.Equal(kept, Hits(target, new MatchAllDocsQuery()));
        Assert.Equal(["body"], IndexAnalysisIdentities.Read(target)!.Keys);
        Assert.Equal(German, IndexAnalysisIdentities.Read(target)!["body"]);
    }

    [Fact(DisplayName = "Analysis identity: accepting changes imports a field analysed differently")]
    public void Import_WhenChangesAreAccepted_RecordsTheCurrentIdentity()
    {
        using var source = Directory("import-accept-source");
        using var target = Directory("import-accept-target");
        Write(source, Config(("body", AnalyserFactory.Create("fr"))), Doc("1", body: "tomates"));
        var accepting = GermanBody();
        accepting.AcceptAnalysisIdentityChanges = true;

        using (var writer = new IndexWriter(target, accepting))
        {
            writer.AddIndexes(source);
            writer.Commit();
        }

        Assert.Equal(1, Hits(target, new MatchAllDocsQuery()));
        Assert.Equal(German, IndexAnalysisIdentities.Read(target)!["body"]);
        Write(target, GermanBody(), Doc("2", body: "Tomaten"));
    }

    [Fact(DisplayName = "Analysis identity: importing content from before identities needs the change accepted")]
    public void Import_FromAPreIdentityIndex_NeedsAcceptance()
    {
        using var source = Directory("import-legacy-source");
        using var target = Directory("import-legacy-target");
        Write(source, GermanBody(), Doc("1", body: "Tomaten"));
        RemoveRecordedIdentities(source);

        using (var writer = new IndexWriter(target, GermanBody()))
        {
            var exception = Assert.Throws<AnalysisIdentityMismatchException>(() => writer.AddIndexes(source));
            Assert.Null(exception.RecordedIdentity);
            writer.AddDocument(Doc("2", body: "Tomaten"));
            writer.Commit();
        }
        Assert.Equal(1, Hits(target, new MatchAllDocsQuery()));

        var accepting = GermanBody();
        accepting.AcceptAnalysisIdentityChanges = true;
        using (var writer = new IndexWriter(target, accepting))
        {
            writer.AddIndexes(source);
            writer.Commit();
        }
        Assert.Equal(2, Hits(target, new MatchAllDocsQuery()));
    }

    [Fact(DisplayName = "Analysis identity: an import into content from before identities is refused")]
    public void Import_IntoAPreIdentityIndex_IsRefused()
    {
        using var source = Directory("import-into-legacy-source");
        using var target = Directory("import-into-legacy-target");
        Write(source, GermanBody(), Doc("1", body: "Tomaten"));
        Write(target, GermanBody(), Doc("2", body: "Tomaten"));
        RemoveRecordedIdentities(target);

        using var writer = new IndexWriter(target, GermanBody());
        var exception = Assert.Throws<AnalysisIdentityMismatchException>(() => writer.AddIndexes(source));
        Assert.Equal("body", exception.FieldName);
        Assert.Null(exception.RecordedIdentity);
    }

    [Fact(DisplayName = "Analysis identity: a source with no segments can always be imported")]
    public void Import_WithoutSegments_IsNotChecked()
    {
        using var source = Directory("import-empty-source");
        using var target = Directory("import-empty-target");
        using (var writer = new IndexWriter(source, new IndexWriterConfig()))
            writer.Commit();
        RemoveRecordedIdentities(source);

        using (var writer = new IndexWriter(target, GermanBody()))
        {
            writer.AddIndexes(source);
            writer.AddDocument(Doc("1", body: "Tomaten"));
            writer.Commit();
        }
        Assert.Equal(1, Hits(target, new MatchAllDocsQuery()));
    }

    #region Registered analysers

    [Fact(DisplayName = "Analysis identity: a registered analyser indexes, records its identity and finds its words")]
    public void RegisteredAnalyser_WorksInAnIndex()
    {
        AnalyserFactory.Register("enforcement.products", "tests/enforcement-products/1", static () => Folded());
        using var directory = Directory("registered");
        Write(directory, Config(("body", AnalyserFactory.Create("enforcement.products"))), Doc("1", body: "Crème brûlée"));
        Write(directory, Config(("body", AnalyserFactory.Create("enforcement.products"))), Doc("2", body: "Creme caramel"));

        Assert.Equal("tests/enforcement-products/1", IndexAnalysisIdentities.Read(directory)!["body"]);
        IndexAnalysisIdentities.EnsureCompatible(directory, "body", AnalyserFactory.Create("ENFORCEMENT.products"));
        var parsed = new QueryParser("body", AnalyserFactory.Create("enforcement.products")).Parse("CRÈME");
        Assert.Equal(2, Hits(directory, parsed));
    }

    [Fact(DisplayName = "Analysis identity: two registered analysers cannot be swapped on a field")]
    public void RegisteredAnalysers_CannotBeSwapped()
    {
        AnalyserFactory.Register("enforcement.names", "tests/enforcement-names/1", static () => Folded());
        AnalyserFactory.Register("enforcement.codes", "tests/enforcement-codes/1", static () => new Analyser(new WhitespaceTokeniser()));
        using var directory = Directory("registered-swapped");
        Write(directory, Config(("body", AnalyserFactory.Create("enforcement.names"))), Doc("1", body: "Zoë Brontë"));

        var exception = Assert.Throws<AnalysisIdentityMismatchException>(() =>
            Write(directory, Config(("body", AnalyserFactory.Create("enforcement.codes"))), Doc("2", body: "Zoë")));

        Assert.Equal("tests/enforcement-names/1", exception.RecordedIdentity);
        Assert.Equal("tests/enforcement-codes/1", exception.CurrentIdentity);
        Assert.Throws<AnalysisIdentityMismatchException>(() =>
            IndexAnalysisIdentities.EnsureCompatible(directory, "body", AnalyserFactory.Create("enforcement.codes")));
        Assert.Equal(1, Hits(directory, new TermQuery("body", "bronte")));
    }

    [Fact(DisplayName = "Analysis identity: an index refuses the next version of a registered analyser until it is accepted")]
    public void RegisteredAnalyser_NextVersion_IsRefused()
    {
        using var directory = Directory("registered-version");
        // The earlier run of the application had the first version registered under the same name.
        Write(directory, Config(("body", AnalysisIdentity.Assign(Folded(), "tests/enforcement-version/1"))), Doc("1", body: "Zoë"));
        AnalyserFactory.Register("enforcement.version", "tests/enforcement-version/2", static () => new Analyser(new WhitespaceTokeniser()));

        Assert.Throws<AnalysisIdentityMismatchException>(() =>
            Write(directory, Config(("body", AnalyserFactory.Create("enforcement.version"))), Doc("2", body: "Zoë")));

        var accepted = Config(("body", AnalyserFactory.Create("enforcement.version")));
        accepted.AcceptAnalysisIdentityChanges = true;
        Write(directory, accepted, Doc("2", body: "Zoë"));
        Assert.Equal("tests/enforcement-version/2", IndexAnalysisIdentities.Read(directory)!["body"]);
    }

    [Fact(DisplayName = "Analysis identity: a registered analyser works for several indexing threads")]
    public async Task RegisteredAnalyser_IndexesFromSeveralThreads()
    {
        const int Documents = 200;
        AnalyserFactory.Register("enforcement.threads", "tests/enforcement-threads/1", static () => Folded());
        using var directory = Directory("registered-threads");
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = AnalyserFactory.Create("enforcement.threads") }))
        {
            await Parallel.ForAsync(0, Documents, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = TestContext.Current.CancellationToken }, (number, _) =>
            {
                writer.AddDocument(Doc(number.ToString(System.Globalization.CultureInfo.InvariantCulture), body: $"Café nummer{number}"));
                return ValueTask.CompletedTask;
            });
            writer.Commit();
        }

        Assert.Equal(Documents, Hits(directory, new TermQuery("body", "cafe")));
        for (int number = 0; number < Documents; number++)
            Assert.Equal(1, Hits(directory, new TermQuery("body", $"nummer{number}")));
    }

    private static Analyser Folded() => new(new Tokeniser(), new LowercaseFilter(), new TextFoldingFilter(TextFolding.General));

    #endregion

    private static int Hits(MMapDirectory directory, Query query)
    {
        using var searcher = new IndexSearcher(directory);
        return searcher.Count(query);
    }

    #endregion

    private static IndexWriterConfig GermanBody() => Config(("body", AnalyserFactory.Create("de")));

    private static IndexWriterConfig Config(params (string Field, IAnalyser Analyser)[] fields)
    {
        var config = new IndexWriterConfig();
        foreach (var (field, analyser) in fields)
            config.FieldAnalysers[field] = analyser;
        return config;
    }

    private static void Write(MMapDirectory directory, IndexWriterConfig config, LeanDocument document)
    {
        using var writer = new IndexWriter(directory, config);
        writer.AddDocument(document);
        writer.Commit();
    }

    private static LeanDocument Doc(string id, string? body = null, string? title = null, string? exact = null)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id, stored: true));
        if (body is not null)
            document.Add(new TextField("body", body));
        if (title is not null)
            document.Add(new TextField("title", title));
        if (exact is not null)
            document.Add(new TextField("exact", exact));
        return document;
    }

    /// <summary>Rewrites the latest commit as a pre-identity commit, as LeanCorpus 3.x wrote it.</summary>
    private static void RemoveRecordedIdentities(MMapDirectory directory)
    {
        string latest = System.IO.Directory.GetFiles(directory.DirectoryPath, "segments_*")
            .Where(static path => !path.EndsWith(".pending", StringComparison.Ordinal))
            .OrderByDescending(static path => int.Parse(Path.GetFileName(path)["segments_".Length..], System.Globalization.CultureInfo.InvariantCulture))
            .First();
        var commit = JsonSerializer.Deserialize(CommitFileFormat.ReadJson(latest), LeanCorpusJsonContext.Default.CommitData)!;
        commit.FieldAnalysisIdentities = null;
        File.WriteAllText(latest, CommitFileFormat.Wrap(JsonSerializer.Serialize(commit, LeanCorpusJsonContext.Default.CommitData)));
    }

    private MMapDirectory Directory(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        System.IO.Directory.CreateDirectory(path);
        return new MMapDirectory(path);
    }
}
