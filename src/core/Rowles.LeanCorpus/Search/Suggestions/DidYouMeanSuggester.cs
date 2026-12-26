using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Rowles.LeanCorpus.Search.Suggestions;

/// <summary>
/// "Did you mean?" spelling correction. Delegates to <see cref="SpellIndex"/>
/// which finds every term within the edit distance, then scores by
/// docFreq / (1 + editDistance).
/// The <see cref="SpellIndex"/> is cached per searcher/field pair and released
/// when the <see cref="Searcher.IndexSearcher"/> is collected.
/// </summary>
public static class DidYouMeanSuggester
{
    private static readonly ConditionalWeakTable<Searcher.IndexSearcher, ConcurrentDictionary<string, Lazy<SpellIndex>>> _cache = new();

    /// <summary>
    /// Suggests corrections for <paramref name="queryTerm"/> in the given <paramref name="field"/>.
    /// The underlying <see cref="SpellIndex"/> is built once per searcher/field pair and cached
    /// for subsequent calls. For explicit control over the index lifecycle, use
    /// <see cref="Suggest(SpellIndex, string, int, int)"/> with a manually built index.
    /// </summary>
    public static List<Suggestion> Suggest(
        Searcher.IndexSearcher searcher,
        string field,
        string queryTerm,
        int maxEdits = 2,
        int topN = 5)
    {
        ArgumentNullException.ThrowIfNull(searcher);
        ArgumentException.ThrowIfNullOrEmpty(field);
        ArgumentException.ThrowIfNullOrEmpty(queryTerm);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topN);

        var fieldCache = _cache.GetOrCreateValue(searcher);
        // Searches that ask at the same time wait for one index instead of each building it.
        var cached = fieldCache.GetOrAdd(field, static (name, source) => new Lazy<SpellIndex>(() => SpellIndex.Build(source, name)), searcher);
        SpellIndex? index = null;
        try
        {
            index = cached.Value;
        }
        finally
        {
            // Nothing is kept for a field without terms, whose name may come from outside, or after a failure.
            if (index is null or { TermCount: 0 })
                fieldCache.TryRemove(KeyValuePair.Create(field, cached));
        }

        return index.Suggest(queryTerm, maxEdits, topN);
    }

    /// <summary>
    /// Suggests corrections using a pre-built <see cref="SpellIndex"/>.
    /// Use this overload when issuing multiple suggestions against the same index
    /// to avoid rebuilding it on every call.
    /// </summary>
    public static List<Suggestion> Suggest(
        SpellIndex index,
        string queryTerm,
        int maxEdits = 2,
        int topN = 5)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentException.ThrowIfNullOrEmpty(queryTerm);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topN);

        return index.Suggest(queryTerm, maxEdits, topN);
    }

    /// <summary>How many fields of a searcher have their index kept.</summary>
    internal static int CachedFieldCount(Searcher.IndexSearcher searcher)
        => _cache.TryGetValue(searcher, out var fields) ? fields.Count : 0;
}
