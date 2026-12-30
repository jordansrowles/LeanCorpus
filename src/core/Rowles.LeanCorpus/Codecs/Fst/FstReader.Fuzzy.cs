using System.Buffers;
using System.Runtime.CompilerServices;

namespace Rowles.LeanCorpus.Codecs.Fst;

public sealed partial class FstReader
{
    /// <summary>
    /// Finds the keys that start with <paramref name="qualifier"/> and go on with a word that the automaton accepts, and
    /// offers them to <paramref name="nearest"/> in order. Branches without a word that could still be kept are left out.
    /// </summary>
    internal void CollectNearest(LevenshteinAutomaton automaton, ReadOnlySpan<byte> qualifier, NearestTerms nearest)
    {
        if (_count == 0 || _rootAddress == NoAddress) return;

        var nodes = Nodes;
        long nodeAddr = _rootAddress;
        long output = 0;
        for (int i = 0; i < qualifier.Length; i++)
        {
            if (!TryFollowArc(nodes, nodeAddr, qualifier[i], out long target, out long arcOutput, out _, out _))
                return;
            output += arcOutput;
            if (target == NoAddress)
            {
                if (i == qualifier.Length - 1 && automaton.IsAccept(automaton.Start))
                    nearest.Add(qualifier, output, automaton.MinDistance(automaton.Start));
                return;
            }

            nodeAddr = target;
        }

        int state = automaton.Start;
        if (TryGetFinalOutput(nodes, nodeAddr, out long startFinal) && automaton.IsAccept(state))
            nearest.Add(qualifier, output + startFinal, automaton.MinDistance(state));

        int cursor = FirstRealArcOffset(nodes, nodeAddr);
        if (cursor < 0) return;

        Span<byte> key = stackalloc byte[MaxStackKey];
        byte[]? rented = null;
        EnsureKeyCapacity(ref key, ref rented, qualifier.Length + 1);
        qualifier.CopyTo(key);
        int keyLength = qualifier.Length;
        var pending = new PendingNodes();
        try
        {
            while (true)
            {
                // Most arcs lead nowhere, so only the others are read in full.
                if (cursor + 1 >= nodes.Length)
                    throw Damaged();
                byte flags = nodes[cursor];
                byte label = nodes[cursor + 1];
                cursor += 2;
                int next = automaton.StepInOrder(state, label);
                bool isLast = (flags & FlagIsLastArc) != 0 || next == LevenshteinAutomaton.DeadFromHere;
                if (next < 0 || (nearest.EditsToBeat <= automaton.MaxEdits && automaton.FewestEdits(next) >= nearest.EditsToBeat))
                {
                    if (!isLast)
                        SkipNumbers(nodes, ref cursor, flags);
                }
                else
                {
                    long target = (flags & FlagHasTarget) != 0 ? ReadNumber(nodes, ref cursor) : NoAddress;
                    long childOutput = (flags & FlagHasOutput) != 0 ? output + ReadNumber(nodes, ref cursor) : output;
                    EnsureKeyCapacity(ref key, ref rented, keyLength + 1);
                    key[keyLength] = label;
                    if (target != NoAddress)
                    {
                        long childAddr = EarlierNode(target, nodeAddr);
                        if (automaton.IsAccept(next) && TryGetFinalOutput(nodes, childAddr, out long childFinal))
                            nearest.Add(key[..(keyLength + 1)], childOutput + childFinal, automaton.MinDistance(next));
                        if (FirstRealArcOffset(nodes, childAddr) is >= 0 and int childCursor)
                        {
                            if (!isLast)
                                pending.Push(new PendingNode(nodeAddr, output, cursor, state, keyLength));
                            (nodeAddr, output, cursor, state) = (childAddr, childOutput, childCursor, next);
                            keyLength++;
                            continue;
                        }
                    }
                    else if (automaton.IsAccept(next))
                    {
                        nearest.Add(key[..(keyLength + 1)], childOutput, automaton.MinDistance(next));
                    }
                }

                if (!isLast) continue;
                if (!pending.TryPop(out var node)) return;
                (nodeAddr, output, cursor, state, keyLength) = (node.Address, node.Output, node.Cursor, node.State, node.KeyLength);
            }
        }
        finally
        {
            pending.Dispose();
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Reads the target or the output of an arc.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ReadNumber(ReadOnlySpan<byte> nodes, ref int cursor)
    {
        if ((uint)cursor < (uint)nodes.Length && nodes[cursor] < 0x80)
            return nodes[cursor++];
        return FstBuilder.TryReadVarInt(nodes, ref cursor, nodes.Length, out long value) ? value : throw Damaged();
    }

    /// <summary>Moves past the target and the output of an arc, if it has them.</summary>
    private static void SkipNumbers(ReadOnlySpan<byte> nodes, ref int cursor, byte flags)
    {
        int numbers = ((flags & FlagHasTarget) != 0 ? 1 : 0) + ((flags & FlagHasOutput) != 0 ? 1 : 0);
        while (numbers > 0)
        {
            if ((uint)cursor >= (uint)nodes.Length)
                throw Damaged();
            if (nodes[cursor++] < 0x80)
                numbers--;
        }
    }

    private static InvalidDataException Damaged() => new("The term dictionary is damaged: a node goes on after the end of the file.");
}
