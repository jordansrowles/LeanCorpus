using System.Text.Json;
using System.Text.RegularExpressions;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Documentation;
using Rowles.LeanCorpus.DevOps.Repository;

namespace Rowles.LeanCorpus.DevOps.Tests.Documentation;

public sealed class RepositoryDocumentationImporterTests
{
    [Fact]
    public void ImportsCanonicalDocumentsAndRewritesLinksAgainstTheStagedTree()
    {
        using var directory = new TemporaryDirectory();
        var repositoryRoot = directory.Path;
        var docsRoot = Path.Combine(repositoryRoot, "docs", "content");
        var stagedContent = Path.Combine(repositoryRoot, "artifacts", "docs", "content");
        Directory.CreateDirectory(Path.Combine(docsRoot, "guides"));
        Directory.CreateDirectory(Path.Combine(repositoryRoot, "src", "devops"));
        Directory.CreateDirectory(Path.Combine(repositoryRoot, "changelog", "engine"));
        Directory.CreateDirectory(Path.Combine(stagedContent, "guides"));

        File.WriteAllText(Path.Combine(repositoryRoot, "README.md"), """
            # Repository

            [Guide](docs/content/guides/start.md)
            [Guide with query](docs/content/guides/quick%20start.md?view=full#heading)
            [DevOps](src/devops/README.md)
            [Contributing](CONTRIBUTING.md)
            [History](changelog/engine/unreleased.md)
            """ + Environment.NewLine);
        File.WriteAllText(Path.Combine(repositoryRoot, "CONTRIBUTING.md"), "# Contributing");
        File.WriteAllText(Path.Combine(repositoryRoot, "src", "devops", "README.md"), "# DevOps");
        File.WriteAllText(Path.Combine(repositoryRoot, "changelog", "engine", "unreleased.md"), "# Unreleased");
        File.WriteAllText(Path.Combine(docsRoot, "guides", "start.md"), """
            # Start

            [Repository](../../../README.md)
            """ + Environment.NewLine);
        File.WriteAllText(Path.Combine(docsRoot, "guides", "quick start.md"), "# Quick start");
        File.Copy(Path.Combine(docsRoot, "guides", "start.md"), Path.Combine(stagedContent, "guides", "start.md"));
        File.Copy(Path.Combine(docsRoot, "guides", "quick start.md"), Path.Combine(stagedContent, "guides", "quick start.md"));

        var manifestPath = Path.Combine(repositoryRoot, "docs", "site-config", "imports.json");
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            imports = new[]
            {
                new { source = "README.md", destination = "generated/repository-overview.md" },
                new { source = "CONTRIBUTING.md", destination = "generated/contributors/contributing.md" },
                new { source = "src/devops/README.md", destination = "generated/contributors/devops-projects.md" }
            }
        }));

        const string commit = "0123456789abcdef0123456789abcdef01234567";
        var importer = new RepositoryDocumentationImporter();

        var importedCount = importer.Import(repositoryRoot, stagedContent, docsRoot, manifestPath, commit);

        Assert.Equal(3, importedCount);
        var importedOverview = File.ReadAllText(Path.Combine(stagedContent, "generated", "repository-overview.md"));
        Assert.Contains("generated from [README.md](https://github.com/jordansrowles/LeanCorpus/blob/" + commit + "/README.md)", importedOverview, StringComparison.Ordinal);
        Assert.Contains("[Guide](../guides/start.md)", importedOverview, StringComparison.Ordinal);
        Assert.Contains("[Guide with query](../guides/quick%20start.md?view=full#heading)", importedOverview, StringComparison.Ordinal);
        Assert.Contains("[DevOps](contributors/devops-projects.md)", importedOverview, StringComparison.Ordinal);
        Assert.Contains("[Contributing](contributors/contributing.md)", importedOverview, StringComparison.Ordinal);
        Assert.Contains("[History](https://github.com/jordansrowles/LeanCorpus/blob/" + commit + "/changelog/engine/unreleased.md)", importedOverview, StringComparison.Ordinal);
        Assert.EndsWith(Environment.NewLine + Environment.NewLine, importedOverview, StringComparison.Ordinal);

        var stagedGuide = File.ReadAllText(Path.Combine(stagedContent, "guides", "start.md"));
        Assert.Contains("[Repository](../generated/repository-overview.md)", stagedGuide, StringComparison.Ordinal);
        Assert.EndsWith(Environment.NewLine + Environment.NewLine, stagedGuide, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsAuthoredDestinationCollisionBeforeWritingAnyImports()
    {
        using var directory = new TemporaryDirectory();
        var repositoryRoot = directory.Path;
        var docsRoot = Path.Combine(repositoryRoot, "docs", "content");
        var stagedContent = Path.Combine(repositoryRoot, "artifacts", "docs", "content");
        Directory.CreateDirectory(docsRoot);
        Directory.CreateDirectory(stagedContent);
        File.WriteAllText(Path.Combine(repositoryRoot, "README.md"), "# Repository");
        File.WriteAllText(Path.Combine(repositoryRoot, "CONTRIBUTING.md"), "# Contributing");
        var collisionPath = Path.Combine(stagedContent, "generated", "authored.md");
        Directory.CreateDirectory(Path.GetDirectoryName(collisionPath)!);
        File.WriteAllText(collisionPath, "authored content");

        var manifestPath = Path.Combine(repositoryRoot, "imports.json");
        File.WriteAllText(manifestPath, """
            {
              "schemaVersion": 1,
              "imports": [
                { "source": "README.md", "destination": "generated/first.md" },
                { "source": "CONTRIBUTING.md", "destination": "generated/authored.md" }
              ]
            }
            """);

        var importer = new RepositoryDocumentationImporter();

        Assert.Throws<InvalidDataException>(() => importer.Import(repositoryRoot, stagedContent, docsRoot, manifestPath,
            "0123456789abcdef0123456789abcdef01234567"));

        Assert.False(File.Exists(Path.Combine(stagedContent, "generated", "first.md")));
        Assert.Equal("authored content", File.ReadAllText(collisionPath));
    }

    [Fact]
    public void RejectsDestinationTraversalBeforeWritingAnyImports()
    {
        using var directory = new TemporaryDirectory();
        var repositoryRoot = directory.Path;
        var docsRoot = Path.Combine(repositoryRoot, "docs", "content");
        var stagedContent = Path.Combine(repositoryRoot, "artifacts", "docs", "content");
        Directory.CreateDirectory(docsRoot);
        Directory.CreateDirectory(stagedContent);
        File.WriteAllText(Path.Combine(repositoryRoot, "README.md"), "# Repository");
        var manifestPath = Path.Combine(repositoryRoot, "imports.json");
        File.WriteAllText(manifestPath, """
            {
              "schemaVersion": 1,
              "imports": [
                { "source": "README.md", "destination": "../outside.md" }
              ]
            }
            """);

        var importer = new RepositoryDocumentationImporter();

        Assert.Throws<InvalidDataException>(() => importer.Import(repositoryRoot, stagedContent, docsRoot, manifestPath,
            "0123456789abcdef0123456789abcdef01234567"));

        Assert.Empty(Directory.GetFiles(repositoryRoot, "outside.md", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(stagedContent, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void RejectsDuplicateManifestPropertiesBeforeWritingImports()
    {
        using var directory = new TemporaryDirectory();
        var repositoryRoot = directory.Path;
        var docsRoot = Path.Combine(repositoryRoot, "docs", "content");
        var stagedContent = Path.Combine(repositoryRoot, "artifacts", "docs", "content");
        Directory.CreateDirectory(docsRoot);
        Directory.CreateDirectory(stagedContent);
        File.WriteAllText(Path.Combine(repositoryRoot, "README.md"), "# Repository");
        var manifestPath = Path.Combine(repositoryRoot, "imports.json");
        File.WriteAllText(manifestPath, """
            {
              "schemaVersion": 1,
              "schemaVersion": 1,
              "imports": [
                { "source": "README.md", "destination": "generated/repository.md" }
              ]
            }
            """);

        var importer = new RepositoryDocumentationImporter();

        Assert.Throws<InvalidDataException>(() => importer.Import(repositoryRoot, stagedContent, docsRoot, manifestPath,
            "0123456789abcdef0123456789abcdef01234567"));

        Assert.False(File.Exists(Path.Combine(stagedContent, "generated", "repository.md")));
    }

    [Fact]
    public void GeneratesIndependentChangelogNavigationWithUnreleasedFirst()
    {
        using var directory = new TemporaryDirectory();
        var root = Path.Combine(directory.Path, "changelog");
        foreach (var stream in new[] { "engine", "text", "server", "devops" })
            Directory.CreateDirectory(Path.Combine(root, stream));
        File.WriteAllText(Path.Combine(root, "engine", "1.9.0.md"), "# Core 1.9.0");
        File.WriteAllText(Path.Combine(root, "engine", "2.0.0.md"), "# Core 2.0.0");
        File.WriteAllText(Path.Combine(root, "engine", "unreleased.md"), "# Next release");
        File.WriteAllText(Path.Combine(root, "text", "unreleased.md"), "# Text next");
        File.WriteAllText(Path.Combine(root, "server", "unreleased.md"), "# Server next");
        File.WriteAllText(Path.Combine(root, "devops", "unreleased.md"), "# DevOps next");

        foreach (var stream in new[] { "text", "server", "devops" })
            File.WriteAllText(Path.Combine(root, stream, "1.0.0.md"), $"# First {stream}");

        new DocumentationSectionCatalogWriter().Generate(root, "Changelog", "Versioned project release notes.", groupByReleaseStream: true);

        var index = File.ReadAllText(Path.Combine(root, "index.md"));
        Assert.True(index.IndexOf("## LeanCorpus\n", StringComparison.Ordinal) < index.IndexOf("## Rowles.Text", StringComparison.Ordinal));
        Assert.True(index.IndexOf("## Rowles.Text", StringComparison.Ordinal) < index.IndexOf("## Community Server", StringComparison.Ordinal));
        Assert.True(index.IndexOf("## Community Server", StringComparison.Ordinal) < index.IndexOf("## LeanCorpus DevOps", StringComparison.Ordinal));
        Assert.True(index.IndexOf("[Next release](engine/unreleased.md)", StringComparison.Ordinal) < index.IndexOf("[Core 2.0.0](engine/2.0.0.md)", StringComparison.Ordinal));

        var toc = File.ReadAllText(Path.Combine(root, "toc.yml"));
        Assert.Contains("name: 'LeanCorpus DevOps'", toc, StringComparison.Ordinal);
        Assert.Contains("href: 'devops/unreleased.md'", toc, StringComparison.Ordinal);
        foreach (var stream in new[] { "engine", "text", "server", "devops" })
        {
            string released = stream == "engine" ? "engine/2.0.0.md" : $"{stream}/1.0.0.md";
            foreach (var page in new[] { index, toc })
            {
                int unreleased = page.IndexOf($"{stream}/unreleased.md", StringComparison.Ordinal);
                Assert.InRange(unreleased, 0, page.IndexOf(released, StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public void StagesCanonicalContentAndAddsRevisionPinnedContributionLinks()
    {
        using var directory = new TemporaryDirectory();
        var repositoryRoot = directory.Path;
        var docsRoot = Path.Combine(repositoryRoot, "docs", "content");
        var stagedContent = Path.Combine(repositoryRoot, "artifacts", "docs", "content");
        Directory.CreateDirectory(docsRoot);
        File.WriteAllText(Path.Combine(repositoryRoot, "README.md"), "# Repository");
        var authoredPath = Path.Combine(docsRoot, "start.md");
        const string authoredContent = "# Start\n";
        File.WriteAllText(authoredPath, authoredContent);
        var manifestPath = Path.Combine(repositoryRoot, "docs", "site-config", "imports.json");
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        File.WriteAllText(manifestPath, """
            {
              "schemaVersion": 1,
              "imports": [
                { "source": "README.md", "destination": "generated/repository.md" }
              ]
            }
            """);

        var stager = new DocumentationContentStager();
        stager.CopyCanonicalContent(docsRoot, stagedContent);
        new RepositoryDocumentationImporter().Import(repositoryRoot, stagedContent, docsRoot, manifestPath,
            "0123456789abcdef0123456789abcdef01234567");
        stager.SetContributionMetadata(repositoryRoot, stagedContent, manifestPath,
            "0123456789abcdef0123456789abcdef01234567");

        var stagedAuthored = File.ReadAllText(Path.Combine(stagedContent, "start.md"));
        Assert.Contains("docurl: 'https://github.com/jordansrowles/LeanCorpus/blob/0123456789abcdef0123456789abcdef01234567/docs/content/start.md'", stagedAuthored, StringComparison.Ordinal);
        Assert.Equal(authoredContent, File.ReadAllText(authoredPath));
        Assert.Contains("docurl: 'https://github.com/jordansrowles/LeanCorpus/blob/0123456789abcdef0123456789abcdef01234567/README.md'",
            File.ReadAllText(Path.Combine(stagedContent, "generated", "repository.md")), StringComparison.Ordinal);
    }

    [Fact]
    public void CopyCanonicalContentOmitsMaintainerOnlyDocumentsAndStaleStagedFiles()
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "docs", "content");
        var staged = Path.Combine(directory.Path, "artifacts", "docs", "content");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(staged);
        File.WriteAllText(Path.Combine(staged, "stale.md"), "# Stale");
        WriteSource("index.md", "# Public home");
        WriteSource("contributors/documentation.md", "# Public contributor guide");
        WriteSource("articles/ADRs/_template.md", "# ADR template");
        WriteSource("contributors/devops/lab-implementation-spec.md", "# Internal specification");
        WriteSource("contributors/devops/migration-ledger.md", "# Internal migration ledger");
        WriteSource("contributors/devops/migration-ledger.json", "{}");
        WriteSource("contributors/devops/publish-compatibility.md", "# Internal publish notes");
        WriteSource("server/evidence/orchard-core-search-provider.md", "# Historical evidence");
        WriteSource("server/evidence/orchard-core-search-provider-runs.json", "{}");

        new DocumentationContentStager().CopyCanonicalContent(source, staged);

        Assert.True(File.Exists(Path.Combine(staged, "index.md")));
        Assert.True(File.Exists(Path.Combine(staged, "contributors", "documentation.md")));
        Assert.False(File.Exists(Path.Combine(staged, "stale.md")));
        Assert.False(File.Exists(Path.Combine(staged, "articles", "ADRs", "_template.md")));
        Assert.False(Directory.Exists(Path.Combine(staged, "contributors", "devops")));
        Assert.False(Directory.Exists(Path.Combine(staged, "server", "evidence")));
        Assert.True(File.Exists(Path.Combine(source, "articles", "ADRs", "_template.md")));
        Assert.True(File.Exists(Path.Combine(source, "contributors", "devops", "migration-ledger.md")));

        var site = Path.Combine(directory.Path, "artifacts", "docs", "site");
        Directory.CreateDirectory(site);
        DocumentationPublicationPolicy.ValidateOutput(staged, site);
        var leakedTemplate = Path.Combine(site, "articles", "ADRs", "_template.html");
        Directory.CreateDirectory(Path.GetDirectoryName(leakedTemplate)!);
        File.WriteAllText(leakedTemplate, "<html></html>");
        var exception = Assert.Throws<InvalidDataException>(() => DocumentationPublicationPolicy.ValidateOutput(staged, site));
        Assert.Contains("Maintainer-only documentation was included in public output", exception.Message, StringComparison.Ordinal);

        void WriteSource(string relativePath, string content)
        {
            var path = Path.Combine(source, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
    }

    [Fact]
    public void CopiesOnlyPublishedChangelogMarkdownAndKeepsOtherStagedFiles()
    {
        using var directory = new TemporaryDirectory();
        var repositoryRoot = directory.Path;
        var source = Path.Combine(repositoryRoot, "changelog");
        var content = Path.Combine(repositoryRoot, "artifacts", "docs", "content");
        var staged = Path.Combine(content, "changelog");
        Directory.CreateDirectory(Path.Combine(source, "engine"));
        Directory.CreateDirectory(staged);
        File.WriteAllText(Path.Combine(source, "engine", "unreleased.md"), "# Unreleased");
        File.WriteAllText(Path.Combine(source, "engine", "_template.md"), "# Template");
        File.WriteAllText(Path.Combine(source, "_vnext.md"), "# Next");
        File.WriteAllText(Path.Combine(source, "notes.json"), "{}");
        File.WriteAllText(Path.Combine(source, "engine", "notes.txt"), "notes");
        File.WriteAllText(Path.Combine(staged, "index.md"), "# Authored collision");
        File.WriteAllText(Path.Combine(staged, "stale.md"), "# Stale");

        new DocumentationContentStager().CopyChangelog(repositoryRoot, content);

        Assert.True(File.Exists(Path.Combine(staged, "index.md")));
        Assert.True(File.Exists(Path.Combine(staged, "engine", "unreleased.md")));
        Assert.False(File.Exists(Path.Combine(staged, "engine", "_template.md")));
        Assert.False(File.Exists(Path.Combine(staged, "_vnext.md")));
        Assert.False(File.Exists(Path.Combine(staged, "stale.md")));
        Assert.Equal(["engine/unreleased.md", "index.md"], Directory.GetFiles(staged, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(staged, file).Replace('\\', '/')).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void CopiesNestedLanguagePackChangelogsWithTheirRelativePaths()
    {
        using var directory = new TemporaryDirectory();
        var repositoryRoot = directory.Path;
        var pack = Path.Combine(repositoryRoot, "changelog", "text", "langs", "ja");
        var content = Path.Combine(repositoryRoot, "artifacts", "docs", "content");
        var staged = Path.Combine(content, "changelog", "text", "langs", "ja");
        Directory.CreateDirectory(pack);
        Directory.CreateDirectory(staged);
        File.WriteAllText(Path.Combine(pack, "1.0.0 - 2026-12-04.md"), "# LeanCorpus.Japanese 1.0.0");
        File.WriteAllText(Path.Combine(pack, "_template.md"), "# Template");
        File.WriteAllText(Path.Combine(staged, "0.9.0 - 2026-11-01.md"), "# Stale pack page");

        new DocumentationContentStager().CopyChangelog(repositoryRoot, content);

        Assert.True(File.Exists(Path.Combine(staged, "1.0.0 - 2026-12-04.md")));
        Assert.False(File.Exists(Path.Combine(staged, "_template.md")));
        Assert.False(File.Exists(Path.Combine(staged, "0.9.0 - 2026-11-01.md")));
    }

    [Fact]
    public void GeneratesAdrGraphIndexAndStagedRelationshipLinksWithoutEditingSources()
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "source");
        var staged = Path.Combine(directory.Path, "staged");
        Directory.CreateDirectory(Path.Combine(source, "Server"));
        Directory.CreateDirectory(Path.Combine(staged, "Server"));
        var priorSource = Path.Combine(source, "ADR001-prior.md");
        var currentSource = Path.Combine(source, "ADR002-current.md");
        var serverSource = Path.Combine(source, "Server", "ADR-S001-server.md");
        var priorContent = Adr("ADR001", "Prior decision", "2020-01-01", "Superseded", "1.0.0",
            "superseded-by: [ADR002]", "last-updated: 2020-02-01",
            "| 2020-02-01 | Superseded | Replaced by the current decision | [PR 2](https://github.com/example/2) |");
        var currentContent = Adr("ADR002", "Current decision", "2021-01-01", "Accepted", "2.0.0",
            "supersedes: [ADR001]", null, null);
        var serverContent = Adr("ADR-S001", "Server decision", "2022-01-01", "Accepted", "2.1.0",
            "extends: [ADR002]\nrelates-to: [ADR001]", null, null);
        File.WriteAllText(priorSource, priorContent);
        File.WriteAllText(currentSource, currentContent);
        File.WriteAllText(serverSource, serverContent);
        File.Copy(priorSource, Path.Combine(staged, Path.GetFileName(priorSource)));
        File.Copy(currentSource, Path.Combine(staged, Path.GetFileName(currentSource)));
        File.Copy(serverSource, Path.Combine(staged, "Server", Path.GetFileName(serverSource)));
        var outputPath = Path.Combine(staged, "index.md");

        var count = new AdrIndexGenerator().Generate(source, outputPath, staged);

        Assert.Equal(3, count);
        var index = File.ReadAllText(outputPath);
        Assert.Contains("<a href=\"ADR002-current.md\">ADR002</a>", index, StringComparison.Ordinal);
        Assert.Contains("Community Server decisions", index, StringComparison.Ordinal);
        Assert.Contains("href: Server/ADR-S001-server.md", File.ReadAllText(Path.Combine(staged, "toc.yml")), StringComparison.Ordinal);
        var stagedPrior = File.ReadAllText(Path.Combine(staged, "ADR001-prior.md"));
        Assert.Contains("## Relationships", stagedPrior, StringComparison.Ordinal);
        Assert.Contains("- **Superseded by:** <a href=\"ADR002-current.md\">ADR002</a>", stagedPrior, StringComparison.Ordinal);
        Assert.DoesNotContain("## Relationships", priorContent, StringComparison.Ordinal);
        Assert.Equal(priorContent, File.ReadAllText(priorSource));

        var repeatedCount = new AdrIndexGenerator().Generate(source, outputPath, staged);
        Assert.Equal(3, repeatedCount);
        Assert.Single(Regex.Matches(File.ReadAllText(Path.Combine(staged, "ADR001-prior.md")), "(?m)^## Relationships\\r?$", RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout).Cast<Match>());

        // The decision of the server names both others, and each shows its own side.
        var stagedServer = File.ReadAllText(Path.Combine(staged, "Server", "ADR-S001-server.md"));
        Assert.Contains("- **Extends:** <a href=\"../ADR002-current.md\">ADR002</a>", stagedServer, StringComparison.Ordinal);
        Assert.Contains("- **Relates to:** <a href=\"../ADR001-prior.md\">ADR001</a>", stagedServer, StringComparison.Ordinal);
        Assert.Contains("- **Relates to:** <a href=\"Server/ADR-S001-server.md\">ADR-S001</a>", stagedPrior, StringComparison.Ordinal);
        Assert.Contains("- **Supersedes:** <a href=\"ADR001-prior.md\">ADR001</a>", File.ReadAllText(Path.Combine(staged, "ADR002-current.md")), StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratesEmptyBenchmarkOverviewAndKeepsPinnedRuntimeAssets()
    {
        using var directory = new TemporaryDirectory();
        var runs = Path.Combine(directory.Path, "runs");
        var output = Path.Combine(directory.Path, "content", "benchmarks");
        var chartDirectory = Path.Combine(directory.Path, "diagrams", "node_modules", "chart.js", "dist");
        var chartScript = Path.Combine(directory.Path, "benchmark-charts.js");
        Directory.CreateDirectory(runs);
        Directory.CreateDirectory(chartDirectory);
        File.WriteAllText(Path.Combine(chartDirectory, "chart.umd.js"), "window.Chart = {}; ");
        File.WriteAllText(chartScript, "window.benchmarkCharts = true;" + Environment.NewLine);

        var result = new BenchmarkDocumentationGenerator().Generate(runs, output,
            Path.Combine(chartDirectory, "chart.umd.js"), chartScript, LoadConfiguration(), skipRunScan: true);

        Assert.Equal(0, result.PageCount);
        var overview = File.ReadAllText(Path.Combine(output, "overview.md"));
        Assert.Contains("No qualified benchmark results are published for this build", overview, StringComparison.Ordinal);
        Assert.Contains("[Performance](../performance.md)", overview, StringComparison.Ordinal);
        Assert.Contains("[Benchmarking guide](../tips/03-benchmarking.md)", overview, StringComparison.Ordinal);
        Assert.DoesNotContain("items:", File.ReadAllText(Path.Combine(output, "toc.yml")), StringComparison.Ordinal);
        Assert.Equal("window.Chart = {}; ", File.ReadAllText(Path.Combine(output, "chart.umd.js")));
        Assert.Equal("window.benchmarkCharts = true;" + Environment.NewLine + Environment.NewLine,
            File.ReadAllText(Path.Combine(output, "benchmark-charts.js")));
    }

    [Fact]
    public void CopiesTheQualificationAuditNextToAnEmptyBenchmarkOverview()
    {
        using var directory = new TemporaryDirectory();
        var runs = Path.Combine(directory.Path, "runs");
        var output = Path.Combine(directory.Path, "content", "benchmarks");
        var chartDirectory = Path.Combine(directory.Path, "diagrams", "node_modules", "chart.js", "dist");
        var chartScript = Path.Combine(directory.Path, "benchmark-charts.js");
        var auditPath = Path.Combine(directory.Path, "source", "qualification-audit.md");
        Directory.CreateDirectory(runs);
        Directory.CreateDirectory(chartDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(auditPath)!);
        File.WriteAllText(Path.Combine(chartDirectory, "chart.umd.js"), "chart-bundle");
        File.WriteAllText(chartScript, "chart-runtime");
        File.WriteAllText(auditPath, "# 4.0 benchmark qualification audit\n\nPinned evidence.\n");

        new BenchmarkDocumentationGenerator().Generate(runs, output,
            Path.Combine(chartDirectory, "chart.umd.js"), chartScript, LoadConfiguration(),
            skipRunScan: true, canonicalQualificationAuditPath: auditPath);

        Assert.Equal(File.ReadAllText(auditPath), File.ReadAllText(Path.Combine(output, "qualification-audit.md")));
        Assert.Contains("No qualified benchmark results are published for this build",
            File.ReadAllText(Path.Combine(output, "overview.md")), StringComparison.Ordinal);
        Assert.Contains("[4.0 benchmark qualification audit](qualification-audit.md)",
            File.ReadAllText(Path.Combine(output, "overview.md")), StringComparison.Ordinal);
        Assert.Contains("qualification-audit.md", File.ReadAllText(Path.Combine(output, "toc.yml")), StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratesCoreBenchmarkPageFromTheNewestSuccessfulRetainedRun()
    {
        using var directory = new TemporaryDirectory();
        var runs = Path.Combine(directory.Path, "runs");
        var run = Path.Combine(runs, "run-1");
        var output = Path.Combine(directory.Path, "content", "benchmarks");
        var chartDirectory = Path.Combine(directory.Path, "diagrams", "node_modules", "chart.js", "dist");
        var chartScript = Path.Combine(directory.Path, "benchmark-charts.js");
        foreach (var suiteId in new[] { "query", "analysis", "legacy-unmapped" })
        {
            var suiteResults = Path.Combine(run, "core", suiteId, "results");
            Directory.CreateDirectory(suiteResults);
            File.WriteAllText(Path.Combine(suiteResults, "sample-report-github.md"), "Environment details\n\n| Method | Mean |\n| --- | --- |\n| Search | 1 ms |\n");
            File.WriteAllText(Path.Combine(suiteResults, "sample-report-full.json"), "{\"Benchmarks\":[]}");
        }
        Directory.CreateDirectory(chartDirectory);
        File.WriteAllText(Path.Combine(chartDirectory, "chart.umd.js"), "chart-bundle");
        File.WriteAllText(chartScript, "chart-runtime");
        File.WriteAllText(Path.Combine(run, "run.json"), """
            { "status": "Passed", "completedAtUtc": "2026-01-02T03:04:05Z", "machine": "test-host" }
            """);
        File.WriteAllText(Path.Combine(run, "run-report.json"), """
            {
              "comparable": true,
              "qualification": { "identityStatus": "Validated", "state": "Qualified", "eligibleForRatio": true },
              "projects": [ { "project": "core", "status": "Passed", "path": "core" } ]
            }
            """);
        File.WriteAllText(Path.Combine(run, "core", "report.json"), """
            {
              "schemaVersion": 5,
              "totalBenchmarkCount": 1,
              "generatedAtUtc": "2026-08-31T23:00:00Z",
              "commitHash": "0123456789abcdef",
              "dotnetVersion": "10.0.0",
              "provenance": { "machineName": "test-host", "effectiveDocCount": 42 },
              "suites": [
                { "suiteName": "query", "failedBenchmarkCount": 0, "missingBenchmarkCount": 0 },
                { "suiteName": "analysis", "failedBenchmarkCount": 0, "missingBenchmarkCount": 0 },
                { "suiteName": "legacy-unmapped", "failedBenchmarkCount": 0, "missingBenchmarkCount": 0 }
              ]
            }
            """);
        CopyRun("run-0", "Passed", "2026-01-01T03:04:05Z", "aaaaaaaaaaaaaaaa");
        CopyRun("run-8", "Failed", "2026-01-03T03:04:05Z", "bbbbbbbbbbbbbbbb");
        CopyRun("run-9", "Passed", "2025-12-31T03:04:05Z", "cccccccccccccccc");

        var result = new BenchmarkDocumentationGenerator().Generate(runs, output,
            Path.Combine(chartDirectory, "chart.umd.js"), chartScript, LoadConfiguration());

        void CopyRun(string name, string status, string completed, string commit)
        {
            foreach (string file in Directory.GetFiles(run, "*", SearchOption.AllDirectories))
            {
                string copy = Path.Combine(runs, name, Path.GetRelativePath(run, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.WriteAllText(copy, File.ReadAllText(file)
                    .Replace("\"status\": \"Passed\"", $"\"status\": \"{status}\"", StringComparison.Ordinal)
                    .Replace("2026-01-02T03:04:05Z", completed, StringComparison.Ordinal)
                    .Replace("0123456789abcdef", commit, StringComparison.Ordinal));
            }
        }

        Assert.Equal(3, result.PageCount);
        var page = File.ReadAllText(Path.Combine(output, "query.md"));
        Assert.Contains("# Term queries", page, StringComparison.Ordinal);
        Assert.Contains("Commit** ``0123456``", page, StringComparison.Ordinal);
        Assert.Contains("Qualification:** Historical / unqualified", page, StringComparison.Ordinal);
        Assert.Contains("not a 4.0 performance comparison", page, StringComparison.Ordinal);
        Assert.Contains("42 docs", page, StringComparison.Ordinal);
        Assert.Contains("chart-scale-query", page, StringComparison.Ordinal);
        Assert.Equal("{\"Benchmarks\":[]}", File.ReadAllText(Path.Combine(output, "query.json")));
        Assert.Contains("[Term queries](query.md)", File.ReadAllText(Path.Combine(output, "overview.md")), StringComparison.Ordinal);
        Assert.Contains("do not establish 4.0 performance comparisons", File.ReadAllText(Path.Combine(output, "overview.md")), StringComparison.Ordinal);
        Assert.Contains("# Analysis", File.ReadAllText(Path.Combine(output, "analysis.md")), StringComparison.Ordinal);
        Assert.Contains("# legacy-unmapped", File.ReadAllText(Path.Combine(output, "legacy-unmapped.md")), StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratedMultiMachineBenchmarkChartReferencesItsPrefixedJsonFile()
    {
        using var directory = new TemporaryDirectory();
        var runs = Path.Combine(directory.Path, "runs");
        var output = Path.Combine(directory.Path, "content", "benchmarks");
        var chartDirectory = Path.Combine(directory.Path, "diagrams", "node_modules", "chart.js", "dist");
        var repositoryRoot = RepositoryPaths.Resolve(null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory).RepositoryRoot;
        var chartScript = Path.Combine(repositoryRoot, "docs", "site-config", "benchmark-charts.js");
        var auditPath = Path.Combine(directory.Path, "audit.md");
        File.WriteAllText(auditPath, "# Audit\n");
        Directory.CreateDirectory(chartDirectory);
        File.WriteAllText(Path.Combine(chartDirectory, "chart.umd.js"), "chart-bundle");

        AddRun("run-debian", "debian", "aggregation", "2026-01-02T03:04:05Z");
        AddRun("run-windows", "windows", "analysis", "2026-01-03T03:04:05Z");

        var result = new BenchmarkDocumentationGenerator().Generate(runs, output,
            Path.Combine(chartDirectory, "chart.umd.js"), chartScript, LoadConfiguration(), canonicalQualificationAuditPath: auditPath);
        Assert.Equal("# Audit\n", File.ReadAllText(Path.Combine(output, "qualification-audit.md")));

        Assert.Equal(2, result.PageCount);
        var page = File.ReadAllText(Path.Combine(output, "debian-aggregation.md"));
        Assert.Contains("data-json=\"debian-aggregation.json\"", page, StringComparison.Ordinal);
        Assert.Contains("canvas.dataset.json", File.ReadAllText(Path.Combine(output, "benchmark-charts.js")), StringComparison.Ordinal);

        foreach (string name in new[] { "debian-aggregation", "windows-analysis" })
        {
            Assert.Contains($"data-json=\"{name}.json\"", File.ReadAllText(Path.Combine(output, name + ".md")), StringComparison.Ordinal);
            Assert.Equal("{\"Benchmarks\":[]}", File.ReadAllText(Path.Combine(output, name + ".json")));
        }

        void AddRun(string runId, string machine, string suite, string completedAtUtc)
        {
            var run = Path.Combine(runs, runId);
            var results = Path.Combine(run, "core", suite, "results");
            Directory.CreateDirectory(results);
            File.WriteAllText(Path.Combine(results, "sample-report-github.md"),
                "Environment details\n\n| Method | Mean |\n| --- | --- |\n| Search | 1 ms |\n");
            File.WriteAllText(Path.Combine(results, "sample-report-full.json"), "{\"Benchmarks\":[]}");
            File.WriteAllText(Path.Combine(run, "run.json"), $$"""
                { "status": "Passed", "completedAtUtc": "{{completedAtUtc}}", "machine": "{{machine}}" }
                """);
            File.WriteAllText(Path.Combine(run, "run-report.json"), """
                { "projects": [ { "project": "core", "status": "Passed", "path": "core" } ] }
                """);
            File.WriteAllText(Path.Combine(run, "core", "report.json"), $$"""
                {
                  "totalBenchmarkCount": 1,
                  "generatedAtUtc": "{{completedAtUtc}}",
                  "commitHash": "0123456789abcdef",
                  "dotnetVersion": "10.0.0",
                  "provenance": { "machineName": "{{machine}}", "effectiveDocCount": 42 },
                  "suites": [
                    { "suiteName": "{{suite}}", "failedBenchmarkCount": 0, "missingBenchmarkCount": 0 }
                  ]
                }
                """);
        }
    }

    private static string Adr(string id, string title, string date, string status, string version,
        string? relationship, string? lastUpdated, string? extraChange)
    {
        var lines = new List<string>
        {
            "---",
            $"adr: {id}",
            $"title: '{title}'",
            $"date: {date}"
        };
        if (lastUpdated is not null) lines.Add(lastUpdated);
        lines.Add($"status: {status}");
        lines.Add($"version-added: {version}");
        lines.Add("summary: A fixture decision.");
        lines.Add("areas: [Architecture]");
        if (relationship is not null) lines.Add(relationship);
        lines.Add("---");
        lines.Add("## Context");
        lines.Add("Fixture context.");
        lines.Add("## Changes");
        lines.Add(string.Empty);
        lines.Add("| Date | Change | Description | Reference |");
        lines.Add("| --- | --- | --- | --- |");
        lines.Add($"| {date} | Accepted | Initial decision | [PR 1](https://github.com/example/1) |");
        if (extraChange is not null) lines.Add(extraChange);
        lines.Add(string.Empty);
        lines.Add("## Decision");
        lines.Add("Fixture decision.");
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    private static DevOpsConfiguration LoadConfiguration()
    {
        var checkout = RepositoryPaths.Resolve(null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        return new ConfigurationLoader(checkout.RepositoryRoot).Load();
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = RepositoryTemporaryStorage.NewPath("devops-tests", "leancorpus-docs-import-test-");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
