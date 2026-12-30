using System.Collections.Concurrent;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;

namespace Rowles.LeanCorpus.Search.Highlighting;

/// <summary>
/// Finds the words of a text whose analysed form a query holds. Several threads can use one instance: each call
/// gets its own copy of the analyser, and an analyser that offers no copies is used by one thread at a time.
/// </summary>
internal sealed class HighlightAnalysis(IAnalyser analyser)
{
    private readonly ConcurrentBag<IAnalyser> _copies = [];
    private readonly Lock _gate = new();
    private volatile bool _hasNoCopies = analyser is not IThreadLocalAnalyser;

    /// <summary>Adds the place in the text of every matching word.</summary>
    /// <param name="text">The text to analyse.</param>
    /// <param name="terms">Terms as the index holds them. Case is ignored.</param>
    /// <param name="patterns">Queries that stand for several terms.</param>
    /// <param name="alsoAsWritten">Whether a word also matches when a term is the word as it stands in the text.</param>
    /// <param name="matches">Receives the start and end of each word.</param>
    internal void FindMatches(string text, IReadOnlySet<string> terms, IReadOnlyList<TermPattern> patterns, bool alsoAsWritten, List<(int Start, int End)> matches)
    {
        var lookup = terms is HashSet<string> set && set.Comparer.Equals(StringComparer.OrdinalIgnoreCase)
            ? set
            : new HashSet<string>(terms, StringComparer.OrdinalIgnoreCase);
        var sink = new MatchSink(text, lookup, patterns, alsoAsWritten, matches);

        if (TryTakeCopy() is { } copy)
        {
            copy.Analyse(text, sink);
            // A copy whose call failed is not used again.
            _copies.Add(copy);
            return;
        }

        lock (_gate)
            analyser.Analyse(text, sink);
    }

    private IAnalyser? TryTakeCopy()
    {
        if (_hasNoCopies)
            return null;
        if (_copies.TryTake(out var copy))
            return copy;
        lock (_gate)
        {
            try
            {
                return ((IThreadLocalAnalyser)analyser).CreateThreadLocalAnalyser();
            }
            catch (InvalidOperationException)
            {
                // A part of the analyser, such as a custom tokeniser, does not say how to copy it.
                _hasNoCopies = true;
                return null;
            }
        }
    }

    private sealed class MatchSink(string text, HashSet<string> terms, IReadOnlyList<TermPattern> patterns, bool alsoAsWritten, List<(int Start, int End)> matches) : ISpanTokenSink
    {
        private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _terms = terms.GetAlternateLookup<ReadOnlySpan<char>>();

        public void Add(ReadOnlySpan<char> token, int startOffset, int endOffset, string type = Token.DefaultType, int positionIncrement = 1, byte[]? payload = null)
        {
            if (startOffset < 0 || endOffset <= startOffset || endOffset > text.Length)
                return;
            if (_terms.Contains(token)
                || (alsoAsWritten && _terms.Contains(text.AsSpan(startOffset, endOffset - startOffset)))
                || TermPattern.AnyMatches(patterns, token))
                matches.Add((startOffset, endOffset));
        }
    }
}
