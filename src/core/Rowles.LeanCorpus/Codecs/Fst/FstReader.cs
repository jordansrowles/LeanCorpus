using System.Runtime.CompilerServices;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Codecs.Fst;

/// <summary>
/// Reads a minimal acyclic FST serialised by <see cref="FstBuilder"/> (FST1 format).
///
/// <para>Provides arc-walk lookup (O(key length)), prefix enumeration (DFS over shared-prefix
/// sub-graphs), and intersection with an arbitrary <see cref="IAutomaton"/> for prefix,
/// wildcard, and Levenshtein queries — all without materialising the full key set.</para>
///
/// <para>The serialised blob layout is the one documented on <see cref="FstBuilder"/>:</para>
/// <code>
/// [magic "FST1" 4B][rootAddress VarInt][keyCount VarInt][node data...]
/// </code>
/// <para>Arc addresses produced by the builder are offsets into the node-data section
/// (the bytes following the header), not into the whole blob. The reader keeps the node
/// section in <see cref="Nodes"/> so addresses index it directly.</para>
/// </summary>
public sealed class FstReader
{
    private const long NoAddress = -1L;
    private const byte FlagIsFinal = FstBuilder.FlagIsFinal;
    private const byte FlagIsLastArc = FstBuilder.FlagIsLastArc;
    private const byte FlagHasOutput = FstBuilder.FlagHasOutput;
    private const byte FlagHasTarget = FstBuilder.FlagHasTarget;

    private const int MaxStackKey = 256;
    private readonly byte[]? _blob;
    private readonly IndexInput? _input;
    // Where the node data starts in the blob or input, and its length.
    private readonly long _start;
    private readonly int _length;
    private readonly long _rootAddress;
    private readonly long _count;

    private FstReader(byte[]? blob, IndexInput? input, long start, int length, long rootAddress, long count)
    {
        _blob = blob;
        _input = input;
        _start = start;
        _length = length;
        _rootAddress = rootAddress;
        _count = count;
    }

    /// <summary>The node data. With a mapped file the caller must hold what keeps the file mapped (ADR027).</summary>
    private ReadOnlySpan<byte> Nodes
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if (_blob is not null)
                return _blob.AsSpan((int)_start, _length);
            long position = _start;
            return _input!.BorrowSpan(_length, ref position);
        }
    }

    /// <summary>Number of keys stored in the FST.</summary>
    public long Count => _count;

    /// <summary>True when the FST has no keys.</summary>
    public bool IsEmpty => _count == 0;

    internal PrefixCursor CreatePrefixCursor() => new(this);

    /// <summary>Open an FST from a complete serialised blob produced by <see cref="FstBuilder.Finish"/>.</summary>
    public static FstReader Open(byte[] blob)
    {
        if (blob is null) throw new ArgumentNullException(nameof(blob));
        var (nodes, rootAddress, count) = ReadHeader(blob);
        return new FstReader(blob, null, nodes, blob.Length - nodes, rootAddress, count);
    }

    /// <summary>
    /// Opens an FST in a mapped file without copying it. The input belongs to the caller, who keeps it open for as long as
    /// anything reads the FST.
    /// </summary>
    internal static FstReader Open(IndexInput input, long start, long length)
    {
        if (length > int.MaxValue)
            throw new InvalidDataException($"The FST has {length} bytes, and at most {int.MaxValue} can be read.");
        long position = start;
        var (nodes, rootAddress, count) = ReadHeader(input.BorrowSpan((int)length, ref position));
        return new FstReader(null, input, start + nodes, (int)length - nodes, rootAddress, count);
    }

    private static (int Nodes, long RootAddress, long Count) ReadHeader(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < 4) throw new InvalidDataException("FST blob too small to contain header.");
        if (!blob[..4].SequenceEqual(FstBuilder.HeaderMagic))
            throw new InvalidDataException("Invalid FST magic; expected 'FST1'.");

        int pos = 4;
        long rootAddress = FstBuilder.ReadVarInt(blob, ref pos);
        long count = FstBuilder.ReadVarInt(blob, ref pos);

        if (count == 0 && rootAddress != NoAddress)
            throw new InvalidDataException("The FST has keys, but its header counts none.");
        return (pos, rootAddress, count);
    }

    /// <summary>
    /// Walks the FST for an exact key match. Returns true and the summed output along
    /// the accept path (real arcs plus the optional final-output virtual arc) when found.
    /// </summary>
    public bool TryGetOutput(ReadOnlySpan<byte> key, out long output)
    {
        output = 0;
        if (_count == 0 || _rootAddress == NoAddress) return false;

        var nodes = Nodes;
        long nodeAddr = _rootAddress;
        long accumulated = 0;

        for (int i = 0; i < key.Length; i++)
        {
            byte label = key[i];
            if (!TryFollowArc(nodes, nodeAddr, label, out long target, out long arcOutput, out _, out _))
                return false;

            accumulated += arcOutput;
            if (target == NoAddress)
            {
                // Arc has no target; this only accepts when the key ends here AND the arc is final.
                // TryFollowArc returns isFinal only when the matched arc is the first arc and the node is final;
                // for an accept by terminating-arc we need the special node logic via the final-output virtual arc.
                // Reaching here means the FST has an arc to a final-only sub-node represented inline.
                return i == key.Length - 1;
            }
            nodeAddr = target;
        }

        // Walked the full key. The current node must be final.
        if (!TryGetFinalOutput(nodes, nodeAddr, out long finalOutput)) return false;
        output = accumulated + finalOutput;
        return true;
    }

    /// <summary>Enumerates all (key, output) pairs in sorted byte order.</summary>
    public IEnumerable<(byte[] Key, long Output)> EnumerateAll()
        => EnumerateWithPrefix(ReadOnlySpan<byte>.Empty);

    /// <summary>
    /// Enumerates all (key, output) pairs whose key starts with <paramref name="prefix"/>,
    /// in sorted byte order.
    /// </summary>
    public IEnumerable<(byte[] Key, long Output)> EnumerateWithPrefix(ReadOnlySpan<byte> prefix)
    {
        if (_count == 0 || _rootAddress == NoAddress) return [];

        long nodeAddr = _rootAddress;
        long accumulated = 0;
        var prefixCopy = prefix.ToArray();
        for (int i = 0; i < prefixCopy.Length; i++)
        {
            if (!TryFollowArc(Nodes, nodeAddr, prefixCopy[i], out long target, out long arcOutput, out _, out _))
                return [];
            accumulated += arcOutput;
            if (target == NoAddress)
            {
                // Arc terminates inline: the only key with this prefix is the prefix itself (if accepted here).
                if (i == prefixCopy.Length - 1)
                    return [(prefixCopy, accumulated)];
                return [];
            }
            nodeAddr = target;
        }

        return EnumerateFromNode(nodeAddr, prefixCopy, accumulated);
    }

    /// <summary>
    /// Intersects the FST with an automaton, returning matching (key, output, finalState) triples.
    /// Both the automaton and the FST consume the same byte sequence; pruning is driven by
    /// <see cref="IAutomaton.CanMatch"/>. The automaton is fed every byte of every key
    /// (callers wishing to skip a leading qualifier should construct a
    /// <see cref="PrefixAutomaton"/> over the qualifier and compose it with their target automaton,
    /// or use the qualifier overload).
    /// </summary>
    public IEnumerable<(byte[] Key, long Output, int FinalState)> IntersectAutomaton(IAutomaton automaton)
    {
        if (_count == 0 || _rootAddress == NoAddress) yield break;
        if (!automaton.CanMatch(automaton.Start)) yield break;

        foreach (var hit in IntersectInternal(_rootAddress, automaton.Start, [], 0, automaton))
            yield return hit;
    }

    /// <summary>
    /// Intersects the FST with an automaton applied to the bytes following <paramref name="qualifier"/>.
    /// Only keys starting with the qualifier are considered; the automaton sees the bare suffix.
    /// </summary>
    public IEnumerable<(byte[] Key, long Output, int FinalState)> IntersectAutomaton(
        IAutomaton automaton, ReadOnlySpan<byte> qualifier)
        => IntersectAutomatonQualified(automaton, qualifier.ToArray());

    /// <summary>
    /// Outputs-only variant of <see cref="IntersectAutomaton(IAutomaton, ReadOnlySpan{byte})"/>.
    /// Avoids materialising the matched key, suitable for offset-only query paths.
    /// </summary>
    public IEnumerable<(long Output, int FinalState)> IntersectAutomatonOutputs(
        IAutomaton automaton, ReadOnlySpan<byte> qualifier)
        => IntersectAutomatonOutputsQualified(automaton, qualifier.ToArray());

    /// <summary>
    /// Outputs-only enumeration of all outputs whose key starts with <paramref name="prefix"/>.
    /// Does not materialise any keys.
    /// </summary>
    public IEnumerable<long> EnumerateOutputsWithPrefix(ReadOnlySpan<byte> prefix)
        => EnumerateOutputsWithPrefixImpl(prefix.ToArray());

    /// <summary>
    /// Returns the outputs for every key starting with <paramref name="qualifier"/> whose suffix
    /// contains <paramref name="needle"/> (UTF-8 byte-wise substring match). The key is kept in a
    /// reusable buffer and never materialised as an array.
    /// </summary>
    public IEnumerable<long> EnumerateContainsOutputs(ReadOnlySpan<byte> qualifier, ReadOnlySpan<byte> needle)
        => EnumerateContainsOutputsImpl(qualifier.ToArray(), needle.ToArray());

    private IEnumerable<(byte[] Key, long Output, int FinalState)> IntersectAutomatonQualified(
        IAutomaton automaton, byte[] qualifier)
    {
        if (_count == 0 || _rootAddress == NoAddress) yield break;

        long nodeAddr = _rootAddress;
        long accumulated = 0;
        for (int i = 0; i < qualifier.Length; i++)
        {
            if (!TryFollowArc(Nodes, nodeAddr, qualifier[i], out long target, out long arcOutput, out _, out _))
                yield break;
            accumulated += arcOutput;
            if (target == NoAddress)
            {
                if (i == qualifier.Length - 1 && automaton.IsAccept(automaton.Start))
                    yield return (qualifier, accumulated, automaton.Start);
                yield break;
            }
            nodeAddr = target;
        }

        if (!automaton.CanMatch(automaton.Start)) yield break;
        foreach (var hit in IntersectInternal(nodeAddr, automaton.Start, qualifier, accumulated, automaton))
            yield return hit;
    }

    // -- internal traversal -------------------------------------------------

    private IEnumerable<(byte[] Key, long Output)> EnumerateFromNode(long nodeAddr, byte[] prefix, long accumulatedOutput)
    {
        // Iterative DFS; the stack stores (nodeAddr, arcCursor, accumulatedOutput, keyLengthOnEntry).
        var stack = new Stack<Frame>();
        var keyBuf = new byte[Math.Max(64, prefix.Length + 16)];
        Buffer.BlockCopy(prefix, 0, keyBuf, 0, prefix.Length);
        int keyLen = prefix.Length;

        // Emit final output for the entry node if it is final.
        if (TryGetFinalOutput(Nodes, nodeAddr, out long entryFinal))
        {
            Span<byte> kBuf = keyLen <= MaxStackKey ? stackalloc byte[keyLen] : new byte[keyLen];
            keyBuf.AsSpan(0, keyLen).CopyTo(kBuf);
            yield return (kBuf.ToArray(), accumulatedOutput + entryFinal);
        }

        stack.Push(new Frame(nodeAddr, FirstRealArcOffset(Nodes, nodeAddr), accumulatedOutput, keyLen));

        while (stack.Count > 0)
        {
            var frame = stack.Peek();

            if (frame.ArcCursor < 0)
            {
                stack.Pop();
                if (stack.Count > 0) keyLen = stack.Peek().KeyLengthBeforeArc;
                continue;
            }

            int pos = frame.ArcCursor;
            var arc = DecodeArc(Nodes, ref pos);
            // Replace the frame with one pointing to the next arc (or -1 if last).
            stack.Pop();
            stack.Push(new Frame(frame.NodeAddr, arc.IsLastArc ? -1 : pos, frame.AccumulatedOutput, frame.KeyLengthBeforeArc));

            long childOutput = frame.AccumulatedOutput + arc.Output;
            keyLen = frame.KeyLengthBeforeArc;
            EnsureKeyCapacity(ref keyBuf, keyLen + 1);
            keyBuf[keyLen] = arc.Label;
            int childKeyLen = keyLen + 1;

            if (arc.HasTarget)
            {
                long childAddr = EarlierNode(arc.Target, frame.NodeAddr);
                if (TryGetFinalOutput(Nodes, childAddr, out long childFinal))
                {
                    Span<byte> kBuf = childKeyLen <= MaxStackKey ? stackalloc byte[childKeyLen] : new byte[childKeyLen];
                    keyBuf.AsSpan(0, childKeyLen).CopyTo(kBuf);
                    yield return (kBuf.ToArray(), childOutput + childFinal);
                }

                int firstChildArc = FirstRealArcOffset(Nodes, childAddr);
                if (firstChildArc >= 0)
                {
                    stack.Push(new Frame(childAddr, firstChildArc, childOutput, childKeyLen));
                    keyLen = childKeyLen;
                }
            }
            else
            {
                // Targetless arc represents an inline accept (key terminates on this arc).
                Span<byte> kBuf = childKeyLen <= MaxStackKey ? stackalloc byte[childKeyLen] : new byte[childKeyLen];
                keyBuf.AsSpan(0, childKeyLen).CopyTo(kBuf);
                yield return (kBuf.ToArray(), childOutput);
            }
        }
    }

    private IEnumerable<(byte[] Key, long Output, int FinalState)> IntersectInternal(
        long startNode, int startState, byte[] prefix, long accumulatedOutput, IAutomaton automaton)
    {
        var stack = new Stack<IntersectFrame>();
        var keyBuf = new byte[Math.Max(64, prefix.Length + 16)];
        Buffer.BlockCopy(prefix, 0, keyBuf, 0, prefix.Length);
        int keyLen = prefix.Length;

        // Entry node may itself be accepting; check before pushing arcs.
        if (TryGetFinalOutput(Nodes, startNode, out long startFinal) && automaton.IsAccept(startState))
        {
            Span<byte> kBuf = keyLen <= MaxStackKey ? stackalloc byte[keyLen] : new byte[keyLen];
            keyBuf.AsSpan(0, keyLen).CopyTo(kBuf);
            yield return (kBuf.ToArray(), accumulatedOutput + startFinal, startState);
        }

        stack.Push(new IntersectFrame(startNode, FirstRealArcOffset(Nodes, startNode), accumulatedOutput, startState, keyLen));

        while (stack.Count > 0)
        {
            var frame = stack.Peek();

            if (frame.ArcCursor < 0)
            {
                stack.Pop();
                if (stack.Count > 0) keyLen = stack.Peek().KeyLengthBeforeArc;
                continue;
            }

            int pos = frame.ArcCursor;
            var arc = DecodeArc(Nodes, ref pos);
            stack.Pop();
            stack.Push(new IntersectFrame(frame.NodeAddr, arc.IsLastArc ? -1 : pos, frame.AccumulatedOutput, frame.AutomatonState, frame.KeyLengthBeforeArc));

            int nextState = automaton.Step(frame.AutomatonState, arc.Label);
            if (!automaton.CanMatch(nextState))
                continue;

            long childOutput = frame.AccumulatedOutput + arc.Output;
            keyLen = frame.KeyLengthBeforeArc;
            EnsureKeyCapacity(ref keyBuf, keyLen + 1);
            keyBuf[keyLen] = arc.Label;
            int childKeyLen = keyLen + 1;

            if (arc.HasTarget)
            {
                long childAddr = EarlierNode(arc.Target, frame.NodeAddr);
                if (TryGetFinalOutput(Nodes, childAddr, out long childFinal) && automaton.IsAccept(nextState))
                {
                    Span<byte> kBuf = childKeyLen <= MaxStackKey ? stackalloc byte[childKeyLen] : new byte[childKeyLen];
                    keyBuf.AsSpan(0, childKeyLen).CopyTo(kBuf);
                    yield return (kBuf.ToArray(), childOutput + childFinal, nextState);
                }

                int firstChildArc = FirstRealArcOffset(Nodes, childAddr);
                if (firstChildArc >= 0)
                {
                    stack.Push(new IntersectFrame(childAddr, firstChildArc, childOutput, nextState, childKeyLen));
                    keyLen = childKeyLen;
                }
            }
            else if (automaton.IsAccept(nextState))
            {
                Span<byte> kBuf = childKeyLen <= MaxStackKey ? stackalloc byte[childKeyLen] : new byte[childKeyLen];
                keyBuf.AsSpan(0, childKeyLen).CopyTo(kBuf);
                yield return (kBuf.ToArray(), childOutput, nextState);
            }
        }
    }

    // -- allocation-light outputs-only traversals -------------------------

    /// <summary>
    /// Collects all outputs whose key matches <paramref name="automaton"/> when applied to the
    /// suffix following <paramref name="qualifier"/>, appending to <paramref name="sink"/>.
    /// Allocation-light: no iterator state-machine or per-arc copying.
    /// </summary>
    public void CollectIntersectOutputs(IAutomaton automaton, ReadOnlySpan<byte> qualifier, List<long> sink)
    {
        if (_count == 0 || _rootAddress == NoAddress) return;

        var nodes = Nodes;
        long nodeAddr = _rootAddress;
        long accumulated = 0;
        for (int i = 0; i < qualifier.Length; i++)
        {
            if (!TryFollowArc(nodes, nodeAddr, qualifier[i], out long target, out long arcOutput, out _, out _))
                return;
            accumulated += arcOutput;
            if (target == NoAddress)
            {
                if (i == qualifier.Length - 1 && automaton.IsAccept(automaton.Start))
                    sink.Add(accumulated);
                return;
            }
            nodeAddr = target;
        }

        int startState = automaton.Start;
        if (!automaton.CanMatch(startState)) return;

        if (TryGetFinalOutput(nodes, nodeAddr, out long startFinal) && automaton.IsAccept(startState))
            sink.Add(accumulated + startFinal);

        CollectIntersectBelow(nodeAddr, startState, accumulated, automaton, sink);
    }

    private void CollectIntersectBelow(long nodeAddr, int automatonState, long accumulatedOutput, IAutomaton automaton, List<long> sink)
    {
        // When the automaton is in a fully-permissive sink state, every remaining
        // FST path is a match. Skip automaton calls and collect all outputs. The node's
        // own final output was already added by the caller, so only descendants remain;
        // adding it here returned a term such as "market" twice for "m*rket*".
        if (automaton.IsSink(automatonState))
        {
            CollectOutputsBelow(nodeAddr, accumulatedOutput, sink);
            return;
        }

        var nodes = Nodes;
        int cursor = FirstRealArcOffset(nodes, nodeAddr);
        if (cursor < 0) return;
        var pending = new PendingNodes();
        try
        {
            while (true)
            {
                var arc = DecodeArc(nodes, ref cursor);
                int nextState = automaton.Step(automatonState, arc.Label);
                if (automaton.CanMatch(nextState))
                {
                    long childOutput = accumulatedOutput + arc.Output;
                    if (arc.HasTarget)
                    {
                        long childAddr = EarlierNode(arc.Target, nodeAddr);
                        if (TryGetFinalOutput(nodes, childAddr, out long childFinal) && automaton.IsAccept(nextState))
                            sink.Add(childOutput + childFinal);
                        if (automaton.IsSink(nextState))
                        {
                            CollectOutputsBelow(childAddr, childOutput, sink);
                        }
                        else if (FirstRealArcOffset(nodes, childAddr) is >= 0 and int childCursor)
                        {
                            if (!arc.IsLastArc)
                                pending.Push(new PendingNode(nodeAddr, accumulatedOutput, cursor, automatonState));
                            (nodeAddr, accumulatedOutput, cursor, automatonState) = (childAddr, childOutput, childCursor, nextState);
                            continue;
                        }
                    }
                    else if (automaton.IsAccept(nextState))
                    {
                        sink.Add(childOutput);
                    }
                }

                if (!arc.IsLastArc) continue;
                if (!pending.TryPop(out var node)) return;
                (nodeAddr, accumulatedOutput, cursor, automatonState) = (node.Address, node.Output, node.Cursor, node.State);
            }
        }
        finally
        {
            pending.Dispose();
        }
    }

    /// <summary>
    /// Collects all outputs whose key starts with <paramref name="prefix"/>, appending to
    /// <paramref name="sink"/>. Allocation-light: no iterator state-machine.
    /// </summary>
    public void CollectOutputsWithPrefix(ReadOnlySpan<byte> prefix, List<long> sink)
    {
        if (_count == 0 || _rootAddress == NoAddress) return;

        var nodes = Nodes;
        long nodeAddr = _rootAddress;
        long accumulated = 0;
        for (int i = 0; i < prefix.Length; i++)
        {
            if (!TryFollowArc(nodes, nodeAddr, prefix[i], out long target, out long arcOutput, out _, out _))
                return;
            accumulated += arcOutput;
            if (target == NoAddress)
            {
                if (i == prefix.Length - 1) sink.Add(accumulated);
                return;
            }
            nodeAddr = target;
        }

        if (TryGetFinalOutput(nodes, nodeAddr, out long entryFinal))
            sink.Add(accumulated + entryFinal);

        CollectOutputsBelow(nodeAddr, accumulated, sink);
    }

    private void CollectOutputsBelow(long nodeAddr, long accumulatedOutput, List<long> sink)
        => CollectOutputsBelow(nodeAddr, accumulatedOutput, sink, skipLineFeed: false);

    /// <summary>
    /// Collects every output below <paramref name="nodeAddr"/>. With <paramref name="skipLineFeed"/>,
    /// arcs labelled 0x0A are not followed, so keys containing a line feed below this node are left out.
    /// </summary>
    private void CollectOutputsBelow(long nodeAddr, long accumulatedOutput, List<long> sink, bool skipLineFeed)
    {
        var nodes = Nodes;
        int cursor = FirstRealArcOffset(nodes, nodeAddr);
        if (cursor < 0) return;
        var pending = new PendingNodes();
        try
        {
            while (true)
            {
                var arc = DecodeArc(nodes, ref cursor);
                if (!skipLineFeed || arc.Label != LineFeed)
                {
                    long childOutput = accumulatedOutput + arc.Output;
                    if (arc.HasTarget)
                    {
                        long childAddr = EarlierNode(arc.Target, nodeAddr);
                        if (TryGetFinalOutput(nodes, childAddr, out long childFinal))
                            sink.Add(childOutput + childFinal);
                        if (FirstRealArcOffset(nodes, childAddr) is >= 0 and int childCursor)
                        {
                            if (!arc.IsLastArc)
                                pending.Push(new PendingNode(nodeAddr, accumulatedOutput, cursor));
                            (nodeAddr, accumulatedOutput, cursor) = (childAddr, childOutput, childCursor);
                            continue;
                        }
                    }
                    else
                    {
                        sink.Add(childOutput);
                    }
                }

                if (!arc.IsLastArc) continue;
                if (!pending.TryPop(out var node)) return;
                (nodeAddr, accumulatedOutput, cursor) = (node.Address, node.Output, node.Cursor);
            }
        }
        finally
        {
            pending.Dispose();
        }
    }

    /// <summary>A node with arcs left to follow, and what was known when it was reached.</summary>
    private readonly record struct PendingNode(long Address, long Output, int Cursor, int State = 0, int KeyLength = 0, bool Matched = false);

    /// <summary>
    /// The nodes that a walk returns to. They are kept on the heap because a key can be as long as the text it comes
    /// from, and one call for each of its bytes would overflow the stack. A last arc needs no way back.
    /// </summary>
    private struct PendingNodes
    {
        private PendingNode[]? _nodes;
        private int _count;

        internal void Push(in PendingNode node)
        {
            _nodes ??= System.Buffers.ArrayPool<PendingNode>.Shared.Rent(64);
            if (_count == _nodes.Length)
            {
                var larger = System.Buffers.ArrayPool<PendingNode>.Shared.Rent(_count * 2);
                _nodes.AsSpan().CopyTo(larger);
                System.Buffers.ArrayPool<PendingNode>.Shared.Return(_nodes);
                _nodes = larger;
            }

            _nodes[_count++] = node;
        }

        internal bool TryPop(out PendingNode node)
        {
            if (_count == 0)
            {
                node = default;
                return false;
            }

            node = _nodes![--_count];
            return true;
        }

        internal void Dispose()
        {
            if (_nodes is not null)
                System.Buffers.ArrayPool<PendingNode>.Shared.Return(_nodes);
            _nodes = null;
        }
    }

    private const byte LineFeed = 0x0A;

    /// <summary>
    /// Collects outputs for keys starting with <paramref name="qualifier"/> whose suffix contains
    /// <paramref name="needle"/> (UTF-8 byte-wise). Allocation-light: reuses a single key buffer
    /// and emits offsets directly into <paramref name="sink"/>.
    /// </summary>
    public void CollectContainsOutputs(ReadOnlySpan<byte> qualifier, ReadOnlySpan<byte> needle, List<long> sink)
        => CollectContainsOutputs(qualifier, needle, sink, skipLineFeedKeys: false);

    /// <summary>
    /// As <see cref="CollectContainsOutputs(ReadOnlySpan{byte}, ReadOnlySpan{byte}, List{long})"/>. With
    /// <paramref name="skipLineFeedKeys"/>, keys whose remainder contains a line feed (0x0A) are left
    /// out, which matches an anchored <c>.*literal.*</c> regex under default options when the literal
    /// itself has no line feed. UTF-8 encodes U+000A only as that byte.
    /// </summary>
    public void CollectContainsOutputs(ReadOnlySpan<byte> qualifier, ReadOnlySpan<byte> needle, List<long> sink, bool skipLineFeedKeys)
    {
        if (skipLineFeedKeys && needle.IndexOf(LineFeed) >= 0)
            throw new ArgumentException("A needle containing a line feed cannot skip line-feed keys.", nameof(needle));

        if (_count == 0 || _rootAddress == NoAddress) return;

        var nodes = Nodes;
        long nodeAddr = _rootAddress;
        long accumulated = 0;
        for (int i = 0; i < qualifier.Length; i++)
        {
            if (!TryFollowArc(nodes, nodeAddr, qualifier[i], out long target, out long arcOutput, out _, out _))
                return;
            accumulated += arcOutput;
            if (target == NoAddress) return;
            nodeAddr = target;
        }

        if (needle.Length == 0)
        {
            // Empty needle matches every key with this qualifier.
            if (TryGetFinalOutput(nodes, nodeAddr, out long entryFinal))
                sink.Add(accumulated + entryFinal);
            CollectOutputsBelow(nodeAddr, accumulated, sink, skipLineFeedKeys);
            return;
        }

        Span<byte> keyBuf = stackalloc byte[256];
        byte[]? rented = null;
        try
        {
            CollectContainsBelow(nodeAddr, accumulated, ref keyBuf, ref rented, needle, sink, skipLineFeedKeys);
        }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Walks the field's subtree once, collecting every key containing <paramref name="needle"/>.
    /// Only a match ending at the newest byte needs checking, because shorter prefixes were checked
    /// on the way down; once a prefix contains the needle, every key below it matches, so the rest
    /// of that subtree is collected without further comparison.
    /// </summary>
    private void CollectContainsBelow(long nodeAddr, long accumulatedOutput, ref Span<byte> keyBuf, ref byte[]? rented, ReadOnlySpan<byte> needle, List<long> sink, bool skipLineFeed)
    {
        var nodes = Nodes;
        int cursor = FirstRealArcOffset(nodes, nodeAddr);
        if (cursor < 0) return;
        int keyLen = 0;
        var pending = new PendingNodes();
        try
        {
            while (true)
            {
                var arc = DecodeArc(nodes, ref cursor);
                if (!skipLineFeed || arc.Label != LineFeed)
                {
                    EnsureKeyCapacity(ref keyBuf, ref rented, keyLen + 1);
                    keyBuf[keyLen] = arc.Label;
                    int childKeyLen = keyLen + 1;
                    long childOutput = accumulatedOutput + arc.Output;
                    bool contains = childKeyLen >= needle.Length && keyBuf.Slice(childKeyLen - needle.Length, needle.Length).SequenceEqual(needle);

                    if (arc.HasTarget)
                    {
                        long childAddr = EarlierNode(arc.Target, nodeAddr);
                        if (contains)
                        {
                            if (TryGetFinalOutput(nodes, childAddr, out long matchedFinal))
                                sink.Add(childOutput + matchedFinal);
                            CollectOutputsBelow(childAddr, childOutput, sink, skipLineFeed);
                        }
                        else if (FirstRealArcOffset(nodes, childAddr) is >= 0 and int childCursor)
                        {
                            if (!arc.IsLastArc)
                                pending.Push(new PendingNode(nodeAddr, accumulatedOutput, cursor, KeyLength: keyLen));
                            (nodeAddr, accumulatedOutput, cursor, keyLen) = (childAddr, childOutput, childCursor, childKeyLen);
                            continue;
                        }
                    }
                    else if (contains)
                    {
                        sink.Add(childOutput);
                    }
                }

                if (!arc.IsLastArc) continue;
                if (!pending.TryPop(out var node)) return;
                (nodeAddr, accumulatedOutput, cursor, keyLen) = (node.Address, node.Output, node.Cursor, node.KeyLength);
            }
        }
        finally
        {
            pending.Dispose();
        }
    }

    /// <summary>
    /// Collects the keys and outputs under <paramref name="qualifier"/> whose remainder contains
    /// <paramref name="needle"/>, in one walk with the same shortcuts as the outputs-only variant.
    /// Keys are returned without the qualifier.
    /// </summary>
    public void CollectContainsKeys(ReadOnlySpan<byte> qualifier, ReadOnlySpan<byte> needle, List<(byte[] Key, long Output)> sink)
    {
        if (_count == 0 || _rootAddress == NoAddress || needle.Length == 0) return;

        var nodes = Nodes;
        long nodeAddr = _rootAddress;
        long accumulated = 0;
        for (int i = 0; i < qualifier.Length; i++)
        {
            if (!TryFollowArc(nodes, nodeAddr, qualifier[i], out long target, out long arcOutput, out _, out _))
                return;
            accumulated += arcOutput;
            if (target == NoAddress) return;
            nodeAddr = target;
        }

        Span<byte> keyBuf = stackalloc byte[256];
        byte[]? rented = null;
        try
        {
            CollectContainsKeysBelow(nodeAddr, accumulated, ref keyBuf, ref rented, needle, sink);
        }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void CollectContainsKeysBelow(long nodeAddr, long accumulatedOutput, ref Span<byte> keyBuf, ref byte[]? rented,
        ReadOnlySpan<byte> needle, List<(byte[] Key, long Output)> sink)
    {
        var nodes = Nodes;
        int cursor = FirstRealArcOffset(nodes, nodeAddr);
        if (cursor < 0) return;
        int keyLen = 0;
        bool matched = false;
        var pending = new PendingNodes();
        try
        {
            while (true)
            {
                var arc = DecodeArc(nodes, ref cursor);
                EnsureKeyCapacity(ref keyBuf, ref rented, keyLen + 1);
                keyBuf[keyLen] = arc.Label;
                int childKeyLen = keyLen + 1;
                long childOutput = accumulatedOutput + arc.Output;
                bool contains = matched || (childKeyLen >= needle.Length &&
                                            keyBuf.Slice(childKeyLen - needle.Length, needle.Length).SequenceEqual(needle));

                if (arc.HasTarget)
                {
                    long childAddr = EarlierNode(arc.Target, nodeAddr);
                    if (contains && TryGetFinalOutput(nodes, childAddr, out long childFinal))
                        sink.Add((keyBuf[..childKeyLen].ToArray(), childOutput + childFinal));
                    if (FirstRealArcOffset(nodes, childAddr) is >= 0 and int childCursor)
                    {
                        if (!arc.IsLastArc)
                            pending.Push(new PendingNode(nodeAddr, accumulatedOutput, cursor, KeyLength: keyLen, Matched: matched));
                        (nodeAddr, accumulatedOutput, cursor, keyLen, matched) = (childAddr, childOutput, childCursor, childKeyLen, contains);
                        continue;
                    }
                }
                else if (contains)
                {
                    sink.Add((keyBuf[..childKeyLen].ToArray(), childOutput));
                }

                if (!arc.IsLastArc) continue;
                if (!pending.TryPop(out var node)) return;
                (nodeAddr, accumulatedOutput, cursor, keyLen, matched) = (node.Address, node.Output, node.Cursor, node.KeyLength, node.Matched);
            }
        }
        finally
        {
            pending.Dispose();
        }
    }

    private static void EnsureKeyCapacity(ref Span<byte> keyBuf, ref byte[]? rented, int needed)
    {
        if (keyBuf.Length >= needed) return;
        int newSize = keyBuf.Length;
        while (newSize < needed) newSize *= 2;
        var fresh = System.Buffers.ArrayPool<byte>.Shared.Rent(newSize);
        keyBuf.Slice(0, keyBuf.Length).CopyTo(fresh);
        if (rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        rented = fresh;
        keyBuf = fresh;
    }

    private IEnumerable<(long Output, int FinalState)> IntersectAutomatonOutputsQualified(
        IAutomaton automaton, byte[] qualifier)
    {
        if (_count == 0 || _rootAddress == NoAddress) yield break;

        long nodeAddr = _rootAddress;
        long accumulated = 0;
        for (int i = 0; i < qualifier.Length; i++)
        {
            if (!TryFollowArc(Nodes, nodeAddr, qualifier[i], out long target, out long arcOutput, out _, out _))
                yield break;
            accumulated += arcOutput;
            if (target == NoAddress)
            {
                if (i == qualifier.Length - 1 && automaton.IsAccept(automaton.Start))
                    yield return (accumulated, automaton.Start);
                yield break;
            }
            nodeAddr = target;
        }

        if (!automaton.CanMatch(automaton.Start)) yield break;
        foreach (var hit in IntersectOutputsInternal(nodeAddr, automaton.Start, accumulated, automaton))
            yield return hit;
    }

    private IEnumerable<(long Output, int FinalState)> IntersectOutputsInternal(
        long startNode, int startState, long accumulatedOutput, IAutomaton automaton)
    {
        if (TryGetFinalOutput(Nodes, startNode, out long startFinal) && automaton.IsAccept(startState))
            yield return (accumulatedOutput + startFinal, startState);

        var stack = new Stack<IntersectFrame>();
        stack.Push(new IntersectFrame(startNode, FirstRealArcOffset(Nodes, startNode), accumulatedOutput, startState, 0));

        while (stack.Count > 0)
        {
            var frame = stack.Peek();
            if (frame.ArcCursor < 0) { stack.Pop(); continue; }

            int pos = frame.ArcCursor;
            var arc = DecodeArc(Nodes, ref pos);
            stack.Pop();
            stack.Push(new IntersectFrame(frame.NodeAddr, arc.IsLastArc ? -1 : pos, frame.AccumulatedOutput, frame.AutomatonState, 0));

            int nextState = automaton.Step(frame.AutomatonState, arc.Label);
            if (!automaton.CanMatch(nextState)) continue;

            long childOutput = frame.AccumulatedOutput + arc.Output;

            if (arc.HasTarget)
            {
                long childAddr = EarlierNode(arc.Target, frame.NodeAddr);
                if (TryGetFinalOutput(Nodes, childAddr, out long childFinal) && automaton.IsAccept(nextState))
                    yield return (childOutput + childFinal, nextState);

                int firstChildArc = FirstRealArcOffset(Nodes, childAddr);
                if (firstChildArc >= 0)
                    stack.Push(new IntersectFrame(childAddr, firstChildArc, childOutput, nextState, 0));
            }
            else if (automaton.IsAccept(nextState))
            {
                yield return (childOutput, nextState);
            }
        }
    }

    private IEnumerable<long> EnumerateOutputsWithPrefixImpl(byte[] prefix)
    {
        if (_count == 0 || _rootAddress == NoAddress) yield break;

        long nodeAddr = _rootAddress;
        long accumulated = 0;
        for (int i = 0; i < prefix.Length; i++)
        {
            if (!TryFollowArc(Nodes, nodeAddr, prefix[i], out long target, out long arcOutput, out _, out _))
                yield break;
            accumulated += arcOutput;
            if (target == NoAddress)
            {
                if (i == prefix.Length - 1)
                    yield return accumulated;
                yield break;
            }
            nodeAddr = target;
        }

        foreach (var output in EnumerateOutputsFromNode(nodeAddr, accumulated))
            yield return output;
    }

    private IEnumerable<long> EnumerateOutputsFromNode(long nodeAddr, long accumulatedOutput)
    {
        if (TryGetFinalOutput(Nodes, nodeAddr, out long entryFinal))
            yield return accumulatedOutput + entryFinal;

        var stack = new Stack<Frame>();
        stack.Push(new Frame(nodeAddr, FirstRealArcOffset(Nodes, nodeAddr), accumulatedOutput, 0));

        while (stack.Count > 0)
        {
            var frame = stack.Peek();
            if (frame.ArcCursor < 0) { stack.Pop(); continue; }

            int pos = frame.ArcCursor;
            var arc = DecodeArc(Nodes, ref pos);
            stack.Pop();
            stack.Push(new Frame(frame.NodeAddr, arc.IsLastArc ? -1 : pos, frame.AccumulatedOutput, 0));

            long childOutput = frame.AccumulatedOutput + arc.Output;

            if (arc.HasTarget)
            {
                long childAddr = EarlierNode(arc.Target, frame.NodeAddr);
                if (TryGetFinalOutput(Nodes, childAddr, out long childFinal))
                    yield return childOutput + childFinal;

                int firstChildArc = FirstRealArcOffset(Nodes, childAddr);
                if (firstChildArc >= 0)
                    stack.Push(new Frame(childAddr, firstChildArc, childOutput, 0));
            }
            else
            {
                yield return childOutput;
            }
        }
    }

    private IEnumerable<long> EnumerateContainsOutputsImpl(byte[] qualifier, byte[] needle)
    {
        if (_count == 0 || _rootAddress == NoAddress) yield break;

        long nodeAddr = _rootAddress;
        long accumulated = 0;
        for (int i = 0; i < qualifier.Length; i++)
        {
            if (!TryFollowArc(Nodes, nodeAddr, qualifier[i], out long target, out long arcOutput, out _, out _))
                yield break;
            accumulated += arcOutput;
            if (target == NoAddress)
            {
                // The qualifier itself is a complete key; nothing follows for substring matching.
                yield break;
            }
            nodeAddr = target;
        }

        // Stream the suffix bytes through a reusable buffer and run a byte-wise Contains on each accept.
        var stack = new Stack<Frame>();
        var keyBuf = new byte[64];
        int keyLen = 0;

        if (TryGetFinalOutput(Nodes, nodeAddr, out long entryFinal))
        {
            // Empty suffix; matches only when needle itself is empty.
            if (needle.Length == 0)
                yield return accumulated + entryFinal;
        }

        stack.Push(new Frame(nodeAddr, FirstRealArcOffset(Nodes, nodeAddr), accumulated, 0));

        while (stack.Count > 0)
        {
            var frame = stack.Peek();
            if (frame.ArcCursor < 0)
            {
                stack.Pop();
                if (stack.Count > 0) keyLen = stack.Peek().KeyLengthBeforeArc;
                continue;
            }

            int pos = frame.ArcCursor;
            var arc = DecodeArc(Nodes, ref pos);
            stack.Pop();
            stack.Push(new Frame(frame.NodeAddr, arc.IsLastArc ? -1 : pos, frame.AccumulatedOutput, frame.KeyLengthBeforeArc));

            long childOutput = frame.AccumulatedOutput + arc.Output;
            keyLen = frame.KeyLengthBeforeArc;
            EnsureKeyCapacity(ref keyBuf, keyLen + 1);
            keyBuf[keyLen] = arc.Label;
            int childKeyLen = keyLen + 1;

            if (arc.HasTarget)
            {
                long childAddr = EarlierNode(arc.Target, frame.NodeAddr);
                if (TryGetFinalOutput(Nodes, childAddr, out long childFinal))
                {
                    if (ContainsBytes(keyBuf.AsSpan(0, childKeyLen), needle))
                        yield return childOutput + childFinal;
                }

                int firstChildArc = FirstRealArcOffset(Nodes, childAddr);
                if (firstChildArc >= 0)
                {
                    stack.Push(new Frame(childAddr, firstChildArc, childOutput, childKeyLen));
                    keyLen = childKeyLen;
                }
            }
            else
            {
                if (ContainsBytes(keyBuf.AsSpan(0, childKeyLen), needle))
                    yield return childOutput;
            }
        }
    }

    private static bool ContainsBytes(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.Length == 0) return true;
        return haystack.IndexOf(needle) >= 0;
    }


    /// <summary>
    /// Whether an arc only carries the output of its node. A key byte can be 0xFF as well, but its arc has a target.
    /// </summary>
    private static bool IsFinalOutputArc(byte flags, byte label)
        => label == 0xFF && (flags & (FlagIsFinal | FlagHasOutput | FlagHasTarget)) == (FlagIsFinal | FlagHasOutput);

    /// <summary>
    /// Reads the final output of the node at <paramref name="nodeAddr"/>, if it is final.
    /// Returns false when the node is non-final.
    /// </summary>
    private static bool TryGetFinalOutput(ReadOnlySpan<byte> nodes, long nodeAddr, out long finalOutput)
    {
        finalOutput = 0;
        if (nodeAddr < 0 || nodeAddr + 1 >= nodes.Length) return false;
        int pos = (int)nodeAddr;
        int end = nodes.Length;
        var span = nodes;
        byte flags = span[pos];
        byte label = span[pos + 1];

        // Final-only node: single virtual arc with label 0x00, isLastArc set.
        if ((flags & FlagIsLastArc) != 0 && label == 0x00 && (flags & FlagHasTarget) == 0)
        {
            if ((flags & FlagIsFinal) == 0) return false;
            if ((flags & FlagHasOutput) != 0)
            {
                int p = pos + 2;
                if (!FstBuilder.TryReadVarInt(span, ref p, end, out finalOutput))
                    return false;
            }
            return true;
        }

        // Virtual final-output arc (label 0xFF) prepended when node is final with non-zero final output.
        if (IsFinalOutputArc(flags, label))
        {
            int p = pos + 2;
            if (!FstBuilder.TryReadVarInt(span, ref p, end, out finalOutput))
                return false;
            return true;
        }

        // Final flag on first real arc indicates final node with zero final output.
        if ((flags & FlagIsFinal) != 0)
        {
            finalOutput = 0;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns the offset of the first <em>real</em> arc of the node, or -1 when the node has
    /// no real arcs (final-only node). Skips the virtual final-output arc when present.
    /// </summary>
    private static int FirstRealArcOffset(ReadOnlySpan<byte> nodes, long nodeAddr)
    {
        if (nodeAddr < 0 || nodeAddr + 1 >= nodes.Length) return -1;
        int pos = (int)nodeAddr;
        int end = nodes.Length;
        var span = nodes;
        byte flags = span[pos];
        byte label = span[pos + 1];

        // Final-only node: no real arcs.
        if ((flags & FlagIsLastArc) != 0 && label == 0x00 && (flags & FlagHasTarget) == 0)
            return -1;

        // Skip virtual final-output arc.
        if (IsFinalOutputArc(flags, label))
        {
            int p = pos + 2;
            if (!FstBuilder.TryReadVarInt(span, ref p, end, out _))
                return -1;
            return p;
        }

        return pos;
    }

    /// <summary>
    /// Scans the arcs of the node at <paramref name="nodeAddr"/> for <paramref name="label"/>.
    /// On match, returns the arc's target (or <see cref="NoAddress"/> when inline-accept) and output.
    /// </summary>
    private static bool TryFollowArc(ReadOnlySpan<byte> nodes, long nodeAddr, byte label,
        out long target, out long output, out bool isFinal, out bool isLastArc)
    {
        target = NoAddress;
        output = 0;
        isFinal = false;
        isLastArc = false;

        int pos = FirstRealArcOffset(nodes, nodeAddr);
        if (pos < 0) return false;

        while (pos < nodes.Length)
        {
            var arc = DecodeArc(nodes, ref pos);
            if (arc.Label == label)
            {
                target = arc.HasTarget ? arc.Target : NoAddress;
                output = arc.Output;
                isFinal = arc.IsFinal;
                isLastArc = arc.IsLastArc;
                return true;
            }
            if (arc.IsLastArc) return false;
        }
        return false;
    }

    /// <summary>
    /// Returns an arc's target. A node is written after every node it leads to, so any other target is damage,
    /// and following it could go round for ever.
    /// </summary>
    private static long EarlierNode(long target, long nodeAddr)
        => target < nodeAddr ? target : throw new InvalidDataException("The term dictionary is damaged: a node leads to itself or to a later one.");

    private static Arc DecodeArc(ReadOnlySpan<byte> span, ref int pos)
    {
        int end = span.Length;
        // Need at least flags + label (2 bytes).
        if (pos + 1 >= end)
            return new Arc(0, NoAddress, 0, false, true, false, false);

        byte flags = span[pos++];
        byte label = span[pos++];

        long target = NoAddress;
        long output = 0;
        if ((flags & FlagHasTarget) != 0)
        {
            if (!FstBuilder.TryReadVarInt(span, ref pos, end, out target))
                return new Arc(0, NoAddress, 0, false, true, false, false);
        }
        if ((flags & FlagHasOutput) != 0)
        {
            if (!FstBuilder.TryReadVarInt(span, ref pos, end, out output))
                return new Arc(0, NoAddress, 0, false, true, false, false);
        }
        return new Arc(label, target, output,
            (flags & FlagIsFinal) != 0,
            (flags & FlagIsLastArc) != 0,
            (flags & FlagHasOutput) != 0,
            (flags & FlagHasTarget) != 0);
    }

    private static void EnsureKeyCapacity(ref byte[] keyBuf, int required)
    {
        if (keyBuf.Length >= required) return;
        int newCap = keyBuf.Length * 2;
        while (newCap < required) newCap *= 2;
        var grown = new byte[newCap];
        Buffer.BlockCopy(keyBuf, 0, grown, 0, keyBuf.Length);
        keyBuf = grown;
    }

    private readonly record struct Arc(
        byte Label, long Target, long Output,
        bool IsFinal, bool IsLastArc, bool HasOutput, bool HasTarget);

    internal struct PrefixCursor
    {
        private readonly FstReader _reader;
        private long _nodeAddress;
        private long _output;
        private bool _canAdvance;
        private bool _inlineFinal;

        internal PrefixCursor(FstReader reader)
        {
            _reader = reader;
            _nodeAddress = reader._rootAddress;
            _output = 0;
            _canAdvance = reader._count != 0 && reader._rootAddress != NoAddress;
            _inlineFinal = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Move(byte label)
        {
            if (!_canAdvance
                || !TryFollowArc(
                    _reader.Nodes, _nodeAddress,
                    label,
                    out long target,
                    out long arcOutput,
                    out _,
                    out _))
            {
                _canAdvance = false;
                _inlineFinal = false;
                return false;
            }

            _output += arcOutput;
            if (target == NoAddress)
            {
                _canAdvance = false;
                _inlineFinal = true;
            }
            else
            {
                _nodeAddress = target;
                _inlineFinal = false;
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetOutput(out long output)
        {
            if (_inlineFinal)
            {
                output = _output;
                return true;
            }

            if (_canAdvance && TryGetFinalOutput(_reader.Nodes, _nodeAddress, out long finalOutput))
            {
                output = _output + finalOutput;
                return true;
            }

            output = 0;
            return false;
        }
    }

    private readonly record struct Frame(long NodeAddr, int ArcCursor, long AccumulatedOutput, int KeyLengthBeforeArc);

    private readonly record struct IntersectFrame(
        long NodeAddr, int ArcCursor, long AccumulatedOutput, int AutomatonState, int KeyLengthBeforeArc);
}
