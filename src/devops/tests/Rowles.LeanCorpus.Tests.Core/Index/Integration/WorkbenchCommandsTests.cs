using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Cli;
using Rowles.LeanCorpus.Cli.Creation;
using Rowles.LeanCorpus.Cli.Rendering;
using Rowles.LeanCorpus.Cli.TestLab;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Inspection;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Spectre.Console.Testing;

namespace Rowles.LeanCorpus.Tests.Core.Index;

[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class WorkbenchCommandsTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public WorkbenchCommandsTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Fact(DisplayName = "Workbench: inspection does not create missing directories")]
    public void Inspector_MissingDirectory_IsNotCreated()
    {
        string path = Path.Combine(_fixture.Path, "missing-inspection-directory");
        Assert.Throws<ArgumentException>(() => new IndexInspector(path));
        Assert.False(Directory.Exists(path));
    }

    [Fact(DisplayName = "Workbench: physical inspection reports file count and bytes")]
    public void Inspector_PhysicalStatistics_MatchDirectoryFiles()
    {
        string path = CreateSimpleIndex("inspection-statistics");
        using var inspector = new IndexInspector(path);
        var files = Directory.EnumerateFiles(path).Select(static file => new FileInfo(file)).ToArray();
        Assert.Equal(files.Length, inspector.Overview.FileCount);
        Assert.Equal(files.Sum(static file => file.Length), inspector.Overview.TotalSizeBytes);
    }

    [Theory(DisplayName = "Workbench: invalid browser input returns to the menu")]
    [InlineData(4, "-1")]
    [InlineData(5, "(")]
    public void Browser_InvalidInputCanReturnToMenuAndExit(int viewIndex, string input)
    {
        string source = CreateSimpleIndex($"workbench-browser-invalid-{viewIndex}");
        var console = new TestConsole().Interactive();
        for (int i = 0; i < viewIndex; i++)
            console.Input.PushKey(ConsoleKey.DownArrow);
        console.Input.PushKey(ConsoleKey.Enter);
        if (viewIndex == 5)
            console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushTextWithEnter(input);
        for (int i = 0; i < 12; i++)
            console.Input.PushKey(ConsoleKey.DownArrow);
        console.Input.PushKey(ConsoleKey.Enter);
        using var inspector = new IndexInspector(source);

        Assert.Equal(CliExitCodes.Success, WorkbenchBrowser.Browse(console, inspector));
        Assert.Contains("Unable to open this view", console.Output);
        int error = console.Output.IndexOf("Unable to open this view", StringComparison.Ordinal);
        Assert.Contains("LeanCorpus CLI Workbench", console.Output[error..]);
    }

    [Fact(DisplayName = "Workbench: compaction releases its writer before verifying the result")]
    public void Compact_MergesCopiedIndexAndPreservesSource()
    {
        string source = Path.Combine(_fixture.Path, "workbench-compact-source");
        IndexCreator.CreatePreset("vector-flat", source, 42, 8, 8, "Clustered", "en");
        string mutated = Path.Combine(_fixture.Path, "workbench-compact-mutated");
        string destination = Path.Combine(_fixture.Path, "workbench-compact-result");
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(CliExitCodes.Success, IndexCheckerCli.Run(
            ["testlab", "mutate", source, mutated, "--mode", "many-small-segments", "--count", "4"], output, error));
        IndexFingerprintResult before = IndexFingerprinter.Calculate(mutated);
        Assert.True(before.SegmentCount > 1);

        int exitCode = IndexCheckerCli.Run(["transform", "compact", mutated, destination, "--segments", "1"], output, error);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(error.ToString());
        IndexFingerprintResult after = IndexFingerprinter.Calculate(destination);
        Assert.Equal(1, after.SegmentCount);
        Assert.Equal(before.LogicalFingerprint, after.LogicalFingerprint);
        using var inspector = new IndexInspector(destination);
        Assert.True(inspector.Overview.HasVectors);
        Assert.Equal(before.PhysicalFingerprint, IndexFingerprinter.Calculate(mutated).PhysicalFingerprint);
    }

    [Fact(DisplayName = "Workbench: redirected analysis is stable plain text")]
    public void Analyse_RedirectedOutputUsesPlainFallback()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["analyse", "Hello, world!"], output, error);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(
            ["0\thello\t0..5\tpos+1/1\tterm", "1\tworld\t7..12\tpos+1/1\tterm"],
            output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Empty(error.ToString());
    }

    [Fact(DisplayName = "Workbench: DataForge preset writes a reproducible recipe and manifest")]
    public void CreatePreset_WritesRecipeAndDataForgeManifest()
    {
        string path = Path.Combine(_fixture.Path, "workbench-created-preset");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(
            ["create", "preset", "search-small", path, "--seed", "42", "--count", "8", "--json"], output, error);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(error.ToString());
        using JsonDocument report = JsonDocument.Parse(output.ToString());
        Assert.Equal(8, report.RootElement.GetProperty("DocumentCount").GetInt32());
        string recipePath = Path.Combine(path, ".leancorpus", "recipe.json");
        string dataForgeManifestPath = Path.Combine(path, ".leancorpus", "dataforge-manifest.json");
        Assert.True(File.Exists(recipePath));
        Assert.True(File.Exists(dataForgeManifestPath));
        using JsonDocument recipe = JsonDocument.Parse(File.ReadAllBytes(recipePath));
        Assert.Equal("search-small", recipe.RootElement.GetProperty("preset").GetString());
        Assert.Equal(42, recipe.RootElement.GetProperty("seed").GetInt32());
        Assert.Equal(8, recipe.RootElement.GetProperty("recordCount").GetInt32());
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllBytes(dataForgeManifestPath));
        Assert.Equal(42, manifest.RootElement.GetProperty("seed").GetInt32());
        Assert.Equal(8, manifest.RootElement.GetProperty("recordCount").GetInt32());

        // The same recipe again gives the same index, another seed a different one.
        string again = Path.Combine(_fixture.Path, "workbench-created-preset-again");
        string other = Path.Combine(_fixture.Path, "workbench-created-preset-other");
        IndexCreationResult repeated = IndexCreator.CreatePreset("search-small", again, 42, 8, 32, "Clustered", "en");
        IndexCreationResult different = IndexCreator.CreatePreset("search-small", other, 43, 8, 32, "Clustered", "en");
        Assert.Equal(recipe.RootElement.GetProperty("recipeIdentity").GetString(), repeated.RecipeIdentity);
        Assert.NotEqual(repeated.RecipeIdentity, different.RecipeIdentity);
        Assert.Equal(IndexFingerprinter.Calculate(path).LogicalFingerprint, IndexFingerprinter.Calculate(again).LogicalFingerprint);
        Assert.NotEqual(IndexFingerprinter.Calculate(path).LogicalFingerprint, IndexFingerprinter.Calculate(other).LogicalFingerprint);
    }

    [Fact(DisplayName = "Workbench: retired BBQ preset is rejected before creating an index")]
    public void CreatePreset_RetiredBbqReturnsStableErrorWithoutCreatingIndex()
    {
        string path = Path.Combine(_fixture.Path, "workbench-retired-bbq");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(
            ["create", "preset", "vector-bbq", path, "--json"], output, error);

        Assert.Equal(CliExitCodes.InvalidArguments, exitCode);
        Assert.StartsWith(
            "The 'vector-bbq' preset is retired. Rebuild from the original documents and embeddings into a Float32 index; historical Int8 and BBQ data remain readable.",
            error.ToString());
        Assert.Empty(output.ToString());
        Assert.False(Directory.Exists(path));
    }

    [Theory]
    [InlineData("vector-hnsw")]
    [InlineData("vector-int8")]
    public void CreatePreset_RetiredVectorModesFailBeforeCreatingAnIndex(string preset)
    {
        string path = Path.Combine(_fixture.Path, $"workbench-retired-{preset}");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["create", "preset", preset, path, "--json"], output, error);

        Assert.Equal(CliExitCodes.InvalidArguments, exitCode);
        Assert.Contains($"The '{preset}' preset is retired. New vector indexes store Float32 values, searched exactly or through an opt-in Float32 vector graph", error.ToString());
        Assert.Empty(output.ToString());
        Assert.False(Directory.Exists(path));
    }

    [Fact(DisplayName = "Workbench: retired BBQ recipe cannot be reproduced into a new index")]
    public void Reproduce_RetiredBbqRecipeReturnsStableErrorWithoutCreatingIndex()
    {
        string source = Path.Combine(_fixture.Path, "workbench-retired-bbq-recipe");
        string metadata = Path.Combine(source, ".leancorpus");
        string outputPath = Path.Combine(_fixture.Path, "workbench-retired-bbq-reproduction");
        Directory.CreateDirectory(metadata);
        File.WriteAllText(Path.Combine(metadata, "recipe.json"), "{\"schemaVersion\":1,\"preset\":\"vector-bbq\"}");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(["create", "reproduce", source, outputPath], output, error);

        Assert.Equal(CliExitCodes.InvalidArguments, exitCode);
        Assert.StartsWith(
            "Recipe preset 'vector-bbq' is retired. Rebuild from the original documents and embeddings into a separate Float32 index.",
            error.ToString());
        Assert.Empty(output.ToString());
        Assert.False(Directory.Exists(outputPath));
    }

    [Fact(DisplayName = "Workbench: recipe reproduction compares logically equal")]
    public void Reproduce_ProducesLogicallyEquivalentIndex()
    {
        string source = Path.Combine(_fixture.Path, "workbench-reproduce-source");
        string destination = Path.Combine(_fixture.Path, "workbench-reproduce-copy");
        using var createOutput = new StringWriter();
        using var createError = new StringWriter();
        using var reproduceOutput = new StringWriter();
        using var reproduceError = new StringWriter();
        using var diffOutput = new StringWriter();
        using var diffError = new StringWriter();

        int createExit = IndexCheckerCli.Run(
            ["create", "preset", "search-small", source, "--seed", "987", "--count", "8"], createOutput, createError);
        int reproduceExit = IndexCheckerCli.Run(["create", "reproduce", source, destination], reproduceOutput, reproduceError);
        int diffExit = IndexCheckerCli.Run(["index", "diff", source, destination, "--logical", "--json"], diffOutput, diffError);

        Assert.Equal(CliExitCodes.Success, createExit);
        Assert.Equal(CliExitCodes.Success, reproduceExit);
        Assert.Equal(CliExitCodes.Success, diffExit);
        Assert.Empty(createError.ToString());
        Assert.Empty(reproduceError.ToString());
        Assert.Empty(diffError.ToString());
        using JsonDocument diff = JsonDocument.Parse(diffOutput.ToString());
        Assert.True(diff.RootElement.GetProperty("LogicalEquivalent").GetBoolean());
        using (var searcher = new IndexSearcher(new MMapDirectory(destination)))
            Assert.Equal(8, searcher.Stats.LiveDocCount);

        // The comparison has to be able to fail: another seed gives other documents.
        string other = Path.Combine(_fixture.Path, "workbench-reproduce-other");
        Assert.Equal(CliExitCodes.Success, IndexCheckerCli.Run(["create", "preset", "search-small", other, "--seed", "988", "--count", "8"], createOutput, createError));
        Assert.NotEqual(IndexFingerprinter.Calculate(source).LogicalFingerprint, IndexFingerprinter.Calculate(other).LogicalFingerprint);
    }

    [Fact(DisplayName = "Workbench: corruption writes deterministic manifest without changing source")]
    public void Corrupt_CopiesAndRecordsMutation()
    {
        string source = CreateSimpleIndex("workbench-corrupt-source");
        string destination = Path.Combine(_fixture.Path, "workbench-corrupt-copy");
        string sourceFingerprint = IndexFingerprinter.Calculate(source).PhysicalFingerprint;
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(
            ["testlab", "corrupt", source, destination, "--component", "postings", "--mode", "truncate", "--seed", "7"], output, error);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(error.ToString());
        Assert.Equal(sourceFingerprint, IndexFingerprinter.Calculate(source).PhysicalFingerprint);
        using JsonDocument mutation = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(destination, ".leancorpus", "mutation.json")));
        Assert.Equal("postings", mutation.RootElement.GetProperty("Component").GetString());
        Assert.True(mutation.RootElement.TryGetProperty("BaseLogicalFingerprint", out _));
        Assert.True(mutation.RootElement.TryGetProperty("BaseRecipeIdentity", out _));
        Assert.Equal("truncate", mutation.RootElement.GetProperty("Mode").GetString());
        Assert.Equal(7UL, mutation.RootElement.GetProperty("Seed").GetUInt64());
        Assert.Equal("seg_0.pos", mutation.RootElement.GetProperty("TargetFile").GetString());

        // Half of the postings are left, and nothing else was touched.
        byte[] whole = File.ReadAllBytes(Path.Combine(source, "seg_0.pos"));
        Assert.Equal(whole[..(whole.Length / 2)], File.ReadAllBytes(Path.Combine(destination, "seg_0.pos")));
        Assert.Equal(whole.Length, mutation.RootElement.GetProperty("OriginalLength").GetInt64());
        Assert.Equal(whole.Length / 2, mutation.RootElement.GetProperty("ResultingLength").GetInt64());
        Assert.All(Directory.GetFiles(source).Where(static file => !file.EndsWith(".pos", StringComparison.Ordinal) && !file.EndsWith(".lock", StringComparison.Ordinal)),
            file => Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(destination, Path.GetFileName(file)))));
    }

    [Fact(DisplayName = "Workbench: frozen migration preset preserves release fixture provenance")]
    public void CodecMigrationPreset_InstallsPinnedReleaseFixture()
    {
        string path = Path.Combine(_fixture.Path, "workbench-codec-migration-required");
        IndexCreationResult result = IndexCreator.CreatePreset("codec-migration-required", path, 42, null, 32, "Clustered", "en");

        Assert.Equal(8, result.DocumentCount);
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, ".leancorpus", "migration-fixture-manifest.json")));
        Assert.Equal("3.1.1", manifest.RootElement.GetProperty("LeanCorpusPackageVersion").GetString());
        Assert.Equal("cf124d5a2b9b3bf623cd69f98ea25c5a2e3f7d67ac9bdb4c017a60a00d00e478", manifest.RootElement.GetProperty("PackageSha256").GetString());
        using JsonDocument recipe = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, ".leancorpus", "recipe.json")));
        Assert.Equal("fixture", recipe.RootElement.GetProperty("mode").GetString());
        Assert.Equal("codec-migration-required", recipe.RootElement.GetProperty("preset").GetString());
        Assert.Equal(result.RecipeIdentity, recipe.RootElement.GetProperty("recipeIdentity").GetString());
        using var inspector = new IndexInspector(path);
        Assert.Equal(8, inspector.Overview.DocumentCount);
        Assert.True(inspector.Overview.HasVectors);
        Assert.Equal("be1bf636c7cb75038a0d50a1d5995a0ad9465eaef95c927e2146f57525ac7b44", result.RecipeIdentity);
        Assert.Equal("ecbffc14996b10374beb92d86a71648ad470c0c4c23889647e4950a72574830f",
            recipe.RootElement.GetProperty("parameters").GetProperty("archiveSha256").GetString());

        // It holds what the release's own manifest says it holds.
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(6, searcher.Count(new MatchAllDocsQuery()));
        var geo = manifest.RootElement.GetProperty("GeoQuery");
        var hit = Assert.Single(searcher.Search(new GeoDistanceQuery("location", geo.GetProperty("Latitude").GetDouble(),
            geo.GetProperty("Longitude").GetDouble(), geo.GetProperty("RadiusMetres").GetDouble()), 10, TestContext.Current.CancellationToken).ScoreDocs);
        Assert.Equal([geo.GetProperty("ExpectedIds")[0].GetString()!], searcher.GetStoredFields(hit.DocId)["id"]);
    }

    [Fact(DisplayName = "Workbench: Spectre renderer writes structured field table")]
    public void SpectreFieldsRenderer_RendersFieldCapabilities()
    {
        var console = new TestConsole { Profile = { Width = 200 } };
        IndexInspectionRenderer.Fields(console,
        [
            new IndexInspectionField("body", true, false, true, true, false, 1, 2, 3, 4, null, null, null, null, null, null),
            new IndexInspectionField("embedding", false, true, false, false, false, 1, 5, null, null, 16, true, false, null, VectorQuantisation.Int8, null) { HasVectorGraph = true, VectorGraphNodeCount = 7 },
            new IndexInspectionField("place", false, false, false, false, false, 1, 6, null, null, null, null, null, null, null, SpatialFieldKind.GeoPoint)
        ]);

        Assert.Equal(
            [
                ["Field", "Indexed", "Stored", "DocValues", "Docs", "Terms / TF", "Vector", "Spatial"],
                ["body", "yes", "no", "yes", "2", "3 / 4", "", ""],
                ["embedding", "no", "yes", "no", "5", "", "16d, Int8, HNSW no (0), graph yes (7)", ""],
                ["place", "no", "no", "no", "6", "", "", "GeoPoint"],
            ],
            console.Output.Split('\n').Where(static line => line.Contains('│'))
                .Select(static line => line.Trim().Trim('│').Split('│').Select(static cell => cell.Trim()).ToArray()));
    }

    [Fact(DisplayName = "Workbench: workload replay checks deterministic expected results")]
    public void WorkloadCreationAndReplay_PreservesExpectedResults()
    {
        string path = Path.Combine(_fixture.Path, "workbench-workload");
        using var createOutput = new StringWriter();
        using var createError = new StringWriter();

        int createExit = IndexCheckerCli.Run(
            ["create", "workload", path, "--seed", "42", "--count", "64", "--queries", "16", "--json"], createOutput, createError);

        Assert.Equal(CliExitCodes.Success, createExit);
        Assert.Empty(createError.ToString());
        Assert.True(File.Exists(Path.Combine(path, "dataset", "manifest.json")));
        Assert.True(File.Exists(Path.Combine(path, "recipe.json")));

        // Work out from the dataset itself which documents each query must find.
        string[] bodies = [.. File.ReadLines(Path.Combine(path, "dataset", "records.ndjson"))
            .Select(static line => JsonNode.Parse(line)!["body"]!.GetValue<string>())];
        Assert.Equal(64, bodies.Length);
        string expectedPath = Path.Combine(path, "expected.json");
        JsonArray expected = JsonNode.Parse(File.ReadAllText(expectedPath))!.AsArray();
        string[] queries = [.. File.ReadLines(Path.Combine(path, "queries.jsonl"))
            .Select(static line => JsonNode.Parse(line)!["query"]!.GetValue<string>())];
        Assert.Equal((16, 16), (queries.Length, expected.Count));
        for (int i = 0; i < queries.Length; i++)
        {
            int[] matching = [.. Enumerable.Range(0, 64).Where(doc => Matches(bodies[doc], queries[i]))];
            int[] recorded = [.. expected[i]!["documentIds"]!.AsArray().Select(static id => id!.GetValue<int>())];
            Assert.Equal(Math.Min(10, matching.Length), recorded.Length);
            Assert.Subset(matching.ToHashSet(), recorded.ToHashSet());
        }

        Assert.Equal((CliExitCodes.Success, 0), Replay());
        var changed = expected.First(static entry => entry!["documentIds"]!.AsArray().Count > 1)!["documentIds"]!.AsArray();
        changed.RemoveAt(0);
        File.WriteAllText(expectedPath, expected.ToJsonString());
        Assert.Equal((CliExitCodes.ValidationErrors, 1), Replay());

        (int ExitCode, int Differences) Replay()
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            int exitCode = IndexCheckerCli.Run(["search", "replay", path, "--json"], output, error);
            Assert.Empty(error.ToString());
            using JsonDocument replay = JsonDocument.Parse(output.ToString());
            Assert.Equal(16, replay.RootElement.GetProperty("QueryCount").GetInt32());
            Assert.Equal(0, replay.RootElement.GetProperty("FailureCount").GetInt32());
            return (exitCode, replay.RootElement.GetProperty("ResultDifferenceCount").GetInt32());
        }

        static bool Matches(string body, string query)
        {
            string text = " " + string.Join(' ', Regex.Matches(body.ToLowerInvariant(), "[a-z0-9]+", RegexOptions.None, TimeSpan.FromSeconds(10)).Select(static m => m.Value)) + " ";
            return query switch
            {
                "\"new york\"" => text.Contains(" new york ", StringComparison.Ordinal),
                "govern*" => text.Contains(" govern", StringComparison.Ordinal),
                "government AND public" => text.Contains(" government ", StringComparison.Ordinal) && text.Contains(" public ", StringComparison.Ordinal),
                _ => text.Contains($" {query} ", StringComparison.Ordinal),
            };
        }
    }

    [Fact(DisplayName = "Workbench: a custom field keeps its facets when its type has spaces around it")]
    public void CustomFieldTypeWithSpaces_KeepsItsUsage()
    {
        string schema = Path.Combine(_fixture.Path, "workbench-spaced-schema.json");
        string index = Path.Combine(_fixture.Path, "workbench-spaced-index");
        File.WriteAllText(schema, """{ "schemaVersion": 1, "fields": [ { "name": "category", "type": " keyword ", "source": "category", "facet": true } ] }""");
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(CliExitCodes.Success, IndexCheckerCli.Run(["create", "custom", index, "--schema", schema, "--seed", "321", "--count", "8"], output, error));

        using var searcher = new Rowles.LeanCorpus.Search.Searcher.IndexSearcher(new Rowles.LeanCorpus.Store.MMapDirectory(index));
        var (_, facets) = searcher.SearchWithFacets(new Rowles.LeanCorpus.Search.Queries.MatchAllDocsQuery(), 10, "category");
        Assert.NotEmpty(Assert.Single(facets).Buckets);
    }

    [Fact(DisplayName = "Workbench: custom schema recipe reproduces logical content")]
    public void CustomSchemaCreationAndReproduction_PreservesLogicalFingerprint()
    {
        string schema = Path.Combine(_fixture.Path, "workbench-custom-schema.json");
        string source = Path.Combine(_fixture.Path, "workbench-custom-schema-index");
        string recreated = Path.Combine(_fixture.Path, "workbench-custom-schema-recreated");
        File.WriteAllText(schema, """
            {
              "schemaVersion": 1,
              "compound": true,
              "fields": [
                { "name": "title", "type": "text", "source": "title", "stored": true, "positions": true },
                { "name": "category", "type": "keyword", "source": "category", "stored": true, "docValues": true, "facet": true },
                { "name": "price", "type": "double", "source": "price", "stored": true, "docValues": true },
                { "name": "embedding", "type": "vector", "dimensions": 8 },
                { "name": "location", "type": "geoPoint" }
              ]
            }
            """);
        using var createOutput = new StringWriter();
        using var createError = new StringWriter();
        using var reproduceOutput = new StringWriter();
        using var reproduceError = new StringWriter();
        using var diffOutput = new StringWriter();
        using var diffError = new StringWriter();

        int createExit = IndexCheckerCli.Run(["create", "custom", source, "--schema", schema, "--seed", "321", "--count", "8"], createOutput, createError);
        int reproduceExit = IndexCheckerCli.Run(["create", "reproduce", source, recreated], reproduceOutput, reproduceError);
        int diffExit = IndexCheckerCli.Run(["index", "diff", source, recreated, "--logical", "--json"], diffOutput, diffError);

        Assert.Equal(CliExitCodes.Success, createExit);
        Assert.Equal(CliExitCodes.Success, reproduceExit);
        Assert.Equal(CliExitCodes.Success, diffExit);
        Assert.Empty(createError.ToString());
        Assert.Empty(reproduceError.ToString());
        Assert.Empty(diffError.ToString());
        using JsonDocument diff = JsonDocument.Parse(diffOutput.ToString());
        Assert.True(diff.RootElement.GetProperty("LogicalEquivalent").GetBoolean());
        Assert.True(File.Exists(Path.Combine(source, ".leancorpus", "schema.json")));
        Assert.True(File.Exists(Path.Combine(source, ".leancorpus", "dataforge-manifest.json")));

        // The diff only says the two agree, so compare the first with the records it was made from.
        JsonNode[] records = [.. File.ReadLines(Path.Combine(source, ".leancorpus", "dataforge", "records.ndjson"))
            .Select(static line => JsonNode.Parse(line)!)];
        Assert.Equal(8, records.Length);
        using var directory = new MMapDirectory(source);
        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal(8, reader.MaxDoc);
        for (int doc = 0; doc < 8; doc++)
        {
            var stored = searcher.GetStoredFields(doc);
            Assert.Equal(records[doc]["title"]!.GetValue<string>(), Assert.Single(stored["title"]));
            Assert.Equal(records[doc]["category"]!.GetValue<string>(), Assert.Single(stored["category"]));
            double price = records[doc]["priceMinor"]!.GetValue<double>();
            Assert.Equal(price, double.Parse(Assert.Single(stored["price"]), CultureInfo.InvariantCulture));
            Assert.True(reader.TryGetNumericValue("price", doc, out double indexedPrice));
            Assert.Equal(price, indexedPrice);
            Assert.Equal(8, reader.GetVector("embedding", doc)!.Length);
            var place = new GeoDistanceQuery("location", records[doc]["latitudeE6"]!.GetValue<double>() / 1_000_000d,
                records[doc]["longitudeE6"]!.GetValue<double>() / 1_000_000d, 10);
            Assert.Contains(searcher.Search(place, 8).ScoreDocs, hit => hit.DocId == doc);
        }
    }

    [Fact(DisplayName = "Workbench: mutation and fixture packaging preserve the source index")]
    public void MutateAndFixtureRoundTrip_KeepSourceFingerprint()
    {
        string source = CreateSimpleIndex("workbench-mutate-source");
        string destination = Path.Combine(_fixture.Path, "workbench-mutated-copy");
        string package = Path.Combine(_fixture.Path, "workbench-fixture.lcf");
        string unpacked = Path.Combine(_fixture.Path, "workbench-fixture-unpacked");
        string[] before = DescribeFiles(source);
        using var mutateOutput = new StringWriter();
        using var mutateError = new StringWriter();
        using var packOutput = new StringWriter();
        using var packError = new StringWriter();
        using var unpackOutput = new StringWriter();
        using var unpackError = new StringWriter();

        int mutateExit = IndexCheckerCli.Run(["testlab", "mutate", source, destination, "--mode", "add", "--seed", "9", "--count", "2"], mutateOutput, mutateError);
        int packExit = IndexCheckerCli.Run(["testlab", "fixture", "pack", destination, package], packOutput, packError);
        int unpackExit = IndexCheckerCli.Run(["testlab", "fixture", "unpack", package, unpacked], unpackOutput, unpackError);

        Assert.Equal(CliExitCodes.Success, mutateExit);
        Assert.Equal(CliExitCodes.Success, packExit);
        Assert.Equal(CliExitCodes.Success, unpackExit);
        Assert.Empty(mutateError.ToString());
        Assert.Empty(packError.ToString());
        Assert.Empty(unpackError.ToString());
        Assert.Equal(before, DescribeFiles(source));
        Assert.True(File.Exists(Path.Combine(destination, ".leancorpus", "mutation.json")));
        Assert.NotEqual(IndexFingerprinter.Calculate(source).PhysicalFingerprint, IndexFingerprinter.Calculate(destination).PhysicalFingerprint);
        Assert.Equal(IndexFingerprinter.Calculate(destination).PhysicalFingerprint, IndexFingerprinter.Calculate(unpacked).PhysicalFingerprint);
    }

    private static string[] DescribeFiles(string root)
        => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(file => $"{Path.GetRelativePath(root, file)}={Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))}").ToArray();

    [Fact(DisplayName = "Workbench: logical fingerprint includes per-document indexed terms")]
    public void Fingerprint_DistinguishesTermAssignmentsWithoutStoredFields()
    {
        string first = CreateTermOnlyIndex("workbench-term-assignment-first", ["apple banana", "apple cherry", "banana cherry", ""]);
        string second = CreateTermOnlyIndex("workbench-term-assignment-second", ["apple banana cherry", "apple", "banana", "cherry"]);

        IndexFingerprintResult firstFingerprint = IndexFingerprinter.Calculate(first);
        IndexFingerprintResult secondFingerprint = IndexFingerprinter.Calculate(second);

        Assert.NotEqual(firstFingerprint.LogicalFingerprint, secondFingerprint.LogicalFingerprint);
    }

    [Fact(DisplayName = "Workbench: seed search evaluates a bounded seed range")]
    public void SeedSearch_ReportsRangeAndRemovesItsTemporaryFixtures()
    {
        string temporary = Path.GetDirectoryName(RepositoryTemporaryStorage.NewPath("cli", "leancorpus-seed-search-"))!;
        string[] before = Directory.Exists(temporary) ? Directory.GetDirectories(temporary, "leancorpus-seed-search-*") : [];
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = IndexCheckerCli.Run(
            ["testlab", "seed-search", "--from", "3", "--to", "5", "--find", "segment-count", "--threshold", "1", "--count", "8", "--json"], output, error);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(error.ToString());
        using JsonDocument report = JsonDocument.Parse(output.ToString());
        Assert.Equal(3UL, report.RootElement.GetProperty("FirstSeed").GetUInt64());
        Assert.Equal(5UL, report.RootElement.GetProperty("LastSeed").GetUInt64());
        Assert.Equal(3, report.RootElement.GetProperty("SeedsEvaluated").GetInt32());
        Assert.Equal([3UL, 4UL, 5UL], report.RootElement.GetProperty("Matches").EnumerateArray().Select(static match => match.GetProperty("Seed").GetUInt64()));
        Assert.Empty(Directory.GetDirectories(temporary, "leancorpus-seed-search-*").Except(before));
    }

    private string CreateSimpleIndex(string name)
    {
        string path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        var document = new LeanDocument();
        document.Add(new StringField("id", "doc-1"));
        document.Add(new TextField("body", "workbench corruption sample", stored: true));
        writer.AddDocument(document);
        writer.Commit();
        return path;
    }

    private string CreateTermOnlyIndex(string name, IReadOnlyList<string> documents)
    {
        string path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        foreach (string content in documents)
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", content, stored: false));
            writer.AddDocument(document);
        }
        writer.Commit();
        return path;
    }
}
