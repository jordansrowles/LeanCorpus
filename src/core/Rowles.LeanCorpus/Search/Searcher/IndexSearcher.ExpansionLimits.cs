using Rowles.LeanCorpus.Search.Queries;

namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    // Validate all segments before collecting or streaming results. Immutable dictionaries
    // then keep every existing scoring and span fast path inside this admission bound.
    private void ValidateExpansionLimits(Query query, Action? checkResources = null)
        => query.Visit(new ExpansionLimitVisitor(this, checkResources));

    /// <summary>
    /// The query that runs in place of a leaf: what it rewrites to, or the approximation of the weight of a query
    /// from outside the library (ADR013). Null when the leaf runs as it is.
    /// </summary>
    private Query? GetExecutedForm(Query query)
    {
        var rewritten = RewriteQuery(query);
        if (!ReferenceEquals(rewritten, query))
            return rewritten;

        return query.GetType().Assembly != typeof(Query).Assembly
            && query.CreateWeight(this) is { } weight
            && !ReferenceEquals(weight.Approximation, query)
                ? weight.Approximation
                : null;
    }

    private Dictionary<(string Field, string Term), int>? PrecomputeWithResourceChecks(
        Query query, SearchOptions options, System.Diagnostics.Stopwatch stopwatch,
        long? deadlineTicks, CancellationToken additionalCancellation = default)
    {
        try
        {
            return PrecomputeGlobalDocFreqsForSearch(query, () =>
            {
                additionalCancellation.ThrowIfCancellationRequested();
                if (options.CancellationToken.IsCancellationRequested ||
                    (deadlineTicks.HasValue && stopwatch.ElapsedTicks > deadlineTicks.Value))
                    throw new ExpansionAdmissionInterruptedException();
            });
        }
        catch (ExpansionAdmissionInterruptedException)
        {
            return null;
        }
    }

    private bool TryValidateExpansionLimitsWithResourceChecks(
        Query query, SearchOptions options, System.Diagnostics.Stopwatch stopwatch, long? deadlineTicks)
    {
        try
        {
            ValidateExpansionLimits(query, () =>
            {
                if (options.CancellationToken.IsCancellationRequested ||
                    (deadlineTicks.HasValue && stopwatch.ElapsedTicks > deadlineTicks.Value))
                    throw new ExpansionAdmissionInterruptedException();
            });
            return true;
        }
        catch (ExpansionAdmissionInterruptedException)
        {
            return false;
        }
    }

    private sealed class ExpansionAdmissionInterruptedException : Exception;

    private sealed class ExpansionLimitVisitor(IndexSearcher searcher, Action? checkResources) : QueryVisitor
    {
        private readonly HashSet<Query> _validated = new(ReferenceEqualityComparer.Instance);

        public override void VisitLeaf(Query query)
        {
            int? maximum = query switch
            {
                WildcardQuery wildcard => wildcard.MaximumExpansions,
                PrefixQuery prefix => prefix.MaximumExpansions,
                RegexpQuery regexp => regexp.MaximumExpansions,
                _ => null
            };
            if (!_validated.Add(query)) return;
            if (maximum is not int limit)
            {
                searcher.GetExecutedForm(query)?.Visit(this);
                return;
            }

            var budget = new MultiTermExpansionBudget(limit);
            var context = searcher.CurrentMultiTermExpansionContext;
            foreach (var reader in searcher._readers)
            {
                checkResources?.Invoke();
                var terms = new List<(string Term, long Offset)>();
                // The budget still rejects the first distinct term past the limit, before any results.
                reader.VisitMatchingTerms(query.Field,
                    (query as PrefixQuery)?.Prefix,
                    (query as WildcardQuery)?.Pattern,
                    (query as RegexpQuery)?.CompiledRegex,
                    (term, offset) =>
                    {
                        budget.Admit(term);
                        terms.Add((term, offset));
                    },
                    checkResources);
                // Verified, complete matches for this reader: statistics and execution reuse them.
                context?.Store(query, reader, terms);
            }
        }
    }
}
