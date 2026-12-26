namespace Rowles.LeanCorpus.Search.Highlighting;

/// <summary>
/// Flattens a <see cref="Query"/> tree into a per-field map of
/// <c>(term to phrase positions)</c> for use by
/// <see cref="TermVectorHighlighter"/>.
/// </summary>
/// <remarks>
/// Construct once per query then query per field. A prefix, wildcard or
/// fuzzy query is listed with its own text; the highlighter marks the terms
/// it finds.
/// </remarks>
public sealed class FieldQuery
{
    private readonly Dictionary<string, Dictionary<string, HashSet<int>?>> _fieldMap =
        new(StringComparer.Ordinal);
    private readonly List<Phrase> _phrases = [];
    private readonly List<TermPattern> _patterns = [];

    /// <summary>Initialises a new <see cref="FieldQuery"/> by flattening the supplied query tree.</summary>
    /// <param name="query">The query whose terms and phrase positions should be extracted.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="query"/> is <see langword="null"/>.</exception>
    public FieldQuery(Query query)
    {
        ArgumentNullException.ThrowIfNull(query);
        Collect(query);
    }

    /// <summary>All distinct terms that appear in any clause for the given field.</summary>
    public IReadOnlySet<string> GetTerms(string field)
    {
        if (_fieldMap.TryGetValue(field, out var termMap))
            return new HashSet<string>(termMap.Keys, StringComparer.Ordinal);
        return ReadOnlySet.Empty;
    }

    /// <summary>Whether this field has any query clauses.</summary>
    public bool HasField(string field) => _fieldMap.ContainsKey(field);
    /// <summary>
    /// For a phrase clause, the relative positions the term must occupy.
    /// Returns <see langword="null"/> if the term appears only in non-phrase
    /// clauses (any position matches).
    /// </summary>
    public IReadOnlySet<int>? GetPhrasePositions(string field, string term)
    {
        if (_fieldMap.TryGetValue(field, out var termMap) &&
            termMap.TryGetValue(term, out var positions))
        {
            return positions;
        }
        return null;
    }

    /// <summary>All fields referenced by the query.</summary>
    public IEnumerable<string> Fields => _fieldMap.Keys;

    /// <summary>The phrases of the query, in every field.</summary>
    internal IReadOnlyList<Phrase> Phrases => _phrases;

    /// <summary>The queries that stand for every term matching a pattern, in every field.</summary>
    internal IReadOnlyList<TermPattern> Patterns => _patterns;

    #region Internal helpers

    private void Collect(Query query)
    {
        if (TermPattern.IsPattern(query))
            _patterns.Add(new TermPattern(query));
        switch (query)
        {
            case TermQuery tq:
                AddTerm(tq.Field, tq.Term, positions: null);
                break;
            case PhraseQuery pq:
                CollectPhrase(pq);
                break;
            case MultiPhraseQuery mpq:
                CollectMultiPhrase(mpq);
                break;
            case BooleanQuery bq:
                CollectBoolean(bq);
                break;
            case DisjunctionMaxQuery dmq:
                foreach (var d in dmq.Disjuncts)
                    Collect(d);
                break;
            case ConstantScoreQuery csq:
                Collect(csq.Inner);
                break;
            case FunctionScoreQuery fsq:
                Collect(fsq.Inner);
                break;
            case CombinedFieldsQuery cfq:
                foreach (var field in cfq.Fields)
                    foreach (var term in cfq.Terms)
                        AddTerm(field, term, positions: null);
                break;
            case PrefixQuery preQ:
                AddTerm(preQ.Field, preQ.Prefix, positions: null);
                break;
            case FuzzyQuery fzQ:
                AddTerm(fzQ.Field, fzQ.Term, positions: null);
                break;
            case WildcardQuery wcQ:
                AddTerm(wcQ.Field, wcQ.Pattern, positions: null);
                break;
            case TermInSetQuery tisQ:
                foreach (var t in tisQ.Terms)
                    AddTerm(tisQ.Field, t, positions: null);
                break;
            case SynonymQuery synonymQuery:
                foreach (var term in synonymQuery.Terms)
                    AddTerm(synonymQuery.Field, term, positions: null);
                break;
        }
    }

    private void CollectPhrase(PhraseQuery query)
    {
        _phrases.Add(new Phrase([.. query.TermSpan.ToArray().Select(static term => new[] { term })], query.PositionSpan.ToArray(), query.Slop, InOrder: false));
        for (int i = 0; i < query.TermSpan.Length; i++)
            AddTerm(query.Field, query.TermSpan[i], new HashSet<int> { query.PositionSpan[i] });
    }

    private void CollectMultiPhrase(MultiPhraseQuery query)
    {
        var positions = query.Positions;
        var groups = query.TermGroups;
        _phrases.Add(new Phrase([.. groups.Select(static group => group.ToArray())], [.. positions], query.Slop, InOrder: true));
        for (int i = 0; i < groups.Count; i++)
        {
            int pos = positions[i];
            foreach (var term in groups[i])
                AddTerm(query.Field, term, new HashSet<int> { pos });
        }
    }

    private void CollectBoolean(BooleanQuery query)
    {
        foreach (var clause in query.Clauses)
        {
            if (clause.Occur == Occur.MustNot)
                continue;
            Collect(clause.Query);
        }
    }

    private void AddTerm(string field, string term, HashSet<int>? positions)
    {
        if (!_fieldMap.TryGetValue(field, out var termMap))
        {
            termMap = new Dictionary<string, HashSet<int>?>(StringComparer.Ordinal);
            _fieldMap[field] = termMap;
        }

        if (!termMap.TryGetValue(term, out var existing))
            termMap[term] = positions;
        else if (existing is null || positions is null)
            termMap[term] = null; // Any position is good.
        else
            existing.UnionWith(positions);
    }

    /// <summary>One phrase: the terms allowed at each place, where the places are, and how far they may drift apart.</summary>
    /// <summary>The words of a phrase by place. <c>InOrder</c> is for a <see cref="MultiPhraseQuery"/>, whose words never match in reverse.</summary>
    internal sealed record Phrase(string[][] Terms, int[] Positions, int Slop, bool InOrder);
}

/// <summary>Singleton empty <see cref="IReadOnlySet{T}"/> for zero-allocation returns.</summary>
internal static class ReadOnlySet
{
    public static readonly IReadOnlySet<string> Empty = new HashSet<string>();

    #endregion
}
