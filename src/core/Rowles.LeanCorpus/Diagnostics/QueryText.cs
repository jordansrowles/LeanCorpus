using System.Globalization;
using System.Text;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.XY;

namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// Writes a query as text for a log, close to the query syntax: <c>+body:run -title:"red apple"~2</c>.
/// It is for people to read, and cannot always be parsed again.
/// </summary>
internal static class QueryText
{
    /// <summary>The most characters of one query, so that a query with thousands of terms cannot fill a log.</summary>
    internal const int MaximumLength = 4096;

    private const string Cut = "...";

    /// <summary>The query as text, or its type name when the text is not wanted.</summary>
    internal static string For(Query query, bool includeText) =>
        includeText ? Describe(query) : query.GetType().ToString();

    /// <summary>The query as text, cut at <see cref="MaximumLength"/>.</summary>
    internal static string Describe(Query query)
    {
        var text = new StringBuilder();
        Append(text, query);
        if (text.Length <= MaximumLength)
            return text.ToString();
        int end = MaximumLength - Cut.Length;
        if (char.IsHighSurrogate(text[end - 1]))
            end--;
        return text.ToString(0, end) + Cut;
    }

    private static bool IsFull(StringBuilder text) => text.Length > MaximumLength;

    private static void Append(StringBuilder text, Query query)
    {
        // Every level adds text, so a deeply nested query stops here as well.
        if (IsFull(text))
            return;

        switch (query)
        {
            case BooleanQuery boolean:
                AppendList(text, boolean.Clauses, " ", static (text, clause) => AppendClause(text, clause));
                if (boolean.MinimumNumberShouldMatch > 0)
                    text.Append('~').Append(Number(boolean.MinimumNumberShouldMatch));
                break;
            case ConstantScoreQuery constant:
                AppendCall(text, "constant", constant.Inner);
                break;
            case FunctionScoreQuery function:
                AppendCall(text, "function", function.Inner);
                break;
            case BlockJoinQuery block:
                AppendCall(text, "children", block.ChildQuery);
                break;
            case DisjunctionMaxQuery max:
                AppendCall(text, "max", [.. max.Disjuncts]);
                break;
            case RrfQuery rrf:
                AppendCall(text, "rrf", [.. rrf.Queries]);
                break;
            case DrillDownQuery drill:
                Append(text, drill.BaseQuery);
                foreach (var selection in drill.Selections)
                {
                    if (IsFull(text))
                        break;
                    text.Append(" facet ").Append(selection.Field).Append(':').Append(selection.Value ?? selection.Path?.ToString());
                }
                break;
            case SpanQuery span:
                AppendSpan(text, span);
                break;
            case IntervalsQuery intervals:
                AppendIntervals(text, intervals.Source);
                break;
            default:
                AppendLeaf(text, query);
                break;
        }

        if (query.Boost != 1f) // NOSONAR: S1244, only an unchanged boost is left out.
            text.Append('^').Append(Number(query.Boost));
    }

    private static void AppendClause(StringBuilder text, BooleanClause clause)
    {
        text.Append(clause.Occur switch
        {
            Occur.Must => "+",
            Occur.MustNot => "-",
            _ => string.Empty,
        });
        bool isGroup = clause.Query is BooleanQuery or DrillDownQuery;
        if (isGroup)
            text.Append('(');
        Append(text, clause.Query);
        if (isGroup)
            text.Append(')');
    }

    #region Queries without children

    private static void AppendLeaf(StringBuilder text, Query query)
    {
        switch (query)
        {
            case TermQuery term:
                text.Append(term.Field).Append(':').Append(term.Term);
                break;
            case PrefixQuery prefix:
                text.Append(prefix.Field).Append(':').Append(prefix.Prefix).Append('*');
                break;
            case WildcardQuery wildcard:
                text.Append(wildcard.Field).Append(':').Append(wildcard.Pattern);
                break;
            case FuzzyQuery fuzzy:
                text.Append(fuzzy.Field).Append(':').Append(fuzzy.Term).Append('~').Append(Number(fuzzy.MaxEdits));
                break;
            case RegexpQuery regexp:
                text.Append(regexp.Field).Append(":/").Append(regexp.Pattern).Append('/');
                break;
            case PhraseQuery phrase:
                text.Append(phrase.Field).Append(":\"");
                AppendList(text, phrase.Terms, " ", static (text, term) => text.Append(term));
                AppendSlop(text.Append('"'), phrase.Slop);
                break;
            case MultiPhraseQuery phrase:
                text.Append(phrase.Field).Append(":\"");
                AppendList(text, phrase.TermGroups, " ", static (text, group) =>
                {
                    text.Append('(');
                    AppendList(text, group, " OR ", static (text, term) => text.Append(term));
                    text.Append(')');
                });
                AppendSlop(text.Append('"'), phrase.Slop);
                break;
            case SynonymQuery synonym:
                AppendSet(text, synonym.Field, synonym.Terms, static term => term);
                break;
            case TermInSetQuery set:
                AppendSet(text, set.Field, set.Terms, static term => term);
                break;
            case TermsQuery terms:
                AppendSet(text, terms.Field, terms.Terms, static term => Encoding.UTF8.GetString(term.Span));
                break;
            case CombinedFieldsQuery combined:
                text.Append('(');
                AppendList(text, combined.Fields, " ", static (text, field) => text.Append(field));
                text.Append("):(");
                AppendList(text, combined.Terms, " ", static (text, term) => text.Append(term));
                text.Append(')');
                break;
            case MoreLikeThisQuery like:
                text.Append("like(document ").Append(Number(like.DocId)).Append(')');
                break;
            case VectorQuery vector:
                // The numbers of a vector say nothing to a reader.
                text.Append(vector.Field).Append(":vector(").Append(Number(vector.QueryVector.Length)).Append(" dimensions, top ").Append(Number(vector.TopK)).Append(')');
                if (vector.Filter is not null)
                    AppendCall(text, " filter", vector.Filter);
                break;
            case FieldExistsQuery exists:
                text.Append(exists.Field).Append(":*");
                break;
            case FunctionQuery:
                text.Append("function()");
                break;
            case MatchAllDocsQuery:
                text.Append("*:*");
                break;
            case MatchNoDocsQuery:
                text.Append("nothing");
                break;
            default:
                if (!TryAppendRange(text, query) && !TryAppendPoints(text, query) && !TryAppendPlace(text, query))
                    text.Append(query);
                break;
        }
    }

    private static bool TryAppendRange(StringBuilder text, Query query)
    {
        switch (query)
        {
            case TermRangeQuery range:
                AppendRange(text, range.Field, range.LowerTerm, range.UpperTerm, range.IncludeLower, range.IncludeUpper);
                return true;
            case RangeQuery range:
                AppendRange(text, range.Field, Number(range.Min), Number(range.Max), range.IncludeMin, range.IncludeMax);
                return true;
            case SingleRangeQuery range:
                AppendRange(text, range.Field, Number(range.Min), Number(range.Max), range.IncludeMin, range.IncludeMax);
                return true;
            case Int32RangeQuery range:
                AppendRange(text, range.Field, Number(range.Min), Number(range.Max), range.IncludeMin, range.IncludeMax);
                return true;
            case Int64RangeQuery range:
                AppendRange(text, range.Field, Number(range.Min), Number(range.Max), range.IncludeMin, range.IncludeMax);
                return true;
            case InetAddressRangeQuery range:
                AppendRange(text, range.Field, range.Lower.ToString(), range.Upper.ToString(), range.IncludeLower, range.IncludeUpper);
                return true;
            case BinaryRangeQuery range:
                AppendRange(text, range.Field, Hex(range.Lower), Hex(range.Upper), range.IncludeLower, range.IncludeUpper);
                return true;
            default:
                return false;
        }
    }

    private static bool TryAppendPoints(StringBuilder text, Query query)
    {
        switch (query)
        {
            case PointInSetQuery points:
                AppendSet(text, points.Field, points.Points, static point => Number(point));
                return true;
            case SinglePointInSetQuery points:
                AppendSet(text, points.Field, points.Points, static point => Number(point));
                return true;
            case Int32PointInSetQuery points:
                AppendSet(text, points.Field, points.Points, static point => Number(point));
                return true;
            case Int64PointInSetQuery points:
                AppendSet(text, points.Field, points.Points, static point => Number(point));
                return true;
            case InetAddressPointInSetQuery points:
                AppendSet(text, points.Field, points.Addresses, static address => address.ToString());
                return true;
            case BinaryPointInSetQuery points:
                AppendSet(text, points.Field, points.Points, static point => Hex(point));
                return true;
            default:
                return false;
        }
    }

    private static bool TryAppendPlace(StringBuilder text, Query query)
    {
        switch (query)
        {
            case GeoBoundingBoxQuery box:
                AppendPlace(text, box.Field, "box", Number(box.MinLat), Number(box.MinLon), Number(box.MaxLat), Number(box.MaxLon));
                return true;
            case GeoDistanceQuery circle:
                AppendPlace(text, circle.Field, "circle", Number(circle.CentreLat), Number(circle.CentreLon), Number(circle.RadiusMetres) + " m");
                return true;
            case GeoShapeQuery shape:
                AppendPlace(text, shape.Field, shape.Relation.ToString().ToLowerInvariant(), shape.Geometry.GetType().Name);
                return true;
            case XYBoundingBoxQuery box:
                AppendPlace(text, box.Field, "box", Number(box.Bounds.MinX), Number(box.Bounds.MinY), Number(box.Bounds.MaxX), Number(box.Bounds.MaxY));
                return true;
            case XYDistanceQuery circle:
                AppendPlace(text, circle.Field, "circle", Number(circle.Centre.X), Number(circle.Centre.Y), Number(circle.Radius));
                return true;
            case XYShapeQuery shape:
                AppendPlace(text, shape.Field, shape.Relation.ToString().ToLowerInvariant(), shape.Geometry.GetType().Name);
                return true;
            default:
                return false;
        }
    }

    #endregion

    #region Spans and intervals

    private static void AppendSpan(StringBuilder text, SpanQuery span)
    {
        switch (span)
        {
            case SpanTermQuery term:
                text.Append(term.Field).Append(':').Append(term.Term);
                break;
            case SpanNearQuery near:
                AppendCall(text, near.InOrder ? "ordered" : "near", [.. near.Clauses]);
                AppendSlop(text, near.Slop);
                break;
            case SpanOrQuery or:
                AppendCall(text, "or", [.. or.Clauses]);
                break;
            case SpanNotQuery not:
                AppendCall(text, "not", not.Include, not.Exclude);
                break;
            case SpanFirstQuery first:
                AppendCall(text, "first", first.Match);
                AppendSlop(text, first.End);
                break;
            case SpanContainingQuery containing:
                AppendCall(text, "containing", containing.Big, containing.Little);
                break;
            case SpanWithinQuery within:
                AppendCall(text, "within", within.Little, within.Big);
                break;
            case SpanMultiTermQueryWrapper wrapper:
                AppendCall(text, "span", wrapper.Match);
                break;
            case FieldMaskingSpanQuery masking:
                AppendCall(text, masking.Field + " as", masking.MaskedQuery);
                break;
            default:
                text.Append(span);
                break;
        }
    }

    private static void AppendIntervals(StringBuilder text, IntervalsSource source)
    {
        if (IsFull(text))
            return;
        switch (source)
        {
            case IntervalsTermSource term:
                text.Append(term.Field).Append(':').Append(term.Term);
                break;
            case IntervalsPhraseSource phrase:
                text.Append(phrase.Field).Append(":\"");
                AppendList(text, phrase.Terms, " ", static (text, term) => text.Append(term));
                text.Append('"');
                break;
            case IntervalsOrSource or:
                AppendIntervals(text, "or", or.Sources);
                break;
            case IntervalsOrderedSource ordered:
                AppendIntervals(text, "ordered", ordered.Sources);
                AppendSlop(text, ordered.MaxGaps);
                break;
            case IntervalsUnorderedSource unordered:
                AppendIntervals(text, "near", unordered.Sources);
                AppendSlop(text, unordered.MaxGaps);
                break;
            case IntervalsContainingSource containing:
                AppendIntervals(text, "containing", [containing.Outer, containing.Inner]);
                break;
            case IntervalsContainedBySource contained:
                AppendIntervals(text, "within", [contained.Inner, contained.Outer]);
                break;
            case IntervalsNotContainingSource without:
                AppendIntervals(text, "notcontaining", [without.Outer, without.Inner]);
                break;
            default:
                text.Append(source);
                break;
        }
    }

    private static void AppendIntervals(StringBuilder text, string name, IReadOnlyList<IntervalsSource> sources)
    {
        text.Append(name).Append('(');
        AppendList(text, sources, ", ", static (text, source) => AppendIntervals(text, source));
        text.Append(')');
    }

    #endregion

    #region Parts

    private static void AppendCall(StringBuilder text, string name, params ReadOnlySpan<Query> queries)
    {
        text.Append(name).Append('(');
        for (int i = 0; i < queries.Length && !IsFull(text); i++)
        {
            if (i > 0)
                text.Append(", ");
            Append(text, queries[i]);
        }
        text.Append(')');
    }

    private static void AppendList<T>(StringBuilder text, IReadOnlyList<T> items, string separator, Action<StringBuilder, T> append)
    {
        for (int i = 0; i < items.Count && !IsFull(text); i++)
        {
            if (i > 0)
                text.Append(separator);
            append(text, items[i]);
        }
    }

    private static void AppendSet<T>(StringBuilder text, string field, IReadOnlyList<T> items, Func<T, string> format)
    {
        text.Append(field).Append(":(");
        for (int i = 0; i < items.Count && !IsFull(text); i++)
        {
            if (i > 0)
                text.Append(" OR ");
            text.Append(format(items[i]));
        }
        text.Append(')');
    }

    private static void AppendRange(StringBuilder text, string field, string? lower, string? upper, bool includeLower, bool includeUpper) =>
        text.Append(field).Append(includeLower ? ":[" : ":{").Append(lower ?? "*").Append(" TO ").Append(upper ?? "*").Append(includeUpper ? ']' : '}');

    private static void AppendPlace(StringBuilder text, string field, string shape, params ReadOnlySpan<string> numbers)
    {
        text.Append(field).Append(':').Append(shape).Append('(');
        for (int i = 0; i < numbers.Length; i++)
            text.Append(i == 0 ? string.Empty : ", ").Append(numbers[i]);
        text.Append(')');
    }

    private static void AppendSlop(StringBuilder text, int slop)
    {
        if (slop > 0)
            text.Append('~').Append(Number(slop));
    }

    private static string Number<T>(T value) where T : IFormattable => value.ToString(null, CultureInfo.InvariantCulture);

    private static string? Hex(ReadOnlyMemory<byte>? bytes) => bytes is { } value ? "0x" + Convert.ToHexString(value.Span) : null;

    private static string Hex(byte[] bytes) => "0x" + Convert.ToHexString(bytes);

    #endregion
}
