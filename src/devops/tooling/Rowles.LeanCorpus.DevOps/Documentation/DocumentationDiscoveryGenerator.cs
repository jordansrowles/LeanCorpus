using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Rowles.LeanCorpus.DevOps.Documentation;

internal sealed class DocumentationDiscoveryGenerator
{
    public static readonly Uri PublicOrigin = new("https://leancorpus.com/");
    private static readonly Regex Article = new(@"<article\b[^>]*>(?<body>[\s\S]*?)</article>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout);
    private static readonly Regex OwnLinks = new("""<link\b[^>]*data-lc-discovery="true"[^>]*>\s*|<a class="lc-markdown-link"[^>]*>[^<]*</a>""",
        RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout);
    private static readonly Regex Contribution = new("""<div class="contribution[^"]*"[^>]*>""",
        RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout);

    public int Generate(string siteDirectory, string sourceCommit, bool sourceDirty)
    {
        var root = Path.GetFullPath(siteDirectory);
        var pages = ReadPages(root);
        if (pages.Length == 0) throw new InvalidDataException("DocFX produced no public documentation pages for discovery.");
        var pageSet = pages.ToHashSet(StringComparer.Ordinal);
        foreach (var page in pages)
        {
            var path = OwnedPath(root, page);
            var html = OwnLinks.Replace(File.ReadAllText(path), "");
            var article = Article.Match(html);
            if (!article.Success) throw new InvalidDataException($"Public documentation page has no article: {page}");
            var markdownPath = Path.ChangeExtension(page, ".md");
            var markdown = DocumentationMarkdownWriter.Convert(article.Groups["body"].Value,
                href => ResolveMarkdownLink(page, href, pageSet));
            var preface = $"> Canonical page: {CanonicalUrl(page)}\n> Source revision: {sourceCommit}" +
                (sourceDirty ? " (uncommitted preview)." : ".") + "\n\n";
            File.WriteAllText(OwnedPath(root, markdownPath), preface + markdown, new UTF8Encoding(false));
            var relativeMarkdown = Uri.EscapeDataString(Path.GetFileName(markdownPath));
            var metadata = $"""<link rel="canonical" href="{CanonicalUrl(page)}" data-lc-discovery="true">""" + "\n" +
                $"""<link rel="alternate" type="text/markdown" href="{relativeMarkdown}" data-lc-discovery="true">""" + "\n" +
                """<link rel="describedby" href="/llms.txt" data-lc-discovery="true">""" + "\n";
            if (!html.Contains("</head>", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Public documentation page has no head: {page}");
            html = html.Replace("</head>", metadata + "</head>", StringComparison.OrdinalIgnoreCase);
            var link = $"""<a class="lc-markdown-link" href="{relativeMarkdown}">View as Markdown</a>""";
            html = Contribution.IsMatch(html) ? Contribution.Replace(html, match => match.Value + link, 1)
                : html.Replace("</article>", "</article>\n<p>" + link + "</p>", StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(path, html, new UTF8Encoding(false));
        }
        XNamespace ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
        var sitemap = new XDocument(new XElement(ns + "urlset", pages.Select(CanonicalUrl)
            .Order(StringComparer.Ordinal).Select(url => new XElement(ns + "url", new XElement(ns + "loc", url)))));
        using (var writer = XmlWriter.Create(Path.Combine(root, "sitemap.xml"), new XmlWriterSettings
               { Encoding = new UTF8Encoding(false), Indent = true, NewLineChars = "\n" }))
            sitemap.Save(writer);
        Validate(root);
        return pages.Length;
    }

    public static void Validate(string siteDirectory)
    {
        var root = Path.GetFullPath(siteDirectory);
        var pages = ReadPages(root);
        var expected = pages.Select(CanonicalUrl).Order(StringComparer.Ordinal).ToArray();
        XNamespace ns = "http://www.sitemaps.org/schemas/sitemap/0.9";
        var sitemap = XDocument.Load(Path.Combine(root, "sitemap.xml"));
        var actual = sitemap.Root?.Elements(ns + "url").Select(node => (string?)node.Element(ns + "loc") ?? "").ToArray() ?? [];
        if (sitemap.Root?.Name != ns + "urlset" || !expected.SequenceEqual(actual, StringComparer.Ordinal) ||
            actual.Distinct(StringComparer.Ordinal).Count() != actual.Length || sitemap.Descendants(ns + "lastmod").Any())
            throw new InvalidDataException("The sitemap does not match the public documentation page inventory.");
        var robots = File.ReadAllText(Path.Combine(root, "robots.txt"));
        if (!robots.Contains($"Sitemap: {PublicOrigin}sitemap.xml", StringComparison.Ordinal) ||
            !robots.Contains("User-agent: *", StringComparison.Ordinal))
            throw new InvalidDataException("robots.txt is missing its public crawl policy or canonical sitemap.");
        var llms = File.ReadAllText(Path.Combine(root, "llms.txt"));
        if (!llms.StartsWith("# LeanCorpus", StringComparison.Ordinal))
            throw new InvalidDataException("llms.txt has no project heading.");
        foreach (Match match in Regex.Matches(llms, @"https://leancorpus\.com/(?<path>[^)\s]+)",
                     RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout))
        {
            var path = Uri.UnescapeDataString(match.Groups["path"].Value);
            if (!File.Exists(OwnedPath(root, path))) throw new InvalidDataException($"llms.txt references a missing resource: {path}");
        }
        if (!File.Exists(Path.Combine(root, "404.html")) ||
            !File.ReadAllText(Path.Combine(root, "_headers")).Contains("text/markdown", StringComparison.Ordinal))
            throw new InvalidDataException("Discovery resources require a real 404 page and Markdown response headers.");
        foreach (var page in pages)
        {
            var markdown = File.ReadAllText(OwnedPath(root, Path.ChangeExtension(page, ".md")));
            var html = File.ReadAllText(OwnedPath(root, page));
            if (!markdown.Contains("> Canonical page: " + CanonicalUrl(page), StringComparison.Ordinal) ||
                !html.Contains("View as Markdown", StringComparison.Ordinal) ||
                !html.Contains("""rel="alternate" type="text/markdown" """, StringComparison.Ordinal))
                throw new InvalidDataException($"A public page is missing its Markdown alternate: {page}");
        }
        DocumentationPublicationPolicy.ValidateOutput(root, root);
    }

    internal static string[] ReadPages(string root)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "manifest.json")));
        var pages = new List<string>();
        foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
        {
            if (file.GetProperty("type").GetString() is not ("Conceptual" or "ManagedReference" or "ApiPage")) continue;
            if (!file.GetProperty("output").TryGetProperty(".html", out var output)) continue;
            var page = output.GetProperty("relative_path").GetString() ?? "";
            OwnedPath(root, page);
            if (!page.EndsWith(".html", StringComparison.Ordinal) ||
                DocumentationPublicationPolicy.IsMaintainerOnly(Path.ChangeExtension(page, ".md")))
                throw new InvalidDataException($"DocFX attempted to publish an excluded or invalid page: {page}");
            var html = File.ReadAllText(OwnedPath(root, page));
            if (Regex.IsMatch(html, """<meta\b[^>]*http-equiv\s*=\s*["']refresh["']""",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexMatchTimeoutPolicy.MatchTimeout)) continue;
            pages.Add(page);
        }
        if (pages.Count != pages.Distinct(StringComparer.Ordinal).Count())
            throw new InvalidDataException("DocFX published duplicate page identities.");
        return pages.Order(StringComparer.Ordinal).ToArray();
    }

    internal static string CanonicalUrl(string page)
    {
        var path = page == "index.html" ? "" : page.EndsWith("/index.html", StringComparison.Ordinal)
            ? page[..^"index.html".Length] : page[..^".html".Length];
        return new Uri(PublicOrigin, EncodePath(path)).AbsoluteUri;
    }

    private static string ResolveMarkdownLink(string page, string href, HashSet<string> pages)
    {
        if (href.StartsWith('#') || !Uri.TryCreate(new Uri(PublicOrigin, EncodePath(page)), href, out var uri) ||
            uri.GetLeftPart(UriPartial.Authority) != PublicOrigin.GetLeftPart(UriPartial.Authority)) return href;
        var target = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        if (target.Length == 0 || target.EndsWith('/')) target += "index.html";
        if (!pages.Contains(target) && pages.Contains(target + ".html")) target += ".html";
        if (!pages.Contains(target)) return href;
        var currentDirectory = Path.GetDirectoryName(page) ?? "";
        var relative = Path.GetRelativePath(Path.Combine(Path.DirectorySeparatorChar.ToString(), currentDirectory),
            Path.Combine(Path.DirectorySeparatorChar.ToString(), Path.ChangeExtension(target, ".md"))).Replace('\\', '/');
        return EncodePath(relative) + uri.Query + uri.Fragment;
    }

    private static string EncodePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private static string OwnedPath(string root, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (Path.IsPathRooted(relative) || relative.Contains('\\') ||
            !path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException($"Discovery resource escapes the documentation site: {relative}");
        return path;
    }
}
