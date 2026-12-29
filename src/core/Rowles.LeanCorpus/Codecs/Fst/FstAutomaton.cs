using Rowles.LeanCorpus.Codecs.TermDictionary;
namespace Rowles.LeanCorpus.Codecs.Fst;

/// <summary>
/// Interface for deterministic finite automata used with term dictionary intersection.
/// States are represented as integers. State -1 is the dead/reject state.
/// </summary>
public interface IAutomaton
{
    /// <summary>Initial state of the automaton.</summary>
    int Start { get; }

    /// <summary>Transition function: returns next state given current state and input byte, or -1 if no transition.</summary>
    int Step(int state, byte input);

    /// <summary>Returns true if the given state is an accepting state.</summary>
    bool IsAccept(int state);

    /// <summary>
    /// Returns true if the automaton could potentially accept any string
    /// starting from the given state. Used for early pruning during intersection.
    /// Returns false only if the state is dead (no path to any accept state).
    /// </summary>
    bool CanMatch(int state);

    /// <summary>
    /// Returns true if the given state accepts every possible byte sequence
    /// (i.e. all 256 transitions lead to an accept state or a self-sink).
    /// Used by the FST reader to skip automaton calls and switch to
    /// a simple output-collection traversal when the automaton is fully permissive.
    /// </summary>
    bool IsSink(int state) => false;
}

/// <summary>Compares automaton state sets by content.</summary>
internal sealed class StateSetComparer<T> : IEqualityComparer<T[]>
    where T : IEquatable<T>
{
    internal static readonly StateSetComparer<T> Instance = new();

    public bool Equals(T[]? first, T[]? second)
        => ReferenceEquals(first, second)
            || (first is not null && second is not null && first.AsSpan().SequenceEqual(second));

    public int GetHashCode(T[] states)
    {
        var hash = new HashCode();
        foreach (T state in states)
            hash.Add(state);
        return hash.ToHashCode();
    }
}

/// <summary>
/// Provides automaton intersection with the term dictionary.
/// Walks sorted terms while simultaneously advancing the automaton,
/// pruning branches where <see cref="IAutomaton.CanMatch"/> returns false.
/// </summary>
internal static class FSTAutomaton
{
    /// <summary>
    /// Marks every state from which an accept state is reachable, by fixed-point iteration over a
    /// dense 256-way transition table (-1 for no transition).
    /// </summary>
    internal static void ComputeCanMatch(int stateCount, bool[] accept, int[] transitions, bool[] canMatch)
    {
        for (int s = 0; s < stateCount; s++)
            canMatch[s] = accept[s];

        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int s = 0; s < stateCount; s++)
            {
                if (canMatch[s]) continue;
                for (int b = 0; b < 256; b++)
                {
                    int next = transitions[s * 256 + b];
                    if (next >= 0 && canMatch[next])
                    {
                        canMatch[s] = true;
                        changed = true;
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Intersects the term dictionary with the automaton, returning all matching terms.
    /// The automaton operates on the bare term bytes (after the fieldPrefix).
    /// </summary>
    public static List<(string Term, long Offset)> Intersect(
        TermDictionaryReader reader, string fieldPrefix, IAutomaton automaton)
    {
        return reader.IntersectAutomaton(fieldPrefix, automaton);
    }
}
