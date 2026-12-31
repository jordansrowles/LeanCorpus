using System.Text;

namespace Rowles.LeanCorpus.Codecs.Fst;

/// <summary>
/// Accepts every word within a number of edits of a term. An edit adds, removes or changes one letter, or swaps two that
/// are next to each other. A letter is a Unicode character (a scalar value), however many bytes it takes in UTF-8.
/// </summary>
/// <remarks>
/// The automaton reads UTF-8 bytes. Between the bytes of one letter it is in a state that accepts nothing.
/// An instance can be shared between threads.
/// </remarks>
public sealed partial class LevenshteinAutomaton : IAutomaton
{
    private const int Dead = -1;

    /// <summary>What <see cref="StepInOrder"/> returns when neither this byte nor a higher one leads anywhere.</summary>
    internal const int DeadFromHere = -2;

    // States are numbered in this order:
    // - one for each row of the edit distance table, at the end of a letter;
    // - the same again three times, for a letter that is not special in that position, with one, two or three bytes to go;
    // - one for each start of a special letter: one that leads somewhere else than most letters do.
    private readonly int _letterStates;
    private readonly int _stateCount;
    private readonly int[] _distances;
    private readonly int[] _fewestEdits;

    // For the first and the last group: the bytes that lead somewhere special, in order, and where every other byte leads.
    private readonly int[] _offsets;
    private readonly byte[] _bytes;
    private readonly int[] _targets;
    private readonly int[] _otherTargets;

    /// <summary>
    /// Initialises a new <see cref="LevenshteinAutomaton"/> for the given term and maximum edit distance.
    /// </summary>
    /// <param name="term">The reference term string.</param>
    /// <param name="maxEdits">The maximum allowed Levenshtein distance (typically 1 or 2).</param>
    public LevenshteinAutomaton(string term, int maxEdits)
        : this(ReadLetters(term), maxEdits) { }

    /// <summary>
    /// Initialises a new <see cref="LevenshteinAutomaton"/> from the UTF-8 bytes of the term.
    /// </summary>
    /// <param name="termUtf8">The reference term in UTF-8. Bytes that are not valid UTF-8 count as U+FFFD.</param>
    /// <param name="maxEdits">The maximum allowed Levenshtein distance (typically 1 or 2).</param>
    public LevenshteinAutomaton(ReadOnlySpan<byte> termUtf8, int maxEdits)
        : this(ReadLetters(termUtf8), maxEdits) { }

    private LevenshteinAutomaton(int[] letters, int maxEdits)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxEdits);
        MaxEdits = maxEdits;
        var compiler = new Compiler(letters, maxEdits);
        compiler.Compile();
        _letterStates = compiler.StateCount;
        _distances = compiler.Distances.ToArray();
        _fewestEdits = compiler.FewestEdits.ToArray();
        (_offsets, _bytes, _targets, _otherTargets) = compiler.BuildTables();
        _stateCount = (3 * _letterStates) + _otherTargets.Length;
    }

    /// <summary>Maximum edit distance the automaton was constructed with.</summary>
    public int MaxEdits { get; }

    /// <inheritdoc/>
    public int Start => 0;

    /// <inheritdoc/>
    public int Step(int state, byte input)
        => (uint)state < (uint)_stateCount ? Math.Max(StepInOrder(state, input), Dead) : Dead;

    /// <summary>
    /// Returns the next state as <see cref="Step"/> does, for a caller that tries bytes in ascending order: it is
    /// <see cref="DeadFromHere"/> when the caller can stop. The state must be one that can match.
    /// </summary>
    internal int StepInOrder(int state, byte input)
    {
        int letterStates = _letterStates;
        int row = state;
        if (state >= letterStates)
        {
            if (state < 4 * letterStates)
                return state - letterStates;
            row = state - (3 * letterStates);
        }

        int i = _offsets[row];
        int end = _offsets[row + 1];
        byte[] bytes = _bytes;
        for (; i < end; i++)
        {
            byte value = bytes[i];
            if (value == input)
                return _targets[i];
            if (value > input)
                break;
        }

        int other = _otherTargets[row];
        if (other < 0)
            return i == end ? DeadFromHere : Dead;
        if (input < 0x80 || row != state)
            return other;
        return other + (letterStates * (input < 0xE0 ? 1 : input < 0xF0 ? 2 : 3));
    }

    /// <inheritdoc/>
    public bool IsAccept(int state) => (uint)state < (uint)_letterStates && _distances[state] <= MaxEdits;

    /// <inheritdoc/>
    public bool CanMatch(int state) => (uint)state < (uint)_stateCount;

    /// <summary>
    /// Returns the edit distance between the term and the word that led to this state, or <see cref="int.MaxValue"/>
    /// when the state does not accept the word.
    /// </summary>
    public int MinDistance(int state) => IsAccept(state) ? _distances[state] : int.MaxValue;

    /// <summary>Returns a number of edits that every word reached through this state has at least.</summary>
    internal int FewestEdits(int state)
        => state < 4 * _letterStates ? _fewestEdits[state < _letterStates ? state : state % _letterStates] : 0;

    private static int[] ReadLetters(string term)
    {
        ArgumentNullException.ThrowIfNull(term);
        var letters = new int[term.Length];
        int count = 0;
        foreach (Rune letter in term.EnumerateRunes())
            letters[count++] = letter.Value;
        return count == letters.Length ? letters : letters[..count];
    }

    private static int[] ReadLetters(ReadOnlySpan<byte> termUtf8)
    {
        var letters = new int[termUtf8.Length];
        int count = 0;
        while (!termUtf8.IsEmpty)
        {
            Rune.DecodeFromUtf8(termUtf8, out Rune letter, out int length);
            letters[count++] = letter.Value;
            termUtf8 = termUtf8[length..];
        }

        return letters[..count];
    }
}
