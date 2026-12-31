using System.Text;
using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Codecs.Fst;

namespace Rowles.LeanCorpus.Codecs.TermDictionary;

// What is done with the terms that a walk over the dictionary finds.
internal sealed partial class TermDictionaryReader
{
    /// <summary>Keeps every term.</summary>
    private readonly struct TermCollector(List<(string, long)> results) : IFstVisitor
    {
        public void Visit(ReadOnlySpan<byte> key, long output, int finalState)
            => results.Add((Encoding.UTF8.GetString(key), output));
    }

    /// <summary>Hands on every term that a test accepts. The test gets the term without its field.</summary>
    private struct TermFilter(int fieldBytes, TermTest? accepts, Action<string, long> admit, Action? checkResources) : IFstVisitor
    {
        private char[] _chars = [];

        public void Visit(ReadOnlySpan<byte> key, long output, int finalState)
        {
            checkResources?.Invoke();
            if (accepts is null || accepts(Decode(key[fieldBytes..])))
                admit(Encoding.UTF8.GetString(key), output);
        }

        // Most terms fail the test, and need no string of their own.
        private ReadOnlySpan<char> Decode(ReadOnlySpan<byte> term)
        {
            // A character takes at least one byte.
            if (_chars.Length < term.Length)
                _chars = new char[Math.Max(64, term.Length * 2)];
            return _chars.AsSpan(0, Encoding.UTF8.GetChars(term, _chars));
        }
    }

    private delegate bool TermTest(ReadOnlySpan<char> term);

    /// <summary>Keeps the terms that are closest to the one searched for.</summary>
    private struct FuzzyCollector(LevenshteinAutomaton automaton, int maxEdits, int maxExpansions) : IFstVisitor
    {
        internal PriorityQueue<FuzzyCandidate, FuzzyCandidatePriority> Best { get; } = new(FuzzyCandidatePriorityComparer.WorstFirst);

        internal int MatchCount { get; private set; }

        public void Visit(ReadOnlySpan<byte> key, long output, int finalState)
        {
            int distance = automaton.MinDistance(finalState);
            if (distance > maxEdits) return;

            MatchCount++;
            if (maxExpansions <= 0) return;

            if (Best.Count >= maxExpansions)
            {
                // Terms come in order, so at the same distance the earlier one stays.
                if (Best.TryPeek(out _, out FuzzyCandidatePriority worst) && distance >= worst.Distance) return;
                Best.Dequeue();
            }

            byte[] term = key.ToArray();
            Best.Enqueue(new FuzzyCandidate(term, output, distance), new FuzzyCandidatePriority(distance, term));
        }
    }

    private void VisitTerms(ReadOnlySpan<byte> prefix, int fieldBytes, TermTest? accepts, Action<string, long> admit, Action? checkResources)
    {
        var filter = new TermFilter(fieldBytes, accepts, admit, checkResources);
        _fst.Visit(default(AnyKeyAutomaton), prefix, ref filter);
    }

    private static TermTest PatternTest(string pattern) => term => WildcardPattern.Matches(term, pattern);

    private static TermTest RegexTest(Regex regex) => regex.IsMatch;

    private static TermTest RangeTest(string? lower, string? upper, bool includeLower, bool includeUpper) => term =>
    {
        if (lower is not null && term.SequenceCompareTo(lower) is var fromLower && (fromLower < 0 || fromLower == 0 && !includeLower))
            return false;
        return upper is null || term.SequenceCompareTo(upper) is var fromUpper && (fromUpper < 0 || fromUpper == 0 && includeUpper);
    };
}
