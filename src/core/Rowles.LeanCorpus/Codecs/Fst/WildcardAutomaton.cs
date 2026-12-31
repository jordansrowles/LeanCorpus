namespace Rowles.LeanCorpus.Codecs.Fst;

/// <summary>
/// DFA for wildcard patterns with '*' (any sequence), '?' (exactly one Unicode scalar value) and
/// backslash escapes. Built via NFA-to-DFA subset construction at construction time.
/// Steps over UTF-8 bytes; literals and '?' are expanded to complete UTF-8 sequences.
/// </summary>
public sealed class WildcardAutomaton : IAutomaton
{
    // DFA state transitions: _transitions[state * 256 + byte] = next state
    private readonly int[] _transitions;
    private readonly bool[] _accept;
    private readonly bool[] _canMatch;
    private readonly int _stateCount;

    /// <summary>
    /// Initialises a new <see cref="WildcardAutomaton"/> for the given wildcard pattern.
    /// Constructs the DFA via NFA-to-DFA subset construction at construction time.
    /// </summary>
    /// <param name="pattern">
    /// The wildcard pattern. <c>*</c> matches any sequence of characters, <c>?</c> matches exactly one
    /// Unicode scalar value (one to four UTF-8 bytes), and a backslash makes the next character literal.
    /// </param>
    /// <exception cref="ArgumentException">
    /// The pattern needs more than 65,536 states. A <c>*</c> followed by text and many <c>?</c> doubles them with every
    /// <c>?</c>. Searches match such a pattern term by term instead.
    /// </exception>
    public WildcardAutomaton(string pattern)
        : this(pattern, MaxStates, out bool complete)
    {
        if (!complete)
            throw new ArgumentException($"The wildcard pattern needs more than {MaxStates} states.", nameof(pattern));
    }

    /// <summary>The most states, each of 1 KB, that the public constructor builds.</summary>
    private const int MaxStates = 65_536;

    /// <summary>Builds the automaton, or returns null when it needs more than <paramref name="maxStates"/> states.</summary>
    internal static WildcardAutomaton? TryCreate(string pattern, int maxStates)
    {
        var automaton = new WildcardAutomaton(pattern, maxStates, out bool complete);
        return complete ? automaton : null;
    }

    private WildcardAutomaton(string pattern, int maxStates, out bool complete)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        complete = false;
        _transitions = [];
        _accept = [];
        _canMatch = [];
        var nfa = BuildNfa(pattern, out int acceptState);

        var dfaTransitions = new List<int[]>();
        var dfaAccept = new List<bool>();
        var setToId = new Dictionary<int[], int>(StateSetComparer<int>.Instance);
        var queue = new Queue<int[]>();

        int[] initialSet = EpsilonClosure(nfa, [0], acceptState);
        setToId[initialSet] = 0;
        dfaTransitions.Add(NewTransitionRow());
        dfaAccept.Add(Array.IndexOf(initialSet, acceptState) >= 0);
        queue.Enqueue(initialSet);

        // Neighbouring bytes usually move to the same NFA states. Reusing the previous byte's
        // target skips the closure and lookup without changing which DFA state numbers are assigned.
        var next = new List<int>();
        var previousNext = new List<int>();
        var inNext = new bool[nfa.Count];
        while (queue.Count > 0)
        {
            int[] currentSet = queue.Dequeue();
            int currentDfa = setToId[currentSet];
            int previousDfa = -1;

            for (int b = 0; b < 256; b++)
            {
                next.Clear();
                foreach (int state in currentSet)
                {
                    foreach (var (low, high, target) in nfa[state].Transitions)
                    {
                        if (b >= low && b <= high && !inNext[target])
                        {
                            inNext[target] = true;
                            next.Add(target);
                        }
                    }
                }

                if (next.Count == 0)
                {
                    previousDfa = -1;
                    continue;
                }

                foreach (int target in next)
                    inNext[target] = false;
                next.Sort();

                if (previousDfa >= 0
                    && System.Runtime.InteropServices.CollectionsMarshal.AsSpan(next)
                        .SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(previousNext)))
                {
                    dfaTransitions[currentDfa][b] = previousDfa;
                    continue;
                }

                int[] nextSet = EpsilonClosure(nfa, next, acceptState);
                if (!setToId.TryGetValue(nextSet, out int nextDfa))
                {
                    nextDfa = dfaTransitions.Count;
                    if (nextDfa == maxStates)
                        return;
                    setToId[nextSet] = nextDfa;
                    dfaTransitions.Add(NewTransitionRow());
                    dfaAccept.Add(Array.IndexOf(nextSet, acceptState) >= 0);
                    queue.Enqueue(nextSet);
                }

                dfaTransitions[currentDfa][b] = nextDfa;
                previousDfa = nextDfa;
                previousNext.Clear();
                previousNext.AddRange(next);
            }
        }

        _stateCount = dfaTransitions.Count;
        _transitions = new int[_stateCount * 256];
        _accept = dfaAccept.ToArray();
        _canMatch = new bool[_stateCount];

        for (int s = 0; s < _stateCount; s++)
        {
            Array.Copy(dfaTransitions[s], 0, _transitions, s * 256, 256);
        }

        // Compute canMatch via backward reachability from accept states
        ComputeCanMatch();
        complete = true;
    }

    private sealed class NfaState
    {
        public List<(int Low, int High, int Target)> Transitions { get; } = [];
        public List<int> Epsilon { get; } = [];
    }

    /// <summary>
    /// Builds a byte-level NFA from the shared pattern interpretation. Literal runs are encoded as whole
    /// UTF-8 sequences, so supplementary characters keep their real four-byte encoding. <c>?</c> consumes
    /// one complete UTF-8 sequence; <c>*</c> may consume any bytes, because every following element
    /// must start on a lead byte and stored terms are valid UTF-8.
    /// </summary>
    private static List<NfaState> BuildNfa(string pattern, out int acceptState)
    {
        var nfa = new List<NfaState> { new() };
        int current = 0;

        int Add()
        {
            nfa.Add(new NfaState());
            return nfa.Count - 1;
        }

        foreach (var token in WildcardPattern.Tokenise(pattern))
        {
            switch (token.Kind)
            {
                case WildcardPattern.TokenKind.Literal:
                    foreach (byte value in WildcardPattern.EncodeLiteral(token.Literal))
                    {
                        int target = Add();
                        nfa[current].Transitions.Add((value, value, target));
                        current = target;
                    }
                    break;
                case WildcardPattern.TokenKind.AnySequence:
                {
                    int loop = Add();
                    int after = Add();
                    nfa[current].Epsilon.Add(loop);
                    nfa[loop].Transitions.Add((0x00, 0xFF, loop));
                    nfa[loop].Epsilon.Add(after);
                    current = after;
                    break;
                }
                case WildcardPattern.TokenKind.AnyScalar:
                {
                    int after = Add();
                    int oneMore = Add();
                    int twoMore = Add();
                    int threeMore = Add();
                    nfa[current].Transitions.Add((0x00, 0x7F, after));
                    nfa[current].Transitions.Add((0xC0, 0xDF, oneMore));
                    nfa[current].Transitions.Add((0xE0, 0xEF, twoMore));
                    nfa[current].Transitions.Add((0xF0, 0xF7, threeMore));
                    nfa[threeMore].Transitions.Add((0x80, 0xBF, twoMore));
                    nfa[twoMore].Transitions.Add((0x80, 0xBF, oneMore));
                    nfa[oneMore].Transitions.Add((0x80, 0xBF, after));
                    current = after;
                    break;
                }
            }
        }

        acceptState = current;
        return nfa;
    }

    /// <summary>
    /// Expands epsilon moves, then keeps only states that consume bytes or accept. States with only
    /// epsilon moves add nothing once expanded; leaving them out lets equivalent sets share one DFA
    /// state, so a trailing <c>*</c> reaches its self-looping sink as soon as the literal prefix ends.
    /// </summary>
    private static int[] EpsilonClosure(List<NfaState> nfa, IEnumerable<int> states, int acceptState)
    {
        var closure = new HashSet<int>(states);
        var pending = new Stack<int>(closure);
        while (pending.Count > 0)
        {
            foreach (int target in nfa[pending.Pop()].Epsilon)
            {
                if (closure.Add(target))
                    pending.Push(target);
            }
        }

        var result = new SortedSet<int>();
        foreach (int state in closure)
        {
            if (state == acceptState || nfa[state].Transitions.Count > 0)
                result.Add(state);
        }

        return [.. result];
    }

    private static int[] NewTransitionRow()
    {
        var row = new int[256];
        Array.Fill(row, -1);
        return row;
    }

    private void ComputeCanMatch()
        => FSTAutomaton.ComputeCanMatch(_stateCount, _accept, _transitions, _canMatch);

    /// <inheritdoc/>
    public int Start => 0;

    /// <inheritdoc/>
    public int Step(int state, byte input)
    {
        if (state < 0 || state >= _stateCount) return -1;
        return _transitions[state * 256 + input];
    }

    /// <inheritdoc/>
    public bool IsAccept(int state) => state >= 0 && state < _stateCount && _accept[state];

    /// <inheritdoc/>
    public bool CanMatch(int state) => state >= 0 && state < _stateCount && _canMatch[state];

    /// <inheritdoc/>
    public bool IsSink(int state)
    {
        if (state < 0 || state >= _stateCount)
            return false;

        // A sink accepts every possible suffix, so callers may collect a whole subtree without stepping.
        // That holds only for an accepting state whose every byte returns to itself: a rejected byte or
        // a move to another state, even an accepting one, means some longer suffix can be rejected.
        if (!_accept[state]) return false;

        int baseOffset = state * 256;
        for (int b = 0; b < 256; b++)
        {
            if (_transitions[baseOffset + b] != state)
                return false;
        }

        return true;
    }
}
