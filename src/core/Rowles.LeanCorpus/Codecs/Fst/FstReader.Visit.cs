using System.Buffers;

namespace Rowles.LeanCorpus.Codecs.Fst;

/// <summary>Takes the keys that a walk over a dictionary finds, in the order of the dictionary.</summary>
internal interface IFstVisitor
{
    /// <summary>Takes one key. Its bytes are only valid during the call.</summary>
    void Visit(ReadOnlySpan<byte> key, long output, int finalState);
}

/// <summary>Accepts every key, so that a walk over a prefix needs no automaton.</summary>
internal readonly struct AnyKeyAutomaton : IAutomaton
{
    public int Start => 0;
    public int Step(int state, byte input) => 0;
    public bool IsAccept(int state) => true;
    public bool CanMatch(int state) => true;
}

/// <summary>Calls the automaton by its own type, so that the steps for each byte are compiled into the walk.</summary>
internal readonly struct WildcardSteps(WildcardAutomaton automaton) : IAutomaton
{
    public int Start => automaton.Start;
    public int Step(int state, byte input) => automaton.Step(state, input);
    public bool IsAccept(int state) => automaton.IsAccept(state);
    public bool CanMatch(int state) => automaton.CanMatch(state);
}

/// <inheritdoc cref="WildcardSteps"/>
internal readonly struct LevenshteinSteps(LevenshteinAutomaton automaton) : IAutomaton
{
    public int Start => automaton.Start;
    public int Step(int state, byte input) => automaton.Step(state, input);
    public bool IsAccept(int state) => automaton.IsAccept(state);
    public bool CanMatch(int state) => automaton.CanMatch(state);
}

public sealed partial class FstReader
{
    /// <summary>
    /// Gives a visitor every key that starts with <paramref name="qualifier"/> and whose remainder the automaton accepts.
    /// Does the same as <see cref="IntersectAutomaton(IAutomaton, ReadOnlySpan{byte})"/> without an iterator, which copies
    /// its position for every byte of every key.
    /// </summary>
    internal void Visit<TAutomaton, TVisitor>(TAutomaton automaton, ReadOnlySpan<byte> qualifier, ref TVisitor visitor)
        where TAutomaton : IAutomaton
        where TVisitor : struct, IFstVisitor
    {
        if (_count == 0 || _rootAddress == NoAddress) return;

        var nodes = Nodes;
        int state = automaton.Start;
        long nodeAddr = _rootAddress;
        long accumulated = 0;
        for (int i = 0; i < qualifier.Length; i++)
        {
            if (!TryFollowArc(nodes, nodeAddr, qualifier[i], out long target, out long arcOutput, out _, out _))
                return;
            accumulated += arcOutput;
            if (target == NoAddress)
            {
                if (i == qualifier.Length - 1 && automaton.IsAccept(state))
                    visitor.Visit(qualifier, accumulated, state);
                return;
            }
            nodeAddr = target;
        }

        if (!automaton.CanMatch(state)) return;
        if (automaton.IsAccept(state) && TryGetFinalOutput(nodes, nodeAddr, out long startFinal))
            visitor.Visit(qualifier, accumulated + startFinal, state);

        int cursor = FirstRealArcOffset(nodes, nodeAddr);
        if (cursor < 0) return;

        Span<byte> keyBuf = stackalloc byte[256];
        byte[]? rented = null;
        var pending = new PendingNodes();
        try
        {
            EnsureKeyCapacity(ref keyBuf, ref rented, qualifier.Length);
            qualifier.CopyTo(keyBuf);
            int keyLen = qualifier.Length;
            while (true)
            {
                var arc = DecodeArc(nodes, ref cursor);
                int nextState = automaton.Step(state, arc.Label);
                if (automaton.CanMatch(nextState))
                {
                    if (keyLen == keyBuf.Length)
                        EnsureKeyCapacity(ref keyBuf, ref rented, keyLen + 1);
                    keyBuf[keyLen] = arc.Label;
                    long childOutput = accumulated + arc.Output;
                    if (arc.HasTarget)
                    {
                        long childAddr = EarlierNode(arc.Target, nodeAddr);
                        if (automaton.IsAccept(nextState) && TryGetFinalOutput(nodes, childAddr, out long childFinal))
                            visitor.Visit(keyBuf[..(keyLen + 1)], childOutput + childFinal, nextState);
                        if (FirstRealArcOffset(nodes, childAddr) is >= 0 and int childCursor)
                        {
                            if (!arc.IsLastArc)
                                pending.Push(new PendingNode(nodeAddr, accumulated, cursor, state, keyLen));
                            (nodeAddr, accumulated, cursor, state, keyLen) = (childAddr, childOutput, childCursor, nextState, keyLen + 1);
                            continue;
                        }
                    }
                    else if (automaton.IsAccept(nextState))
                    {
                        visitor.Visit(keyBuf[..(keyLen + 1)], childOutput, nextState);
                    }
                }

                if (!arc.IsLastArc) continue;
                if (!pending.TryPop(out var node)) return;
                (nodeAddr, accumulated, cursor, state, keyLen) = (node.Address, node.Output, node.Cursor, node.State, node.KeyLength);
            }
        }
        finally
        {
            pending.Dispose();
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
