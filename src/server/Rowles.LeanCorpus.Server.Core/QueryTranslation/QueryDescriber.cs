using System.Text;
using Rowles.LeanCorpus.Search;

namespace Rowles.LeanCorpus.Server.Core.QueryTranslation;

/// <summary>
/// Renders a translated engine query in a compact Lucene-like syntax, for query validation: <c>+</c> marks a required
/// clause and <c>-</c> a prohibited one. Queries that expose no terms appear by type name.
/// </summary>
internal sealed class QueryDescriber : QueryVisitor
{
    private const int MaximumLength = 4_096;
    private readonly List<string> _parts = [];

    internal static string Describe(Query query)
    {
        QueryDescriber root = new();
        query.Visit(root);
        string text = root.Render();
        return text.Length <= MaximumLength ? text : string.Concat(text.AsSpan(0, MaximumLength), "...");
    }

    public override QueryVisitor GetSubVisitor(Occur occur, Query parent)
    {
        ChildDescriber child = new(occur);
        _children.Add(child);
        return child.Describer;
    }

    public override void VisitLeaf(Query query) => _parts.Add(query.GetType().Name);

    public override void ConsumeTerm(Query query, string field, string term) => _parts.Add($"{field}:{term}");

    public override void ConsumeTerms(Query query, string field, IReadOnlyList<string> terms) =>
        _parts.Add(query.GetType().Name.Contains("Phrase", StringComparison.Ordinal)
            ? $"{field}:\"{string.Join(' ', terms)}\""
            : $"{field}:({string.Join(' ', terms)})");

    private readonly List<ChildDescriber> _children = [];

    private string Render()
    {
        StringBuilder text = new();
        foreach (string part in _parts)
            Append(text, part);
        foreach (ChildDescriber child in _children)
        {
            string inner = child.Describer.Render();
            if (inner.Length == 0)
                continue;
            bool group = inner.Contains(' ', StringComparison.Ordinal) && !inner.EndsWith('"');
            string prefix = child.Occur switch
            {
                Occur.Must => "+",
                Occur.MustNot => "-",
                _ => string.Empty,
            };
            Append(text, group ? $"{prefix}({inner})" : prefix + inner);
        }
        return text.ToString();
    }

    private static void Append(StringBuilder text, string part)
    {
        if (text.Length > 0)
            text.Append(' ');
        text.Append(part);
    }

    private sealed record ChildDescriber(Occur Occur)
    {
        internal QueryDescriber Describer { get; } = new();
    }
}
