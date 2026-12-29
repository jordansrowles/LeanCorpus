using Rowles.LeanCorpus.DevOps.Documentation;

namespace Rowles.LeanCorpus.DevOps.Tests.Documentation;

public sealed class DocumentationSectionCatalogWriterTests
{
    [Fact]
    public void GeneratesOrderedNestedTocsFromStagedPublicContent()
    {
        using var directory = new TemporaryDirectory();
        var searching = Path.Combine(directory.Path, "searching");
        var examples = Path.Combine(searching, "examples");
        var adrs = Path.Combine(directory.Path, "articles", "ADRs");
        Directory.CreateDirectory(examples);
        Directory.CreateDirectory(adrs);
        File.WriteAllText(Path.Combine(searching, "index.md"), "# Searching\n");
        File.WriteAllText(Path.Combine(searching, "02-query-parser.md"), "# The query parser\n");
        File.WriteAllText(Path.Combine(searching, "01-query-types.md"), "# Query types\n");
        File.WriteAllText(Path.Combine(examples, "index.md"), "# Search examples\n");
        File.WriteAllText(Path.Combine(examples, "01-phrases.md"), "# Phrase examples\n");
        File.WriteAllText(Path.Combine(adrs, "toc.yml"), "custom ADR catalogue\n");
        File.WriteAllText(Path.Combine(adrs, "ADR001-example.md"), "# Example ADR\n");

        new DocumentationSectionCatalogWriter().GenerateSectionTocs(directory.Path);

        var toc = File.ReadAllText(Path.Combine(searching, "toc.yml"));
        Assert.Contains("href: index.md", toc, StringComparison.Ordinal);
        Assert.InRange(toc.IndexOf("Query types", StringComparison.Ordinal), 0, toc.IndexOf("The query parser", StringComparison.Ordinal));
        Assert.Contains("href: 'examples/index.md'", toc, StringComparison.Ordinal);
        Assert.Contains("href: 'examples/01-phrases.md'", toc, StringComparison.Ordinal);
        Assert.Equal("custom ADR catalogue\n", File.ReadAllText(Path.Combine(adrs, "toc.yml")));
    }

    [Fact]
    public void GroupsChangelogsByProductAndMajorRelease()
    {
        using var directory = new TemporaryDirectory();
        var changelog = Path.Combine(directory.Path, "changelog");
        foreach (var stream in new[] { "engine", "sourcegen", "compression", "text", "di", "options", "native", "orchard", "server", "devops" })
            Directory.CreateDirectory(Path.Combine(changelog, stream));
        File.WriteAllText(Path.Combine(changelog, "engine", "unreleased.md"), "# LeanCorpus unreleased\n");
        File.WriteAllText(Path.Combine(changelog, "engine", "3.1.1 - 2026-09-13.md"), "# LeanCorpus 3.1.1\n");
        File.WriteAllText(Path.Combine(changelog, "engine", "2.3.0 - 2026-08-08.md"), "# LeanCorpus 2.3.0\n");
        File.WriteAllText(Path.Combine(changelog, "sourcegen", "unreleased.md"), "# LeanCorpus.SourceGen unreleased\n");
        File.WriteAllText(Path.Combine(changelog, "compression", "unreleased.md"), "# LeanCorpus.Compression unreleased\n");
        File.WriteAllText(Path.Combine(changelog, "text", "unreleased.md"), "# Rowles.Text unreleased\n");
        File.WriteAllText(Path.Combine(changelog, "text", "1.0.0 - 2026-08-08.md"), "# Rowles.Text 1.0.0\n");
        File.WriteAllText(Path.Combine(changelog, "di", "1.0.0-preview.1 - unreleased.md"), "# LeanCorpus.DI preview\n");
        File.WriteAllText(Path.Combine(changelog, "options", "1.0.0-preview.1 - unreleased.md"), "# LeanCorpus.Options preview\n");
        File.WriteAllText(Path.Combine(changelog, "native", "unreleased.md"), "# Rowles.NativeABI 0.1.0\n");
        File.WriteAllText(Path.Combine(changelog, "orchard", "1.0.0-preview.1 - 2026-12-18.md"), "# LeanCorpus.OrchardCore.Search preview\n");
        File.WriteAllText(Path.Combine(changelog, "server", "0.9.0 - 2026-01-01.md"), "# Community Server 0.9.0\n");
        File.WriteAllText(Path.Combine(changelog, "server", "1.0.0-preview.1 - unreleased.md"), "# Community Server preview\n");
        File.WriteAllText(Path.Combine(changelog, "devops", "unreleased.md"), "# DevOps unreleased\n");

        new DocumentationSectionCatalogWriter().Generate(changelog, "Changelog",
            "Versioned product release notes.", groupByReleaseStream: true);

        var toc = File.ReadAllText(Path.Combine(changelog, "toc.yml"));
        // The writer uses platform line endings; compare headings independently of them.
        var index = File.ReadAllText(Path.Combine(changelog, "index.md")).ReplaceLineEndings("\n");
        string[] streams = ["LeanCorpus", "LeanCorpus.SourceGen", "LeanCorpus.Compression", "Rowles.Text", "LeanCorpus.DI", "LeanCorpus.Options", "Rowles.NativeABI", "LeanCorpus.OrchardCore.Search", "Community Server", "LeanCorpus DevOps"];
        foreach (var stream in streams)
        {
            Assert.Contains($"name: '{stream}'", toc, StringComparison.Ordinal);
            Assert.Contains($"## {stream}\n", index, StringComparison.Ordinal);
        }

        Assert.True(index.IndexOf("## LeanCorpus\n", StringComparison.Ordinal) < index.IndexOf("## Rowles.Text\n", StringComparison.Ordinal));
        Assert.Contains("href: 'native/unreleased.md'", toc, StringComparison.Ordinal);
        Assert.Contains("href: 'engine/unreleased.md'", toc, StringComparison.Ordinal);
        Assert.Contains("href: 'text/1.0.0 - 2026-08-08.md'", toc, StringComparison.Ordinal);
        Assert.Contains("name: 'Unreleased'", toc, StringComparison.Ordinal);
        Assert.Contains("name: '3.x'", toc, StringComparison.Ordinal);
        Assert.Contains("name: '2.x'", toc, StringComparison.Ordinal);
        Assert.Contains("name: '1.x'", toc, StringComparison.Ordinal);
        Assert.Contains("name: '0.x'", toc, StringComparison.Ordinal);
        Assert.True(toc.IndexOf("name: '3.x'", StringComparison.Ordinal) < toc.IndexOf("name: '2.x'", StringComparison.Ordinal));
    }

    [Fact]
    public void GroupsSeveralReleasesOfOneMajorUnderASingleReleaseLine()
    {
        using var directory = new TemporaryDirectory();
        var changelog = Path.Combine(directory.Path, "changelog");
        var engine = Path.Combine(changelog, "engine");
        Directory.CreateDirectory(engine);
        File.WriteAllText(Path.Combine(engine, "unreleased.md"), "# LeanCorpus unreleased\n");
        File.WriteAllText(Path.Combine(engine, "3.0.0 - 2026-08-25.md"), "# LeanCorpus 3.0.0\n");
        File.WriteAllText(Path.Combine(engine, "3.1.0 - 2026-09-03.md"), "# LeanCorpus 3.1.0\n");
        File.WriteAllText(Path.Combine(engine, "3.1.1 - 2026-09-13.md"), "# LeanCorpus 3.1.1\n");
        File.WriteAllText(Path.Combine(engine, "2.3.0 - 2026-08-08.md"), "# LeanCorpus 2.3.0\n");

        new DocumentationSectionCatalogWriter().Generate(changelog, "Changelog",
            "Versioned product release notes.", groupByReleaseStream: true);

        var toc = File.ReadAllText(Path.Combine(changelog, "toc.yml"));
        var index = File.ReadAllText(Path.Combine(changelog, "index.md")).ReplaceLineEndings("\n");

        Assert.Equal(1, CountOccurrences(toc, "name: '3.x'"));
        Assert.Equal(1, CountOccurrences(toc, "name: '2.x'"));
        Assert.Equal(1, CountOccurrences(index, "### 3.x\n"));
        Assert.Equal(1, CountOccurrences(index, "### 2.x\n"));
        AssertInOrder(toc, "name: 'Unreleased'", "name: '3.x'", "name: 'LeanCorpus 3.1.1'",
            "name: 'LeanCorpus 3.1.0'", "name: 'LeanCorpus 3.0.0'", "name: '2.x'", "name: 'LeanCorpus 2.3.0'");
        AssertInOrder(index, "### Unreleased\n", "### 3.x\n", "[LeanCorpus 3.1.1]",
            "[LeanCorpus 3.1.0]", "[LeanCorpus 3.0.0]", "### 2.x\n", "[LeanCorpus 2.3.0]");
    }

    [Fact]
    public void RejectsChangelogPagesOutsideAReleaseStream()
    {
        using var directory = new TemporaryDirectory();
        var changelog = Path.Combine(directory.Path, "changelog");
        Directory.CreateDirectory(Path.Combine(changelog, "engine"));
        File.WriteAllText(Path.Combine(changelog, "engine", "unreleased.md"), "# LeanCorpus unreleased\n");
        File.WriteAllText(Path.Combine(changelog, "3.1.1 - 2026-09-13.md"), "# Orphaned 3.1.1\n");

        var exception = Assert.Throws<InvalidDataException>(() => new DocumentationSectionCatalogWriter().Generate(
            changelog, "Changelog", "Versioned product release notes.", groupByReleaseStream: true));
        Assert.Contains("3.1.1 - 2026-09-13.md", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ListsEveryStreamOnceAndNestsLanguagePacksUnderTextWithTheirOwnVersions()
    {
        using var directory = new TemporaryDirectory();
        var changelog = Path.Combine(directory.Path, "changelog");
        void Page(string relative, string title)
        {
            var path = Path.Combine(changelog, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"# {title}\n");
        }

        Page("engine/4.1.0 - 2026-12-04.md", "LeanCorpus 4.1.0");
        Page("sourcegen/1.2.0 - 2026-12-29.md", "LeanCorpus.SourceGen 1.2.0");
        Page("compression/unreleased.md", "LeanCorpus.Compression unreleased");
        Page("di/1.0.0-preview.1 - unreleased.md", "LeanCorpus.DI preview");
        Page("options/1.0.0-preview.1 - unreleased.md", "LeanCorpus.Options preview");
        Page("native/unreleased.md", "Rowles.NativeABI unreleased");
        Page("text/2.1.0 - 2026-12-04.md", "Rowles.Text 2.1.0");
        Page("text/1.0.0 - 2026-08-08.md", "Rowles.Text 1.0.0");
        Page("text/langs/zh/1.0.0 - 2026-12-04.md", "LeanCorpus.Chinese 1.0.0");
        Page("text/langs/ja/1.0.0 - 2026-12-04.md", "LeanCorpus.Japanese 1.0.0");
        Page("text/langs/ja/_template.md", "LeanCorpus.Japanese template");
        Page("text/langs/ko/1.0.0 - 2026-12-04.md", "LeanCorpus.Korean 1.0.0");
        Page("text/langs/sea/1.0.0 - 2026-12-04.md", "LeanCorpus.SouthEastAsian 1.0.0");
        Page("orchard/1.0.0-preview.2 - 2026-12-20.md", "LeanCorpus.OrchardCore.Search preview");
        Page("server/1.0.0-preview.1 - unreleased.md", "Community Server preview");
        Page("devops/unreleased.md", "DevOps unreleased");

        new DocumentationSectionCatalogWriter().Generate(changelog, "Changelog",
            "Versioned product release notes.", groupByReleaseStream: true);

        var toc = File.ReadAllText(Path.Combine(changelog, "toc.yml")).ReplaceLineEndings("\n");
        var index = File.ReadAllText(Path.Combine(changelog, "index.md")).ReplaceLineEndings("\n");
        foreach (var stream in ChangelogStreams.All)
            Assert.Equal(1, CountOccurrences(toc, $"name: '{stream.Name}'\n"));
        Assert.Equal(1, CountOccurrences(toc, "name: 'Language packs'"));
        Assert.Equal(0, CountOccurrences(toc, "template"));
        foreach (var page in new[] { "LeanCorpus.Japanese 1.0.0", "Rowles.Text 1.0.0", "LeanCorpus.DI preview" })
            Assert.Equal(1, CountOccurrences(index, $"[{page}]"));

        AssertInOrder(index, "## LeanCorpus\n", "## LeanCorpus.SourceGen\n", "## LeanCorpus.Compression\n", "## LeanCorpus.DI\n", "## LeanCorpus.Options\n", "## Rowles.NativeABI\n", "## Rowles.Text\n",
            "### 2.x\n", "[Rowles.Text 2.1.0]", "### 1.x\n", "[Rowles.Text 1.0.0]", "### Language packs\n",
            "#### LeanCorpus.Chinese\n", "##### 1.x\n", "[LeanCorpus.Chinese 1.0.0]",
            "#### LeanCorpus.Japanese\n", "##### 1.x\n", "[LeanCorpus.Japanese 1.0.0](text/langs/ja/1.0.0%20-%202026-12-04.md)",
            "#### LeanCorpus.Korean\n", "#### LeanCorpus.SouthEastAsian\n", "## LeanCorpus.OrchardCore.Search\n", "## Community Server\n", "## LeanCorpus DevOps\n");

        // The pack's 1.0.0 is nested below Language packs, not listed in Text's own 1.x release line.
        AssertInOrder(toc, "    - name: 'Rowles.Text'\n", "        - name: '1.x'\n", "            - name: 'Rowles.Text 1.0.0'\n",
            "        - name: 'Language packs'\n", "            - name: 'LeanCorpus.Japanese'\n",
            "                - name: '1.x'\n", "                    - name: 'LeanCorpus.Japanese 1.0.0'\n",
            "                      href: 'text/langs/ja/1.0.0 - 2026-12-04.md'\n", "    - name: 'Community Server'\n");
    }

    [Theory]
    [InlineData("text/langs/fr/1.0.0 - 2026-12-04.md")]
    [InlineData("text/langs/1.0.0 - 2026-12-04.md")]
    [InlineData("languages/ja/1.0.0 - 2026-12-04.md")]
    public void RejectsUnknownLanguagePackAndStreamFolders(string relative)
    {
        using var directory = new TemporaryDirectory();
        var changelog = Path.Combine(directory.Path, "changelog");
        var path = Path.Combine(changelog, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Directory.CreateDirectory(Path.Combine(changelog, "text"));
        File.WriteAllText(path, "# Misplaced\n");
        File.WriteAllText(Path.Combine(changelog, "text", "2.1.0 - 2026-12-04.md"), "# Rowles.Text 2.1.0\n");

        var exception = Assert.Throws<InvalidDataException>(() => new DocumentationSectionCatalogWriter().Generate(
            changelog, "Changelog", "Versioned product release notes.", groupByReleaseStream: true));
        Assert.Contains(relative, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("text/langs/ja/1.0.0.md", "LeanCorpus.Japanese")]
    [InlineData("text\\langs\\sea\\unreleased.md", "LeanCorpus.SouthEastAsian")]
    [InlineData("TEXT/Langs/KO/1.0.0.md", "LeanCorpus.Korean")]
    [InlineData("text/2.1.0.md", "Rowles.Text")]
    [InlineData("di/unreleased.md", "LeanCorpus.DI")]
    public void ClassifiesPagesByTheLongestStreamFolder(string relative, string stream)
        => Assert.Equal(stream, ChangelogStreams.Classify(relative)?.Name);

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var start = text.IndexOf(value, StringComparison.Ordinal); start >= 0;
            start = text.IndexOf(value, start + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static void AssertInOrder(string text, params string[] values)
    {
        var position = -1;
        foreach (var value in values)
        {
            var next = text.IndexOf(value, position + 1, StringComparison.Ordinal);
            Assert.True(next > position, $"'{value}' is missing or out of order.");
            position = next;
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = RepositoryTemporaryStorage.NewPath("devops-tests", "leancorpus-docs-toc-test-");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
