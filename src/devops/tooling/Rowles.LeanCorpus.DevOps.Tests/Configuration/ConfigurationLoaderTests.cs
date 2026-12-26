using System.Text.Json.Nodes;
using System.Text.Json;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Repository;

namespace Rowles.LeanCorpus.DevOps.Tests.Configuration;

public sealed class ConfigurationLoaderTests
{
    [Fact]
    public void FuzzyParityFamiliesRecordTheMatchedClassicLevenshteinParameters()
    {
        var checkout = RepositoryPaths.Resolve(explicitRepositoryPath: null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        var manifestPath = Path.Combine(checkout.RepositoryRoot, ".config", "devops", "benchmark-cases.json");
        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var families = document.RootElement.GetProperty("caseFamilies").EnumerateArray()
            .Where(static item => item.GetProperty("benchmarkClass").GetString() == "FuzzyQueryBenchmarks")
            .ToDictionary(static item => item.GetProperty("id").GetString()!, StringComparer.Ordinal);

        var expectedEditDistances = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["fuzzy-parity-zero-edit-leancorpus"] = "0",
            ["fuzzy-parity-zero-edit-lucenenet"] = "0",
            ["fuzzy-parity-edit1-leancorpus"] = "1",
            ["fuzzy-parity-edit1-lucenenet"] = "1",
            ["fuzzy-parity-edit2-leancorpus"] = "2",
            ["fuzzy-parity-edit2-lucenenet"] = "2"
        };

        var loaded = new ConfigurationLoader(checkout.RepositoryRoot).Load().BenchmarkCases;
        foreach (var (id, maxEdits) in expectedEditDistances)
        {
            Assert.Equal(
                families[id].GetProperty("semanticParameters").EnumerateObject().Select(static item => (item.Name, item.Value.GetString()!)).Order(),
                loaded.Single(item => item.Id == id).SemanticParameters.Select(static item => (item.Key, item.Value)).Order());
            var parameters = families[id].GetProperty("semanticParameters");
            Assert.Equal(maxEdits, parameters.GetProperty("maxEdits").GetString());
            Assert.Equal("50", parameters.GetProperty("maxExpansions").GetString());
            Assert.Equal("0", parameters.GetProperty("prefixLength").GetString());
            Assert.Equal("false", parameters.GetProperty("transpositions").GetString());
        }
    }

    [Fact]
    public void FuzzyCacheRegistersUncachedNegativeCaseWithoutComparisonGroup()
    {
        var checkout = RepositoryPaths.Resolve(explicitRepositoryPath: null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        var configuration = new ConfigurationLoader(checkout.RepositoryRoot).Load();

        var benchmarkCase = configuration.BenchmarkCases.Single(item => item.Id == "fuzzy-cache-negative-uncached");

        Assert.Equal("FuzzyExpansionCacheBenchmarks", benchmarkCase.BenchmarkClass);
        Assert.Equal(["UncachedNegativeExpansionCache"], benchmarkCase.BenchmarkMethods);
        Assert.Equal("UncachedExpansion", benchmarkCase.CachePolicy);
        Assert.Null(benchmarkCase.ComparisonGroup);
        Assert.Equal("Unqualified", benchmarkCase.Classification);
        Assert.Contains("dictionary", benchmarkCase.QualityProof, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CapacityOneAsyncStressIsExplicitAndHasIndependentDocumentBudgets()
    {
        var checkout = RepositoryPaths.Resolve(explicitRepositoryPath: null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        var configuration = new ConfigurationLoader(checkout.RepositoryRoot).Load();

        var suite = configuration.BenchmarkSuites["async-index-stress"];
        Assert.True(suite.ExplicitOnly);
        Assert.Equal(["AsyncIndexingCapacityOneStressBenchmarks"], suite.BenchmarkClasses);

        var bounded = configuration.BenchmarkStrategies["async-stress"];
        Assert.Equal(1_000, bounded.DocCount);
        Assert.Equal(30, bounded.AggregateTimeoutMinutes);
        Assert.Equal(30, bounded.ProjectTimeoutMinutes);

        var deep = configuration.BenchmarkStrategies["async-stress-deep"];
        Assert.Equal(100_000, deep.DocCount);
        Assert.Equal(1_440, deep.AggregateTimeoutMinutes);
        Assert.Equal(1_440, deep.ProjectTimeoutMinutes);
    }

    [Fact]
    public void LoadsVersionedManagedConfigurationSetsAndResolvesReferences()
    {
        var checkout = RepositoryPaths.Resolve(explicitRepositoryPath: null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        var configuration = new ConfigurationLoader(checkout.RepositoryRoot).Load();

        // Every entry of every file.
        AssertKeys("test-suites.json", configuration.TestSuites.Keys);
        AssertKeys("code-areas.json", configuration.CodeAreas.Keys);
        AssertKeys("benchmark-projects.json", configuration.BenchmarkProjects.Keys);
        AssertKeys("benchmark-suites.json", configuration.BenchmarkSuites.Keys);
        AssertKeys("benchmark-strategies.json", configuration.BenchmarkStrategies.Keys);
        AssertKeys("benchmark-datasets.json", configuration.BenchmarkDatasets.Keys);
        AssertKeys("benchmark-groups.json", configuration.BenchmarkGroups.Keys);
        using (var cases = Read("benchmark-cases.json"))
        {
            Assert.Equal(cases.RootElement.GetProperty("caseFamilies").EnumerateArray().Select(static item => item.GetProperty("id").GetString()!).Order(StringComparer.Ordinal),
                configuration.BenchmarkCases.Select(static item => item.Id).Order(StringComparer.Ordinal));
        }

        JsonDocument Read(string file) => JsonDocument.Parse(File.ReadAllText(Path.Combine(checkout.RepositoryRoot, ".config", "devops", file)));
        void AssertKeys(string file, IEnumerable<string> loaded)
        {
            using var document = Read(file);
            Assert.Equal(document.RootElement.GetProperty("data").EnumerateObject().Select(static item => item.Name).Order(StringComparer.Ordinal), loaded.Order(StringComparer.Ordinal));
        }

        Assert.Contains(configuration.BenchmarkCases, benchmarkCase => benchmarkCase.Id == "fuzzy-negative-no-hit-leancorpus");
        Assert.Contains(configuration.BenchmarkCases, benchmarkCase => benchmarkCase.Id == "fuzzy-parity-zero-edit-leancorpus");
        Assert.Contains(configuration.BenchmarkCases, benchmarkCase => benchmarkCase.Id == "fuzzy-parity-zero-edit-lucenenet");
        Assert.Contains(configuration.BenchmarkCases, benchmarkCase => benchmarkCase.Id == "fuzzy-cache-eviction-cycle");
        Assert.Contains(configuration.BenchmarkCases, benchmarkCase => benchmarkCase.Id == "fuzzy-cache-negative-uncached");
        var suggesterFamilies = configuration.BenchmarkCases
            .Where(benchmarkCase => benchmarkCase.BenchmarkClass == "SuggesterBenchmarks")
            .ToArray();
        Assert.Equal(3, suggesterFamilies.Length);
        Assert.All(suggesterFamilies, benchmarkCase =>
        {
            Assert.Equal("Directional", benchmarkCase.Classification);
            Assert.Null(benchmarkCase.ComparisonGroup);
            Assert.Equal("bval-15-suggester-quality-ground-truth", benchmarkCase.SemanticParameters["qualityFixture"]);
        });
        var zeroEditFamily = configuration.BenchmarkCases.Single(benchmarkCase => benchmarkCase.Id == "fuzzy-parity-zero-edit-leancorpus");
        Assert.Equal("0", zeroEditFamily.SemanticParameters["maxEdits"]);
        Assert.Equal("50", zeroEditFamily.SemanticParameters["maxExpansions"]);
        Assert.Equal("0", zeroEditFamily.SemanticParameters["prefixLength"]);
        Assert.Equal("false", zeroEditFamily.SemanticParameters["transpositions"]);
        Assert.Contains("maxEdits=0", zeroEditFamily.QualityProof, StringComparison.Ordinal);
        Assert.Contains("maxExpansions=50", zeroEditFamily.QualityProof, StringComparison.Ordinal);
        Assert.Contains("prefixLength=0", zeroEditFamily.QualityProof, StringComparison.Ordinal);
        Assert.Contains("transpositions=false", zeroEditFamily.QualityProof, StringComparison.Ordinal);
        Assert.Equal(["FuzzyQueryBenchmarks"], configuration.BenchmarkSuites["fuzzy-parity"].BenchmarkClasses);
        Assert.Equal(["FuzzyExpansionCacheBenchmarks", "FuzzyCacheWorkingSetBenchmarks"], configuration.BenchmarkSuites["fuzzy-cache"].BenchmarkClasses);
        Assert.Equal(["fuzzy"], configuration.BenchmarkSuites["fuzzy-parity"].Aliases);
        Assert.Equal(15, configuration.BenchmarkCorrectnessAudit.Gates.Length);
        Assert.All(configuration.BenchmarkCorrectnessAudit.Gates,
            gate => Assert.Equal("Quarantined", gate.Status));
        Assert.All(configuration.BenchmarkCorrectnessAudit.Gates,
            gate => Assert.Equal("ExecutedPassing", gate.FixtureState));
        Assert.NotEmpty(configuration.BenchmarkCaseExclusions);
        Assert.All(configuration.BenchmarkCaseExclusions,
            exclusion => Assert.True(exclusion.ExpiresOn >= DateOnly.FromDateTime(DateTime.UtcNow)));
        Assert.Equal("synthetic", configuration.DefaultBenchmarkDataset);
        Assert.Contains("core", configuration.TestSuites.Keys);
    }

    [Fact]
    public void BenchmarkStrategiesDeclareIndependentAggregateBuildAndProjectBudgets()
    {
        var checkout = RepositoryPaths.Resolve(explicitRepositoryPath: null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        var strategiesPath = Path.Combine(checkout.RepositoryRoot, ".config", "devops", "benchmark-strategies.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(strategiesPath));
        var strategies = document.RootElement.GetProperty("data");
        var exhaustive = strategies.GetProperty("exhaustive");

        Assert.Equal(1440, exhaustive.GetProperty("AggregateTimeoutMinutes").GetInt32());
        Assert.InRange(exhaustive.GetProperty("BuildTimeoutMinutes").GetInt32(), 1, 40_000);
        Assert.InRange(exhaustive.GetProperty("ProjectTimeoutMinutes").GetInt32(), 1, 40_000);
        Assert.True(strategies.GetProperty("quick-compare").GetProperty("AggregateTimeoutMinutes").GetInt32() < 1440);

        var loaded = new ConfigurationLoader(checkout.RepositoryRoot).Load();
        foreach (var strategy in strategies.EnumerateObject())
        {
            var read = loaded.BenchmarkStrategies[strategy.Name];
            Assert.Equal(
                (strategy.Value.GetProperty("AggregateTimeoutMinutes").GetInt32(), strategy.Value.GetProperty("BuildTimeoutMinutes").GetInt32(), strategy.Value.GetProperty("ProjectTimeoutMinutes").GetInt32()),
                (read.AggregateTimeoutMinutes, read.BuildTimeoutMinutes, read.ProjectTimeoutMinutes));
        }
    }

    [Theory]
    [InlineData("AggregateTimeoutMinutes", 0)]
    [InlineData("AggregateTimeoutMinutes", 40_001)]
    [InlineData("BuildTimeoutMinutes", 0)]
    [InlineData("BuildTimeoutMinutes", 40_001)]
    [InlineData("ProjectTimeoutMinutes", 0)]
    [InlineData("ProjectTimeoutMinutes", 40_001)]
    public void RejectsBenchmarkStrategyTimeoutOutsideSupportedTimerRange(string timeout, int minutes)
    {
        using var root = TemporaryConfiguration.Create();
        var path = root.ConfigPath("benchmark-strategies.json");
        var document = JsonNode.Parse(File.ReadAllText(path))!;
        document["data"]!["exhaustive"]![timeout] = minutes;
        File.WriteAllText(path, document.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains(timeout, error.Message, StringComparison.Ordinal);
        Assert.Contains("between 1 and 40000", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsComparisonGroupWithDifferentSemanticParameters()
    {
        using var root = TemporaryConfiguration.Create();
        var path = root.ConfigPath("benchmark-cases.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!;
        var luceneFamily = manifest["caseFamilies"]!.AsArray().Single(item =>
            item!["id"]!.GetValue<string>() == "fuzzy-parity-edit1-lucenenet");
        luceneFamily!["semanticParameters"]!["maxEdits"] = "2";
        File.WriteAllText(path, manifest.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("comparison group 'fuzzy-parity-edit1-20k' has incompatible semantic parameters", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadsBritishSerialisationSelectorsAndRejectsAmericanAliases()
    {
        var checkout = RepositoryPaths.Resolve(explicitRepositoryPath: null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        var configuration = new ConfigurationLoader(checkout.RepositoryRoot).Load();

        Assert.Contains("serialisation", configuration.CodeAreas.Keys);
        Assert.False(configuration.CodeAreas.ContainsKey("serialization"));
        var codeArea = configuration.CodeAreas["serialisation"];
        Assert.Contains("src/core/Rowles.LeanCorpus/Serialisation/**", codeArea.Globs);
        Assert.Equal("core:Serialisation", Assert.Single(codeArea.Targets));

        Assert.Contains("Serialisation", configuration.BenchmarkGroups.Keys);
        Assert.False(configuration.BenchmarkGroups.ContainsKey("Serialization"));
        var benchmarkGroup = configuration.BenchmarkGroups["Serialisation"];
        Assert.Equal("Serialisation", benchmarkGroup.Area);
        Assert.Contains("src/core/Rowles.LeanCorpus/Serialisation/**", benchmarkGroup.Globs);
    }

    [Fact]
    public void RejectsUnknownPropertiesAndDuplicateJsonKeys()
    {
        using var root = TemporaryConfiguration.Create();
        var testSuites = root.ConfigPath("test-suites.json");
        var document = JsonNode.Parse(File.ReadAllText(testSuites))!;
        document["data"]!["core"]!["Unexpected"] = true;
        File.WriteAllText(testSuites, document.ToJsonString());

        var unknownError = Assert.Throws<InvalidDataException>(() => root.Load());
        Assert.Contains("unknown property 'Unexpected'", unknownError.Message, StringComparison.Ordinal);

        root.Restore();
        File.WriteAllText(testSuites, "{\"schemaVersion\":1,\"schemaVersion\":1,\"data\":{\"x\":\"value\"}}");
        var duplicateError = Assert.Throws<InvalidDataException>(() => root.Load());
        Assert.Contains("duplicate property 'schemaVersion'", duplicateError.Message, StringComparison.Ordinal);

        // Further inside the file too.
        root.Restore();
        File.WriteAllText(testSuites, File.ReadAllText(testSuites).Replace("\"core\": {", "\"core\": { \"Inside\": { \"twice\": 1, \"twice\": 2 },", StringComparison.Ordinal));
        Assert.Contains("duplicate property 'twice'", Assert.Throws<InvalidDataException>(() => root.Load()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsBrowserRequiredSuiteInGenericAllSelection()
    {
        using var root = TemporaryConfiguration.Create();
        var testSuitesPath = root.ConfigPath("test-suites.json");
        var testSuites = JsonNode.Parse(File.ReadAllText(testSuitesPath))!;
        testSuites["data"]!["server-orchard-functional"]!["IncludeInAll"] = true;
        File.WriteAllText(testSuitesPath, testSuites.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("browser-required suites must be excluded from the generic all selector", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsIncompleteBenchmarkCorrectnessAudit()
    {
        using var root = TemporaryConfiguration.Create();
        var path = root.ConfigPath("benchmark-correctness-audit.json");
        var audit = JsonNode.Parse(File.ReadAllText(path))!;
        audit["gates"]!.AsArray().RemoveAt(14);
        File.WriteAllText(path, audit.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("benchmark-correctness-audit.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("15", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsBenchmarkCorrectnessAuditWhenFixtureFingerprintDiffers()
    {
        using var root = TemporaryConfiguration.Create();
        var checkout = RepositoryPaths.Resolve(explicitRepositoryPath: null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        var sourceAuditPath = Path.Combine(checkout.RepositoryRoot, ".config", "devops", "benchmark-correctness-audit.json");
        for (int gate = 0; gate < 15; gate++)
        {
            var audit = JsonNode.Parse(File.ReadAllText(sourceAuditPath))!;
            audit["gates"]![gate]!["fixtureSha256"] = new string('0', 64);
            File.WriteAllText(root.ConfigPath("benchmark-correctness-audit.json"), audit.ToJsonString());

            var error = Assert.Throws<InvalidDataException>(() => root.Load());

            Assert.Contains("fixture SHA-256", error.Message, StringComparison.Ordinal);
            Assert.Contains($"$.gates[{gate}]", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RejectsUnsupportedSchemaVersionAndInvalidSuiteReference()
    {
        using var root = TemporaryConfiguration.Create();
        var testSuites = root.ConfigPath("test-suites.json");
        var document = JsonNode.Parse(File.ReadAllText(testSuites))!;
        document["schemaVersion"] = 99;
        File.WriteAllText(testSuites, document.ToJsonString());

        var versionError = Assert.Throws<InvalidDataException>(() => root.Load());
        Assert.Contains("unsupported version 99", versionError.Message, StringComparison.Ordinal);

        root.Restore();
        var codeAreasPath = root.ConfigPath("code-areas.json");
        var codeAreas = JsonNode.Parse(File.ReadAllText(codeAreasPath))!;
        codeAreas["data"]!["store"]!["Targets"]![0] = "missing:Index";
        File.WriteAllText(codeAreasPath, codeAreas.ToJsonString());

        var referenceError = Assert.Throws<InvalidDataException>(() => root.Load());
        Assert.Contains("unknown test suite 'missing'", referenceError.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("StrictParity")]
    [InlineData("QualifiedParity")]
    public void RejectsParityBenchmarkFamilyWithoutComparisonGroup(string classification)
    {
        using var root = TemporaryConfiguration.Create();
        File.WriteAllText(root.ConfigPath("benchmark-cases.json"), """
            {
              "schemaVersion": 1,
              "exclusions": [],
              "caseFamilies": [
                {
                  "id": "fuzzy-negative-uncached",
                  "project": "core",
                  "benchmarkClass": "FuzzyQueryBenchmarks",
                  "benchmarkMethods": ["LeanCorpus_Negative_NoHits"],
                  "engineId": "leancorpus",
                  "category": "Search",
                  "operation": "FuzzySearch",
                  "datasetProfile": "synthetic-search-v1",
                  "workloadId": "fuzzy-levenshtein-v1",
                  "algorithmFamily": "FuzzyLevenshtein",
                  "cachePolicy": "UncachedExpansion",
                  "lifecyclePolicy": "warm-open",
                  "comparisonGroup": null,
                  "classification": "StrictParity",
                  "resultContract": "zero-expansions-and-zero-hits",
                  "qualityProof": "The preflight must prove zero expanded terms and zero hits for both engines.",
                  "metrics": [{ "name": "Mean", "unit": "ns", "role": "primary" }],
                  "estimatedBudget": "short"
                }
              ]
            }
            """.Replace("StrictParity", classification, StringComparison.Ordinal));

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("benchmark-cases.json", error.Message, StringComparison.Ordinal);
        Assert.True(error.Message.Contains($"{classification} requires a comparisonGroup", StringComparison.Ordinal), error.Message);
    }

    [Fact]
    public void RejectsBenchmarkCaseFamilyForUnknownProject()
    {
        using var root = TemporaryConfiguration.Create();
        File.WriteAllText(root.ConfigPath("benchmark-cases.json"), """
            {
              "schemaVersion": 1,
              "exclusions": [],
              "caseFamilies": [
                {
                  "id": "orphan-case",
                  "project": "missing",
                  "benchmarkClass": "MissingBenchmarks",
                  "benchmarkMethods": ["Run"],
                  "engineId": "leancorpus",
                  "category": "Search",
                  "operation": "Search",
                  "datasetProfile": "synthetic-search-v1",
                  "workloadId": "search-v1",
                  "algorithmFamily": "TermQuery",
                  "cachePolicy": "NotApplicable",
                  "lifecyclePolicy": "NotApplicable",
                  "comparisonGroup": null,
                  "classification": "Unqualified",
                  "resultContract": "stable-logical-results",
                  "qualityProof": "No qualification evidence is recorded.",
                  "metrics": [{ "name": "Mean", "unit": "ns", "role": "primary" }],
                  "estimatedBudget": "short"
                }
              ]
            }
            """);

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("benchmark-cases.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("unknown benchmark project 'missing'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsInvalidDatasetReferencesAndProjectPathEscape()
    {
        using var root = TemporaryConfiguration.Create();
        var datasetsPath = root.ConfigPath("benchmark-datasets.json");
        var datasets = JsonNode.Parse(File.ReadAllText(datasetsPath))!;
        datasets["data"]!["wikipedia"]![0] = "nonexistent-suite";
        File.WriteAllText(datasetsPath, datasets.ToJsonString());

        var datasetError = Assert.Throws<InvalidDataException>(() => root.Load());
        Assert.Contains("unknown benchmark suite reference", datasetError.Message, StringComparison.Ordinal);

        root.Restore();
        var testSuitesPath = root.ConfigPath("test-suites.json");
        var testSuites = JsonNode.Parse(File.ReadAllText(testSuitesPath))!;
        testSuites["data"]!["core"]!["Project"] = "../outside.csproj";
        File.WriteAllText(testSuitesPath, testSuites.ToJsonString());

        var pathError = Assert.Throws<InvalidDataException>(() => root.Load());
        Assert.Contains("existing repository project file", pathError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadsLegacySuiteStringValuesAndOptionalBenchmarkDescriptors()
    {
        using var root = TemporaryConfiguration.Create();
        var suitesPath = root.ConfigPath("benchmark-suites.json");
        var suites = JsonNode.Parse(File.ReadAllText(suitesPath))!;
        suites["suiteMetadata"] = JsonNode.Parse("""
            {
              "query": {
                "DisplayName": "Term Query",
                "Project": "core",
                "Aliases": ["term-query"],
                "Frameworks": ["net10.0", "net11.0"],
                "ExplicitOnly": false,
                "ControlledCorpusOnly": false,
                "CorpusOnly": false,
                "Datasets": ["wikipedia"]
              }
            }
            """);
        File.WriteAllText(suitesPath, suites.ToJsonString());

        File.WriteAllText(root.ConfigPath("benchmark-projects.json"), """
            {
              "schemaVersion": 1,
              "data": {
                "core": {
                  "Project": "src/devops/benchmarks/Rowles.LeanCorpus.Benchmarks/Rowles.LeanCorpus.Benchmarks.csproj",
                  "Frameworks": ["net10.0", "net11.0"],
                  "Capabilities": ["Groups", "Wikipedia"],
                  "IncludeInAll": true,
                  "IncludeWithExplicit": true
                },
                "text": {
                  "Project": "src/devops/benchmarks/Rowles.Text.Benchmarks/Rowles.Text.Benchmarks.csproj",
                  "Frameworks": ["net10.0", "net11.0"],
                  "Capabilities": ["Groups"],
                  "IncludeInAll": true,
                  "IncludeWithExplicit": true
                },
                "compression": {
                  "Project": "src/devops/benchmarks/Rowles.LeanCorpus.Benchmarks.Compression/Rowles.LeanCorpus.Benchmarks.Compression.csproj",
                  "Frameworks": ["net10.0", "net11.0"],
                  "Capabilities": ["Independent"],
                  "IncludeInAll": true,
                  "IncludeWithExplicit": true
                }
              }
            }
            """);

        var configuration = root.Load();
        Assert.Equal("src/devops/benchmarks/Rowles.LeanCorpus.Benchmarks/Rowles.LeanCorpus.Benchmarks.csproj", configuration.BenchmarkProjects["core"].Project);

        var query = configuration.BenchmarkSuites["query"];
        Assert.Equal(("TermQueryBenchmarks", "Term Query", "core"), (query.Description, query.DisplayName, query.Project));
        Assert.Equal(["term-query"], query.Aliases);
        Assert.Equal(["net10.0", "net11.0"], query.Frameworks);
        Assert.Equal(["wikipedia"], query.Datasets);
        Assert.Equal((false, false, false), (query.ExplicitOnly, query.ControlledCorpusOnly, query.CorpusOnly));
    }

    [Fact]
    public void RejectsCaseInsensitiveDuplicateConfigurationIdsWithSourceLocation()
    {
        using var root = TemporaryConfiguration.Create();
        File.WriteAllText(root.ConfigPath("benchmark-projects.json"), """
            {"schemaVersion":1,"data":{"core":{},"Core":{}}}
            """);

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("benchmark-projects.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("$.data", error.Message, StringComparison.Ordinal);
        Assert.Contains("duplicate property 'Core'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsUnknownBenchmarkProjectReferenceWithSourceLocation()
    {
        using var root = TemporaryConfiguration.Create();
        var suitesPath = root.ConfigPath("benchmark-suites.json");
        var suites = JsonNode.Parse(File.ReadAllText(suitesPath))!;
        suites["suiteMetadata"] = JsonNode.Parse("""
            {"query":{"DisplayName":"Term Query","Project":"missing"}}
            """);
        File.WriteAllText(suitesPath, suites.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("benchmark-suites.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("$.suiteMetadata.query.Project", error.Message, StringComparison.Ordinal);
        Assert.Contains("unknown benchmark project 'missing'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsBenchmarkProjectPathEscape()
    {
        using var root = TemporaryConfiguration.Create();
        var path = root.ConfigPath("benchmark-projects.json");
        var projects = JsonNode.Parse(File.ReadAllText(path))!;
        projects["data"]!["core"]!["Project"] = "../outside.csproj";
        File.WriteAllText(path, projects.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("benchmark-projects.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("$.data.core.Project", error.Message, StringComparison.Ordinal);
        Assert.Contains("relative repository .csproj path", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsUnsupportedBenchmarkFramework()
    {
        using var root = TemporaryConfiguration.Create();
        var path = root.ConfigPath("benchmark-projects.json");
        var projects = JsonNode.Parse(File.ReadAllText(path))!;
        projects["data"]!["core"]!["Frameworks"]![0] = "net9.0";
        File.WriteAllText(path, projects.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("benchmark-projects.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("$.data.core.Frameworks", error.Message, StringComparison.Ordinal);
        Assert.Contains("unsupported benchmark framework", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsUnsupportedMtpRunnerCapability()
    {
        using var root = TemporaryConfiguration.Create();
        var path = root.ConfigPath("test-suites.json");
        var suites = JsonNode.Parse(File.ReadAllText(path))!;
        suites["data"]!["core"]!["Capabilities"]![1] = "HangDunp";
        File.WriteAllText(path, suites.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("test-suites.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("$.data.core.Capabilities", error.Message, StringComparison.Ordinal);
        Assert.Contains("unknown or duplicate capability", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsDuplicateSuiteAlias()
    {
        using var root = TemporaryConfiguration.Create();
        var path = root.ConfigPath("benchmark-suites.json");
        var suites = JsonNode.Parse(File.ReadAllText(path))!;
        suites["suiteMetadata"] = JsonNode.Parse("""
            {
              "query":{"DisplayName":"Term Query","Project":"core","Aliases":["shared"]},
              "hybrid":{"DisplayName":"Hybrid","Project":"core","Aliases":["shared"]}
            }
            """);
        File.WriteAllText(path, suites.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("benchmark-suites.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("$.suiteMetadata.query.Aliases[0]", error.Message, StringComparison.Ordinal);
        Assert.Contains("duplicate benchmark suite alias 'shared'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"ExplicitOnly":true,"IncludeInAll":true}""", "IncludeInAll", "explicit-only suite cannot be included")]
    [InlineData("""{"ExplicitOnly":true,"IncludeWithExplicit":false}""", "IncludeWithExplicit", "explicit-only suite must be included")]
    [InlineData("""{"IncludeInAll":false,"IncludeWithExplicit":true}""", "ExplicitOnly", "must be marked explicit-only")]
    public void RejectsContradictoryExplicitOnlyPolicy(string policy, string property, string reason)
    {
        using var root = TemporaryConfiguration.Create();
        var path = root.ConfigPath("benchmark-suites.json");
        var suites = JsonNode.Parse(File.ReadAllText(path))!;
        suites["suiteMetadata"] = JsonNode.Parse($"{{\"query\":{policy}}}");
        File.WriteAllText(path, suites.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("benchmark-suites.json", error.Message, StringComparison.Ordinal);
        Assert.Contains($"$.suiteMetadata.query.{property}", error.Message, StringComparison.Ordinal);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsUnknownBenchmarkGroupProjectWithSourceLocation()
    {
        using var root = TemporaryConfiguration.Create();
        var path = root.ConfigPath("benchmark-groups.json");
        var groups = JsonNode.Parse(File.ReadAllText(path))!;
        groups["data"]!["Parser"]!["Project"] = "missing";
        File.WriteAllText(path, groups.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("benchmark-groups.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("$.data.Parser.Project", error.Message, StringComparison.Ordinal);
        Assert.Contains("unknown benchmark project 'missing'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsObsoleteSuiteRegistration()
    {
        using var root = TemporaryConfiguration.Create();
        var path = root.ConfigPath("benchmark-suites.json");
        var suites = JsonNode.Parse(File.ReadAllText(path))!;
        suites["suiteMetadata"] = JsonNode.Parse("""
            {"removed-suite":{"DisplayName":"Removed","Project":"core"}}
            """);
        File.WriteAllText(path, suites.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => root.Load());

        Assert.Contains("benchmark-suites.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("$.suiteMetadata.removed-suite", error.Message, StringComparison.Ordinal);
        Assert.Contains("unknown benchmark suite 'removed-suite'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidatesCodeAreaTargetsAgainstTheDeclaredTestAreaTaxonomy()
    {
        using var root = TemporaryConfiguration.Create();
        var suitesPath = root.ConfigPath("test-suites.json");
        var suites = JsonNode.Parse(File.ReadAllText(suitesPath))!;
        suites["areas"]!.AsArray().Add("CustomArea");
        File.WriteAllText(suitesPath, suites.ToJsonString());

        var codeAreasPath = root.ConfigPath("code-areas.json");
        var codeAreas = JsonNode.Parse(File.ReadAllText(codeAreasPath))!;
        codeAreas["data"]!["store"]!["Targets"]![0] = "core:CustomArea";
        File.WriteAllText(codeAreasPath, codeAreas.ToJsonString());

        var configuration = root.Load();

        Assert.Contains("core", configuration.TestSuites.Keys);

        codeAreas["data"]!["store"]!["Targets"]![0] = "core:UndeclaredArea";
        File.WriteAllText(codeAreasPath, codeAreas.ToJsonString());
        var error = Assert.Throws<InvalidDataException>(() => root.Load());
        Assert.Contains("code-areas.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("UndeclaredArea", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesAllSuitesByConfiguredOrderBeforeDeterministicFallback()
    {
        using var root = TemporaryConfiguration.Create();
        var suitesPath = root.ConfigPath("test-suites.json");
        var suites = JsonNode.Parse(File.ReadAllText(suitesPath))!;
        suites["data"]!["core"]!["Order"] = 40;
        suites["data"]!["text"]!["Order"] = 10;
        suites["data"]!["architecture"]!["Order"] = 20;
        File.WriteAllText(suitesPath, suites.ToJsonString());

        var configuration = root.Load();
        var resolver = new Rowles.LeanCorpus.DevOps.Testing.TestTargetResolver(configuration.TestSuites);

        var ordered = resolver.GetOrderedSuiteKeys(includeExplicitOnly: false);
        // The last two have no order of their own.
        Assert.Equal(["text", "architecture", "sourcegen", "analysers", "core", "hosting", "server-abstractions", "abi", "server-core",
            "server-integration", "aot", "dataforge", "server-orchard"], ordered);
    }

    [Fact]
    public void RejectsDuplicateTestAreasAndSuiteOrders()
    {
        using var root = TemporaryConfiguration.Create();
        var suitesPath = root.ConfigPath("test-suites.json");
        var suites = JsonNode.Parse(File.ReadAllText(suitesPath))!;
        suites["areas"]!.AsArray().Add("Search");
        File.WriteAllText(suitesPath, suites.ToJsonString());

        var areaError = Assert.Throws<InvalidDataException>(() => root.Load());
        Assert.Contains("duplicate test area 'Search'", areaError.Message, StringComparison.Ordinal);

        root.Restore();
        suites = JsonNode.Parse(File.ReadAllText(suitesPath))!;
        suites["data"]!["core"]!["Order"] = 10;
        suites["data"]!["text"]!["Order"] = 10;
        File.WriteAllText(suitesPath, suites.ToJsonString());

        var orderError = Assert.Throws<InvalidDataException>(() => root.Load());
        Assert.Contains("suite order '10' is already assigned", orderError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadsQualificationEligibilityFromSuiteMetadata()
    {
        var checkout = RepositoryPaths.Resolve(explicitRepositoryPath: null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        var configuration = new ConfigurationLoader(checkout.RepositoryRoot).Load();

        Assert.True(configuration.TestSuites["dataforge"].DataForgeQualification);
        Assert.True(configuration.TestSuites["architecture"].DataForgeQualification);
        Assert.True(configuration.TestSuites["server-integration"].DataForgeQualification);
        Assert.False(configuration.TestSuites["docs-site"].DataForgeQualification);
    }

    [Fact]
    public void LoadsVersionedRequiredDataForgeProfileIdsAndVersions()
    {
        var checkout = RepositoryPaths.Resolve(explicitRepositoryPath: null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        var configuration = new ConfigurationLoader(checkout.RepositoryRoot).Load();

        Assert.Equal(new[]
        {
            new DataForgeProfileRequirement("leancorpus-hybrid", 1),
            new DataForgeProfileRequirement("leancorpus-search", 1),
            new DataForgeProfileRequirement("leancorpus-vector", 1),
            new DataForgeProfileRequirement("rowles-text-multilingual", 1)
        }, configuration.RequiredDataForgeSyntheticProfiles);
    }

    [Fact]
    public void RejectsMalformedDataForgeProfilePolicyAndNonPositiveVersions()
    {
        using var root = TemporaryConfiguration.Create();
        var path = root.ConfigPath("dataforge-qualification.json");
        var document = JsonNode.Parse(File.ReadAllText(path))!;
        document["schemaVersion"] = 99;
        File.WriteAllText(path, document.ToJsonString());

        var versionError = Assert.Throws<InvalidDataException>(() => root.Load());
        Assert.Contains("unsupported version 99", versionError.Message, StringComparison.Ordinal);

        root.Restore();
        document = JsonNode.Parse(File.ReadAllText(path))!;
        document["data"]!["requiredSyntheticProfiles"]!["leancorpus-search"] = 0;
        File.WriteAllText(path, document.ToJsonString());

        var profileError = Assert.Throws<InvalidDataException>(() => root.Load());
        Assert.Contains("profile version must be positive", profileError.Message, StringComparison.Ordinal);
    }

    private sealed class TemporaryConfiguration : IDisposable
    {
        private readonly string _sourceRoot;

        internal TemporaryConfiguration(string path, string sourceRoot)
        {
            Path = path;
            _sourceRoot = sourceRoot;
        }

        public string Path { get; }

        public string ConfigPath(string fileName) => System.IO.Path.Combine(Path, ".config", "devops", fileName);

        public static TemporaryConfiguration Create()
        {
            var checkout = RepositoryPaths.Resolve(explicitRepositoryPath: null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
            var path = RepositoryTemporaryStorage.NewPath("devops-tests", "DevOps config ");
            Directory.CreateDirectory(System.IO.Path.Combine(path, ".config", "devops"));
            var sourceRoot = System.IO.Path.Combine(checkout.RepositoryRoot, ".config", "devops");
            foreach (var source in Directory.EnumerateFiles(sourceRoot, "*.json"))
            {
                File.Copy(source, System.IO.Path.Combine(path, ".config", "devops", System.IO.Path.GetFileName(source)));
            }
            CopyAuditReferences(checkout.RepositoryRoot, path);

            return new TemporaryConfiguration(path, sourceRoot);
        }

        private static void CopyAuditReferences(string sourceRepositoryRoot, string destinationRepositoryRoot)
        {
            var auditPath = System.IO.Path.Combine(sourceRepositoryRoot, ".config", "devops", "benchmark-correctness-audit.json");
            using var audit = JsonDocument.Parse(File.ReadAllBytes(auditPath));
            foreach (var gate in audit.RootElement.GetProperty("gates").EnumerateArray())
            {
                foreach (var propertyName in new[] { "sourceFile", "fixturePath" })
                {
                    var relativePath = gate.GetProperty(propertyName).GetString()!;
                    var sourcePath = System.IO.Path.Combine(sourceRepositoryRoot, relativePath);
                    var destinationPath = System.IO.Path.Combine(destinationRepositoryRoot, relativePath);
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destinationPath)!);
                    File.Copy(sourcePath, destinationPath, overwrite: true);
                }
            }
        }

        public ConfigurationLoader Loader() => new(Path, _ => true);

        public DevOpsConfiguration Load() => Loader().Load();

        public void Restore()
        {
            foreach (var source in Directory.EnumerateFiles(_sourceRoot, "*.json"))
            {
                File.Copy(source, System.IO.Path.Combine(Path, ".config", "devops", System.IO.Path.GetFileName(source)), overwrite: true);
            }
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
