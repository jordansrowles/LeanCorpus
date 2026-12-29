namespace Rowles.LeanCorpus.Codecs.Fst;

public sealed partial class FstReader
{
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

    private static void EnsureKeyCapacity(ref byte[] keyBuf, int required)
    {
        if (keyBuf.Length >= required) return;
        int newCap = keyBuf.Length * 2;
        while (newCap < required) newCap *= 2;
        var grown = new byte[newCap];
        Buffer.BlockCopy(keyBuf, 0, grown, 0, keyBuf.Length);
        keyBuf = grown;
    }
}
