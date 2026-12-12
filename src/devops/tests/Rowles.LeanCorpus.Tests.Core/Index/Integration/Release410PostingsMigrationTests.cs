using System.Text;
using System.Text.Json;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Index.Inspection;

namespace Rowles.LeanCorpus.Tests.Core.Index.Migration;

/// <summary>
/// Migrates the package-generated 4.1.0 postings corpus (postings version 4) to the current
/// postings version and proves the result is exact: every term's options, documents,
/// frequencies, positions and payloads, and the 4.1.0 writer's own query results and scores.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Area(TestArea.Search)]
[Area(TestArea.CodecKit)]
public sealed class Release410PostingsMigrationTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.NewPath("tests", "release-410-postings-");

    public void Dispose() => TestDirectoryFixture.TryDeleteDirectory(_root);

    #region Tests

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PinnedQueriesMatchTheFourOneWriterBeforeAndAfterMigration(bool compound)
    {
        string path = Path.Combine(_root, compound ? "compound" : "loose");
        JsonElement manifest = Extract(compound, path);

        // The 4.1.0 index is readable before migration and must answer like its writer did.
        AssertPinnedQueries(path, manifest);
        using (var directory = new MMapDirectory(path))
        {
            var compatibility = IndexCompatibility.Check(directory);
            Assert.True(compatibility.CanRead);
            Assert.False(compatibility.CanWrite);
            Assert.True(compatibility.CanMigrate);
            Assert.Contains(compatibility.MigrationActions, action =>
                action.FormatId == "leancorpus.postings.data" && action.FromVersion == 4 &&
                action.ToVersion == CodecConstants.PostingsVersion);
        }

        Migrate(path);
        AssertHealthy(path);
        AssertPinnedQueries(path, manifest);
        using (var directory = new MMapDirectory(path))
            Assert.True(IndexCompatibility.Check(directory).CanWrite);
    }

    [Fact]
    public void MigrationPreservesEveryPostingAndShrinksPostings()
    {
        string path = Path.Combine(_root, "postings");
        Extract(compound: false, path);
        var before = CapturePostings(path, out long bytesBefore, out byte versionBefore);
        Assert.Equal(PostingsFileHeader.V4, versionBefore);

        Migrate(path);

        var after = CapturePostings(path, out long bytesAfter, out byte versionAfter);
        Assert.Equal(CodecConstants.PostingsVersion, versionAfter);
        Assert.Equal(before.Count, after.Count);
        for (int i = 0; i < before.Count; i++)
            Assert.Equal(before[i], after[i]);
        Assert.True(bytesAfter < bytesBefore, $"Postings grew from {bytesBefore} to {bytesAfter} bytes.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MigratedCorpusMergesAndKeepsEveryHit(bool compound)
    {
        string path = Path.Combine(_root, compound ? "merge-compound" : "merge-loose");
        JsonElement manifest = Extract(compound, path);
        Migrate(path);

        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            UseCompoundFile = compound,
            MergePolicy = NoMergePolicy.Instance,
        }))
        {
            writer.ForceMerge(1);
            writer.Commit();
        }

        AssertHealthy(path);
        // Merging drops deleted documents, which changes collection statistics but not membership.
        AssertPinnedQueries(path, manifest, compareScores: false);
        if (!compound)
        {
            var segments = CapturePostings(path, out _, out byte version);
            Assert.Equal(CodecConstants.PostingsVersion, version);
            Assert.Single(segments);
        }
    }

    [Fact]
    public void UnmigratedCorpusRefusesWritesUntilMigrated()
    {
        string path = Path.Combine(_root, "write-guard");
        JsonElement manifest = Extract(compound: false, path);
        var sourceBytes = Directory.GetFiles(path).ToDictionary(Path.GetFileName, File.ReadAllBytes, StringComparer.Ordinal);

        // A 5.0 writer must not mix version 5 segments into a 4.x commit.
        using (var directory = new MMapDirectory(path))
        {
            var refused = Assert.Throws<InvalidDataException>(() => new IndexWriter(directory, new IndexWriterConfig()));
            Assert.Contains("Migrate the index", refused.Message, StringComparison.Ordinal);
        }

        Assert.Equal(sourceBytes.Keys.Order(StringComparer.Ordinal), Directory.GetFiles(path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach (var (name, bytes) in sourceBytes)
            Assert.True(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(path, name!))), $"{name} changed.");
        AssertPinnedQueries(path, manifest);

        Migrate(path);
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            UseCompoundFile = false,
            MergePolicy = NoMergePolicy.Instance,
        }))
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", "doc-v5-written"));
            document.Add(new TextField("body", "freshly written vellum"));
            writer.AddDocument(document);
            writer.Commit();
            writer.ForceMerge(1);
            writer.Commit();
        }

        AssertHealthy(path);
        AssertPinnedQueries(path, manifest, compareScores: false);
        Assert.Equal(1, CountHits(path, new TermQuery("body", "vellum")));
        var segments = CapturePostings(path, out _, out byte version);
        Assert.Equal(CodecConstants.PostingsVersion, version);
        Assert.Single(segments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MigrationInfersFieldUsagesFromTheFourOneDocValues(bool compound)
    {
        string path = Path.Combine(_root, compound ? "usages-compound" : "usages-loose");
        Extract(compound, path);
        var before = CaptureSortAndFacets(path);

        Migrate(path);
        using (var directory = new MMapDirectory(path))
        using (var searcher = new IndexSearcher(directory))
        {
            foreach (var reader in searcher.GetSegmentReaders())
            {
                var usages = reader.Info.FieldUsages;
                Assert.NotNull(usages);
                Assert.Equal(FieldUsage.Sort | FieldUsage.Facet, usages["tag"]);
                Assert.Equal(FieldUsage.Sort | FieldUsage.Facet, usages["year"]);
                Assert.Equal(FieldUsage.Sort | FieldUsage.Facet, usages["price"]);
                Assert.Equal(FieldUsage.None, usages["body"]);
            }
        }

        Assert.Equal(before, CaptureSortAndFacets(path));

        // A writer opened without a schema keeps the inferred usages for new segments and merges.
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", "doc-v5-usage"));
            document.Add(new StringField("tag", "aardvark", stored: false));
            document.Add(new Int64Field("year", 1066, stored: false));
            writer.AddDocument(document);
            writer.Commit();
            writer.ForceMerge(1);
            writer.Commit();
        }

        AssertHealthy(path);
        using (var directory = new MMapDirectory(path))
        using (var searcher = new IndexSearcher(directory))
        {
            var reader = Assert.Single(searcher.GetSegmentReaders());
            Assert.Equal(FieldUsage.Sort | FieldUsage.Facet, reader.Info.FieldUsages!["tag"]);
            TopDocs oldest = searcher.Search(new MatchAllDocsQuery(), 1, SortField.Int64("year"));
            Assert.Equal("doc-v5-usage", searcher.GetStoredFields(oldest.ScoreDocs[0].DocId)["id"][0]);
            var (_, facets) = searcher.SearchWithFacets(new MatchAllDocsQuery(), 10, "tag");
            Assert.Contains(Assert.Single(facets).Buckets, bucket => bucket.Value == "aardvark");
        }
    }

    [Theory]
    [InlineData("postings-publication", false)]
    [InlineData("commit-publication", false)]
    [InlineData("commit-publication", true)]
    public void InterruptedMigrationKeepsTheSourceAndRecoversExactly(string interruption, bool abandon)
    {
        string path = Path.Combine(_root, $"interrupted-{interruption}-{abandon}");
        JsonElement manifest = Extract(compound: false, path);
        var expectedPostings = CapturePostings(path, out _, out _);
        var sourceBytes = Directory.GetFiles(path).ToDictionary(Path.GetFileName, File.ReadAllBytes, StringComparer.Ordinal);
        long generation = IndexFileInspector.FindCommitFiles(path)[0].Generation;

        // Occupy a publication target with a directory so the move fails at that action boundary.
        string blocked = interruption == "postings-publication"
            ? Path.Combine(path, $"{IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false)!.SegmentIds.Order(StringComparer.Ordinal).ElementAt(1)}_migrated_{generation}.pos")
            : Path.Combine(path, $"segments_{generation + 1}");
        Directory.CreateDirectory(blocked);

        using (var directory = new MMapDirectory(path))
        {
            var failed = IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions { DryRun = false });
            Assert.False(failed.Succeeded);
        }

        Assert.Equal(IndexMigrationState.Failed, IndexMigrationRecovery.GetState(path).State);
        Assert.Equal(generation, IndexFileInspector.FindCommitFiles(path)[0].Generation);
        foreach (var (name, bytes) in sourceBytes)
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(path, name!)));

        Directory.Delete(blocked);
        if (abandon)
        {
            IndexMigrationRecovery.Abandon(path);
            Assert.Equal(IndexMigrationState.None, IndexMigrationRecovery.GetState(path).State);
            AssertPinnedQueries(path, manifest);
        }

        // Resuming a failed migration skips pre-validation, which refuses an index with a Failed marker.
        Migrate(path, validateBefore: abandon);
        AssertHealthy(path);
        AssertPinnedQueries(path, manifest);
        var migrated = CapturePostings(path, out _, out byte version);
        Assert.Equal(CodecConstants.PostingsVersion, version);
        Assert.Equal(expectedPostings, migrated);
    }

    #endregion

    #region Helpers

    private static JsonElement Extract(bool compound, string path)
    {
        string layout = compound ? "compound" : "loose";
        HistoricalIndexFixtures.Extract(compound
            ? HistoricalIndexFixture.Version410PostingsCompound
            : HistoricalIndexFixture.Version410PostingsLoose, path);
        using Stream resource = typeof(HistoricalIndexFixtures).Assembly.GetManifestResourceStream(
            $"Rowles.LeanCorpus.Tests.Shared.Fixtures.Indexes.4.1.0-postings-{layout}.manifest.json")
            ?? throw new InvalidDataException("The 4.1.0 postings manifest is missing.");
        using JsonDocument document = JsonDocument.Parse(resource);
        JsonElement manifest = document.RootElement.Clone();
        Assert.Equal("4.1.0", manifest.GetProperty("LeanCorpusPackageVersion").GetString());
        Assert.Equal(compound, manifest.GetProperty("IsCompound").GetBoolean());
        Release311Fixture.VerifyFiles(manifest, path);
        return manifest;
    }

    private static void Migrate(string path, bool validateBefore = true)
    {
        using var directory = new MMapDirectory(path);
        var result = IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions
        {
            DryRun = false,
            ValidateBeforeMigration = validateBefore,
        });
        Assert.True(result.Succeeded, string.Join("; ", result.Issues.Select(issue => $"{issue.Code}: {issue.Message}")));
    }

    /// <summary>Sort orders and facet counts the 4.x doc values serve, as comparable text.</summary>
    private static List<string> CaptureSortAndFacets(string path)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        var all = new MatchAllDocsQuery();
        var captured = new List<string>();
        foreach (SortField sort in new[]
                 {
                     SortField.Int64("year"), SortField.Numeric("price", descending: true), SortField.String("tag"),
                 })
        {
            TopDocs hits = searcher.Search(all, 1000, [sort, SortField.DocId]);
            captured.Add(sort.FieldName + ": " + string.Join(",",
                hits.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0])));
        }

        var (_, facets) = searcher.SearchWithFacets(all, 0, "tag");
        captured.AddRange(Assert.Single(facets).Buckets.Select(bucket => $"tag={bucket.Value}:{bucket.Count}"));
        return captured;
    }

    private static void AssertHealthy(string path)
    {
        using var directory = new MMapDirectory(path);
        var health = IndexValidator.Check(directory, new IndexCheckOptions { Deep = true });
        Assert.True(health.IsHealthy, string.Join("; ", health.DetailedIssues.Select(issue => issue.Message)));
    }

    private static (string Name, Query Query)[] PinnedQueries() =>
    [
        ("term-common", new TermQuery("body", "common")),
        ("term-rare", new TermQuery("body", "zenith")),
        ("term-repeated", new TermQuery("body", "echo")),
        ("term-unique", new TermQuery("body", "unique0119")),
        ("phrase", new PhraseQuery("body", "quick", "brown")),
        ("phrase-slop", new PhraseQuery("body", 2, "lazy", "dog")),
        ("phrase-repeated", new PhraseQuery("body", "echo", "echo")),
        ("boolean", Boolean(("body", "river", Occur.Must), ("body", "stone", Occur.Should), ("tag", "tag-2", Occur.MustNot))),
        ("prefix", new PrefixQuery("body", "har")),
        ("fuzzy", new FuzzyQuery("body", "lanterm", 1)),
        ("docs-only", new TermQuery("tag", "tag-3")),
        ("mixed-term", new TermQuery("mixed", "alpha")),
        ("mixed-phrase", new PhraseQuery("mixed", "alpha", "beta")),
        ("id", new TermQuery("id", "doc-0042")),
        ("int64-range", new Int64RangeQuery("year", 1990, 2005)),
    ];

    private static int CountHits(string path, Query query)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        return searcher.Search(query, 10).TotalHits;
    }

    private static BooleanQuery Boolean(params (string Field, string Term, Occur Occur)[] clauses)
    {
        var query = new BooleanQuery.Builder();
        foreach (var (field, term, occur) in clauses)
            query.Add(new TermQuery(field, term), occur);
        return query.Build();
    }

    private static void AssertPinnedQueries(string path, JsonElement manifest, bool compareScores = true)
    {
        var expectedByName = manifest.GetProperty("Queries").EnumerateArray()
            .ToDictionary(query => query.GetProperty("Name").GetString()!, StringComparer.Ordinal);
        var queries = PinnedQueries();
        Assert.Equal(expectedByName.Count, queries.Length);

        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        foreach (var (name, query) in queries)
        {
            var expected = expectedByName[name].GetProperty("Hits").EnumerateArray()
                .Select(hit => (Id: hit.GetProperty("Id").GetString()!, ScoreBits: hit.GetProperty("ScoreBits").GetInt32()))
                .ToArray();
            Assert.NotEmpty(expected);
            var actual = searcher.Search(query, 1000).ScoreDocs
                .Select(hit => (Id: searcher.GetStoredFields(hit.DocId)["id"].Single(),
                    ScoreBits: BitConverter.SingleToInt32Bits(hit.Score)))
                .ToArray();

            if (compareScores)
            {
                Assert.True(expected.SequenceEqual(actual), $"Query '{name}' differs from the 4.1.0 writer's results.");
            }
            else
            {
                var expectedIds = expected.Select(hit => hit.Id).Order(StringComparer.Ordinal).ToArray();
                var actualIds = actual.Select(hit => hit.Id).Order(StringComparer.Ordinal).ToArray();
                Assert.True(expectedIds.SequenceEqual(actualIds),
                    $"Query '{name}' hits differ. Missing: {string.Join(", ", expectedIds.Except(actualIds))}; extra: {string.Join(", ", actualIds.Except(expectedIds))}.");
            }
        }
    }

    /// <summary>
    /// Renders every loose segment's postings, in term order, with each term's recorded options,
    /// documents, frequencies, positions and payloads.
    /// </summary>
    private static List<string> CapturePostings(string path, out long postingsBytes, out byte version)
    {
        var segments = new List<string>();
        postingsBytes = 0;
        version = 0;
        var latestCommit = IndexFileInspector.FindCommitFiles(path)[0];
        var commit = IndexFileInspector.TryReadCommit(latestCommit.FilePath, latestCommit.Generation, new IndexCheckResult())
            ?? throw new InvalidDataException("The latest commit could not be read.");
        foreach (string segmentId in commit.Segments.Order(StringComparer.Ordinal))
        {
            string posPath = Path.Combine(path, segmentId + ".pos");
            postingsBytes += new FileInfo(posPath).Length;
            var text = new StringBuilder();
            using var input = new IndexInput(posPath);
            version = PostingsEnum.ValidateFileHeader(input);
            using var dictionary = TermDictionaryReader.Open(Path.ChangeExtension(posPath, ".dic"));
            foreach (var (term, offset) in dictionary.EnumerateAllTerms())
            {
                var metadata = PostingsTermMetadata.Read(input, offset);
                text.Append(term.Replace('\0', '|')).Append(' ')
                    .Append(metadata.HasFreqs ? 'f' : '-')
                    .Append(metadata.HasPositions ? 'p' : '-')
                    .Append(metadata.HasPayloads ? 'y' : '-')
                    .Append(':');
                using var postings = PostingsEnum.CreateWithPositions(input, offset);
                while (postings.MoveNext())
                {
                    text.Append(' ').Append(postings.DocId).Append('x').Append(postings.Freq);
                    var positions = postings.GetCurrentPositions();
                    if (positions.Length > 0)
                    {
                        text.Append('@').Append(string.Join(',', positions.ToArray()));
                        for (int i = 0; i < positions.Length; i++)
                        {
                            var payload = postings.GetPayload(i);
                            if (payload.Length > 0)
                                text.Append('#').Append(Convert.ToHexString(payload));
                        }
                    }
                }

                text.Append('\n');
            }

            segments.Add(text.ToString());
        }

        return segments;
    }

    #endregion
}
