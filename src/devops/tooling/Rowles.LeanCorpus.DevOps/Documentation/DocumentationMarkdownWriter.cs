using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Rowles.LeanCorpus.DevOps.Documentation;

// Converts DocFX's rendered article vocabulary, including resolved API references.
// Parsing tags tolerantly also handles optional HTML closing tags in XML comments.
internal static class DocumentationMarkdownWriter
{
    private static Regex Pattern(string value) => new(value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexMatchTimeoutPolicy.MatchTimeout);
    private static readonly Regex Tokens = Pattern(@"<!--[\s\S]*?-->|<[^>]+>|[^<]+");
    private static readonly Regex Tag = Pattern(@"^</?\s*(?<name>[a-z][a-z0-9:-]*)");
    private static readonly Regex Attributes = Pattern("""(?<name>[\w:-]+)\s*=\s*(?:"(?<double>[^"]*)"|'(?<single>[^']*)'|(?<plain>[^\s>]+))""");
    private static readonly Regex Scripts = Pattern(@"<(script|style)\b[^>]*>[\s\S]*?</\1>");
    private static readonly Regex Whitespace = Pattern(@"\s+");
    private static readonly Regex BlankLines = Pattern(@"\n[ \t]*\n(?:[ \t]*\n)+");
    private static readonly HashSet<string> VoidTags = ["area", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "wbr"];
    private static readonly HashSet<string> Blocks = ["div", "section", "p", "ul", "ol", "dl", "table", "pre", "h1", "h2", "h3", "h4", "h5", "h6"];

    public static string Convert(string article, Func<string, string> resolveLink)
    {
        var root = new XElement("article");
        var stack = new List<XElement> { root };
        foreach (Match token in Tokens.Matches(Scripts.Replace(article, string.Empty)))
        {
            var value = token.Value;
            if (value.StartsWith("<!", StringComparison.Ordinal)) continue;
            if (!value.StartsWith('<'))
            {
                stack[^1].Add(new XText(WebUtility.HtmlDecode(value)));
                continue;
            }
            var tag = Tag.Match(value);
            if (!tag.Success) continue;
            var name = tag.Groups["name"].Value.ToLowerInvariant().Replace(':', '-');
            if (value.StartsWith("</", StringComparison.Ordinal))
            {
                var position = stack.FindLastIndex(node => node.Name.LocalName == name);
                if (position > 0) stack.RemoveRange(position, stack.Count - position);
                continue;
            }
            if (Blocks.Contains(name) && stack[^1].Name == "p") stack.RemoveAt(stack.Count - 1);
            var element = new XElement(name);
            foreach (Match attribute in Attributes.Matches(value[tag.Length..]))
            {
                var attributeName = attribute.Groups["name"].Value.ToLowerInvariant().Replace(':', '-');
                var text = attribute.Groups["double"].Success ? attribute.Groups["double"].Value
                    : attribute.Groups["single"].Success ? attribute.Groups["single"].Value : attribute.Groups["plain"].Value;
                element.SetAttributeValue(attributeName, WebUtility.HtmlDecode(text));
            }
            stack[^1].Add(element);
            if (!VoidTags.Contains(name) && !value.EndsWith("/>", StringComparison.Ordinal)) stack.Add(element);
        }
        return BlankLines.Replace(RenderChildren(root, resolveLink).Replace("\r\n", "\n"), "\n\n").Trim() + "\n";
    }

    private static string RenderChildren(XElement node, Func<string, string> resolve)
        => string.Concat(node.Nodes().Select(child => child is XElement element ? Render(element, resolve)
            : Whitespace.Replace(((XText)child).Value, " ")));

    private static string Render(XElement node, Func<string, string> resolve)
    {
        var name = node.Name.LocalName;
        var classes = (string?)node.Attribute("class") ?? string.Empty;
        if ((string?)node.Attribute("aria-hidden") == "true" || classes.Contains("api-icon", StringComparison.Ordinal) ||
            name is "script" or "style" or "button") return string.Empty;
        if (name == "pre")
        {
            var code = node.Element("code") ?? node;
            var language = ((string?)code.Attribute("class") ?? "").Split(' ')
                .FirstOrDefault(part => part.StartsWith("lang-", StringComparison.Ordinal) || part.StartsWith("language-", StringComparison.Ordinal));
            language = language is null ? "" : language[(language.IndexOf('-') + 1)..];
            var fence = new string((char)96, Math.Max(3, LongestTicks(code.Value) + 1));
            return $"\n\n{fence}{language}\n{code.Value.TrimEnd('\r', '\n')}\n{fence}\n\n";
        }
        if (name == "code")
        {
            var fence = new string((char)96, LongestTicks(node.Value) + 1);
            var value = node.Value.Replace('\n', ' ');
            var padding = value.StartsWith((char)96) || value.EndsWith((char)96) ||
                (value.StartsWith(' ') && value.EndsWith(' ') && value.Trim().Length > 0) ? " " : "";
            return fence + padding + value + padding + fence;
        }
        if (name == "table")
        {
            var rows = node.Descendants("tr").Where(row => row.Ancestors("table").First() == node)
                .Select(row => row.Elements().Where(cell => cell.Name.LocalName is "th" or "td")
                    .Select(cell => Whitespace.Replace(RenderChildren(cell, resolve), " ").Trim().Replace("|", @"\|")).ToArray())
                .Where(row => row.Length > 0).ToArray();
            if (rows.Length == 0) return "";
            return "\n\n" + string.Join("\n", rows.Select((row, index) => "| " + string.Join(" | ", row) + " |" +
                (index == 0 ? "\n| " + string.Join(" | ", row.Select(_ => "---")) + " |" : ""))) + "\n\n";
        }
        var children = RenderChildren(node, resolve);
        var text = children.Trim();
        var anchor = node.Attribute("id") is { } id ? $"<a id=\"{WebUtility.HtmlEncode(id.Value)}\"></a>\n\n" : "";
        if (name.Length == 2 && name[0] == 'h' && name[1] is >= '1' and <= '6')
            return $"\n\n{anchor}{new string('#', name[1] - '0')} {text}\n\n";
        return name switch
        {
            "a" when node.Attribute("href") is { } href && text.Length > 0 => $"[{text}](<{resolve(href.Value)}>)",
            "img" when node.Attribute("src") is { } src => $"![{((string?)node.Attribute("alt") ?? "").Replace("[", @"\[").Replace("]", @"\]")}](<{resolve(src.Value)}>)",
            "strong" or "b" => $"**{text}**",
            "em" or "i" when text.Length > 0 => $"*{text}*",
            "li" => "\n" + (node.Parent?.Name == "ol" ? $"{node.ElementsBeforeSelf("li").Count() + 1}. " : "- ") + text.Replace("\n", "\n  ") + "\n",
            "dt" => $"\n\n{anchor}" + (text.Contains('\n') ? text : $"**{text}**") + "\n",
            "dd" => $"\n{text}\n\n",
            "blockquote" => "\n\n> " + text.Replace("\n", "\n> ") + "\n\n",
            "br" => "\n",
            "hr" => "\n\n---\n\n",
            "summary" when !node.Descendants().Any(element => element.Name.LocalName.StartsWith('h') && element.Name.LocalName.Length == 2)
                => $"\n\n### {text}\n\n",
            _ when Blocks.Contains(name) || name is "article" or "details" => $"\n\n{anchor}{text}\n\n",
            _ => anchor + children
        };
    }

    private static int LongestTicks(string value)
    {
        var longest = 0;
        var current = 0;
        foreach (var character in value)
        {
            current = character == (char)96 ? current + 1 : 0;
            longest = Math.Max(longest, current);
        }
        return longest;
    }
}
