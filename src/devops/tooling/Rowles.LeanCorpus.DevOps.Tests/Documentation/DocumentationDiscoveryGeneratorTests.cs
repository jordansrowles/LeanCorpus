using System.Text.Json;
using System.Xml.Linq;
using Rowles.LeanCorpus.DevOps.Documentation;
using Rowles.LeanCorpus.DevOps.Testing;

namespace Rowles.LeanCorpus.DevOps.Tests.Documentation;

public sealed class DocumentationDiscoveryGeneratorTests
{
    [Fact]
    public void GeneratesCanonicalInventoryAndResolvedMarkdownWithoutNavigationOrSourceMetadata()
    {
        using var fixture = new Fixture();
        fixture.Page("index.html", """
            <h1 id="overview">Overview</h1><p>Read <a href="api/Widget.html#member">the API</a>.</p>
            <pre><code class="lang-csharp">var value = "&lt;literal&gt;";
            value.Search();
            </code></pre>
            <table><tr><th>Field</th><th>Meaning</th></tr><tr><td>id</td><td>Stable | key</td></tr></table>
            """);
        fixture.Page("api/Widget.html", """
            <h1>Widget</h1><pre><code class="lang-csharp">public void Search(ReadOnlySpan&lt;char&gt; query)</code></pre>
            <div><p>Before a list<ul><li>First</li><li>Second</li></ul><p>After the list</p></div>
            <h2 id="member">Search</h2><p>See <a href="../index.html">overview</a>.</p>
            <dl><dt><span id="overload"></span><a href="#member">Search overload</a></dt><dd>Definition.</dd></dl>
            """, "ManagedReference");
        fixture.Resource("coverage/raw.html", "<article>Private coverage navigation</article>");
        Assert.Equal(2, fixture.Generate());
        var markdown = File.ReadAllText(fixture.Path("index.md"));
        Assert.Contains("[the API](<api/Widget.md#member>)", markdown, StringComparison.Ordinal);
        Assert.Contains(new string((char)96, 3) + "csharp\nvar value = \"<literal>\";", markdown, StringComparison.Ordinal);
        Assert.Contains("| id | Stable \\| key |", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("Site navigation", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("docurl:", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Root, markdown, StringComparison.Ordinal);
        var api = File.ReadAllText(fixture.Path("api/Widget.md"));
        Assert.Contains("public void Search(ReadOnlySpan<char> query)", api, StringComparison.Ordinal);
        Assert.Contains("<a id=\"member\"></a>", api, StringComparison.Ordinal);
        Assert.Contains("After the list", api, StringComparison.Ordinal);
        Assert.DoesNotContain("**<a id=", api, StringComparison.Ordinal);
        Assert.Contains("[overview](<../index.md>)", api, StringComparison.Ordinal);
        var html = File.ReadAllText(fixture.Path("api/Widget.html"));
        Assert.Contains("""rel="alternate" type="text/markdown" href="Widget.md" """, html, StringComparison.Ordinal);
        Assert.Contains("View as Markdown", html, StringComparison.Ordinal);
        Assert.Equal(new[] { "https://leancorpus.com/", "https://leancorpus.com/api/Widget" },
            XDocument.Load(fixture.Path("sitemap.xml")).Descendants(XName.Get("loc", Fixture.SitemapNamespace)).Select(node => node.Value));
        Assert.False(File.Exists(fixture.Path("coverage/raw.md")));
    }

    [Fact]
    public void RepeatedGenerationIsDeterministicAndRetainsPreviewProvenance()
    {
        using var fixture = new Fixture();
        fixture.Page("index.html", "<h1>Overview</h1>");
        fixture.Generate(dirty: true);
        var html = File.ReadAllText(fixture.Path("index.html"));
        var markdown = File.ReadAllText(fixture.Path("index.md"));
        var sitemap = File.ReadAllText(fixture.Path("sitemap.xml"));
        fixture.Generate(dirty: true);
        Assert.Equal(html, File.ReadAllText(fixture.Path("index.html")));
        Assert.Equal(markdown, File.ReadAllText(fixture.Path("index.md")));
        Assert.Equal(sitemap, File.ReadAllText(fixture.Path("sitemap.xml")));
        Assert.Contains("uncommitted preview", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("lastmod", sitemap, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("articles/ADRs/_template.html")]
    [InlineData("contributors/devops/private.html")]
    [InlineData("server/evidence/private.html")]
    public void MaintainerOnlyPagesCannotEnterDiscoveryOrMarkdown(string page)
    {
        using var fixture = new Fixture();
        fixture.Page("index.html", "<h1>Overview</h1>");
        fixture.Page(page, "<h1>Private</h1>");
        Assert.Throws<InvalidDataException>(() => fixture.Generate());
        Assert.False(File.Exists(fixture.Path(System.IO.Path.ChangeExtension(page, ".md"))));
    }

    [Fact]
    public void ValidationRejectsBrokenCuratedLinksOrSitemapDrift()
    {
        using var fixture = new Fixture();
        fixture.Page("index.html", "<h1>Overview</h1>");
        fixture.Generate();
        File.AppendAllText(fixture.Path("llms.txt"), "\n[Missing](https://leancorpus.com/missing.md)\n");
        Assert.Throws<InvalidDataException>(() => DocumentationDiscoveryGenerator.Validate(fixture.Root));
        File.WriteAllText(fixture.Path("llms.txt"), "# LeanCorpus\n");
        File.WriteAllText(fixture.Path("sitemap.xml"), $"""<urlset xmlns="{Fixture.SitemapNamespace}"><url><loc>https://preview.invalid/</loc></url></urlset>""");
        Assert.Throws<InvalidDataException>(() => DocumentationDiscoveryGenerator.Validate(fixture.Root));
    }

    [Fact]
    public void ManifestPathsCannotEscapeThePublishedSite()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.Path("manifest.json"), """{"files":[{"type":"Conceptual","output":{".html":{"relative_path":"../outside.html"}}}]}""");
        Assert.Throws<InvalidDataException>(() => new DocumentationDiscoveryGenerator().Generate(fixture.Root, new string('a', 40), false));
    }

    private sealed class Fixture : IDisposable
    {
        public const string SitemapNamespace = "http://www.sitemaps.org/schemas/sitemap/0.9";
        public string Root { get; } = RepositoryTemporaryStorage.NewPath("devops-tests", "discovery-");
        private readonly List<object> _files = [];
        public Fixture()
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path("robots.txt"), "User-agent: *\nAllow: /\nSitemap: https://leancorpus.com/sitemap.xml\n");
            File.WriteAllText(Path("llms.txt"), "# LeanCorpus\n[Overview](https://leancorpus.com/index.md)\n");
            File.WriteAllText(Path("404.html"), "<h1>Not found</h1>");
            File.WriteAllText(Path("_headers"), "/*.md\n Content-Type: text/markdown\n");
        }
        public string Path(string relative) => System.IO.Path.Combine(Root, relative);
        public void Page(string path, string article, string type = "Conceptual")
        {
            var file = Path(path);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "<html><head><title>Docs</title></head><body><nav>Site navigation</nav><article>" +
                article + """</article><div class="contribution d-print-none"><a href="https://github.com/example">Edit</a></div></body></html>""");
            _files.Add(new { type, output = new Dictionary<string, object> { [".html"] = new { relative_path = path } } });
        }
        public void Resource(string path, string content)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path(path))!);
            File.WriteAllText(Path(path), content);
            _files.Add(new { type = "Resource", output = new { resource = new { relative_path = path } } });
        }
        public int Generate(bool dirty = false)
        {
            File.WriteAllText(Path("manifest.json"), JsonSerializer.Serialize(new { files = _files }));
            return new DocumentationDiscoveryGenerator().Generate(Root, new string('a', 40), dirty);
        }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
}
