using System.Text;
using Rowles.LeanCorpus.Codecs.Fst;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Round-trip tests covering the <see cref="FstReader"/> over data emitted by <see cref="FstBuilder"/>.
/// Verifies exact lookup, prefix enumeration, and automaton intersection (prefix, wildcard, Levenshtein).
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class FstReaderTests
{
    private static byte[] Build(IEnumerable<(string Key, long Output)> entries)
    {
        var sorted = entries
            .Select(e => (KeyUtf8: Encoding.UTF8.GetBytes(e.Key), e.Output))
            .OrderBy(e => e.KeyUtf8, ByteArrayComparer.Instance)
            .ToList();

        var b = new FstBuilder();
        foreach (var (key, output) in sorted)
            b.Add(key, output);
        return b.Finish();
    }

    private sealed class ByteArrayComparer : IComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();
        public int Compare(byte[]? x, byte[]? y) => x!.AsSpan().SequenceCompareTo(y);
    }

    [Fact]
    public void Empty_Fst_Has_Zero_Count()
    {
        var blob = new FstBuilder().Finish();
        var reader = FstReader.Open(blob);
        Assert.Equal(0, reader.Count);
        Assert.True(reader.IsEmpty);
        Assert.False(reader.TryGetOutput("any"u8, out _));
        Assert.Empty(reader.EnumerateAll());
    }

    [Fact]
    public void Roundtrip_Exact_Lookups()
    {
        var entries = new (string, long)[]
        {
            ("apple", 100),
            ("application", 200),
            ("apply", 300),
            ("banana", 400),
            ("band", 500),
            ("cat", 600),
        };
        var blob = Build(entries);
        var reader = FstReader.Open(blob);
        Assert.Equal(entries.Length, reader.Count);

        foreach (var (term, output) in entries)
        {
            var bytes = Encoding.UTF8.GetBytes(term);
            Assert.True(reader.TryGetOutput(bytes, out long got), $"missing {term}");
            Assert.Equal(output, got);
        }

        Assert.False(reader.TryGetOutput("missing"u8, out _));
        Assert.False(reader.TryGetOutput("app"u8, out _));
        Assert.False(reader.TryGetOutput("apples"u8, out _));
    }

    [Fact]
    public void Prefix_Of_Another_Key_Has_Independent_Output()
    {
        // "ab" with output 5, "abc" with output 7; both must round-trip.
        var blob = Build([("ab", 5), ("abc", 7)]);
        var reader = FstReader.Open(blob);

        Assert.True(reader.TryGetOutput("ab"u8, out long ab));
        Assert.True(reader.TryGetOutput("abc"u8, out long abc));
        Assert.Equal(5, ab);
        Assert.Equal(7, abc);
    }

    [Fact]
    public void PrefixCursor_Reports_Each_Accepting_Prefix()
    {
        var reader = FstReader.Open(Build([("ab", 5), ("abc", 7), ("z", 11)]));
        var cursor = reader.CreatePrefixCursor();

        Assert.True(cursor.Move((byte)'a'));
        Assert.False(cursor.TryGetOutput(out _));
        Assert.True(cursor.Move((byte)'b'));
        Assert.True(cursor.TryGetOutput(out long ab));
        Assert.Equal(5, ab);
        Assert.True(cursor.Move((byte)'c'));
        Assert.True(cursor.TryGetOutput(out long abc));
        Assert.Equal(7, abc);
        Assert.False(cursor.Move((byte)'d'));
        Assert.False(cursor.TryGetOutput(out _));
    }

    [Fact]
    public void PrefixCursor_Handles_Inline_Final_Arc()
    {
        var reader = FstReader.Open(Build([("x", 42)]));
        var cursor = reader.CreatePrefixCursor();

        Assert.True(cursor.Move((byte)'x'));
        Assert.True(cursor.TryGetOutput(out long output));
        Assert.Equal(42, output);
        Assert.False(cursor.Move((byte)'y'));
    }

    [Fact]
    public void EnumerateAll_Yields_Sorted_Pairs()
    {
        var entries = new (string, long)[]
        {
            ("a", 1), ("ab", 2), ("ac", 3), ("b", 4), ("c", 5),
        };
        var reader = FstReader.Open(Build(entries));

        Assert.Equal(entries, reader.EnumerateAll().Select(p => (Encoding.UTF8.GetString(p.Key), p.Output)));
    }

    [Fact]
    public void EnumerateWithPrefix_Filters_To_Subtree()
    {
        var blob = Build([("alpha", 1), ("alpine", 2), ("apple", 3), ("banana", 4)]);
        var reader = FstReader.Open(blob);

        var got = reader.EnumerateWithPrefix("alp"u8)
            .Select(p => Encoding.UTF8.GetString(p.Key))
            .OrderBy(s => s)
            .ToList();

        Assert.Equal(new[] { "alpha", "alpine" }, got);
    }

    [Fact]
    public void IntersectAutomaton_Prefix_Equivalent_To_EnumerateWithPrefix()
    {
        var blob = Build([("alpha", 1), ("alpine", 2), ("apple", 3), ("banana", 4)]);
        var reader = FstReader.Open(blob);

        var prefix = new PrefixAutomaton("alp");
        var got = reader.IntersectAutomaton(prefix)
            .Select(t => Encoding.UTF8.GetString(t.Key))
            .OrderBy(s => s)
            .ToList();

        Assert.Equal(new[] { "alpha", "alpine" }, got);
    }

    [Fact]
    public void IntersectAutomaton_Levenshtein_Reports_Distance()
    {
        // "kit" and "sitting" are three edits from "kitten".
        var blob = Build([("kit", 4), ("kitchen", 3), ("kitten", 1), ("sitting", 2)]);
        var reader = FstReader.Open(blob);

        var lev = new LevenshteinAutomaton("kitten", 2);
        var got = reader.IntersectAutomaton(lev)
            .Select(t => (Encoding.UTF8.GetString(t.Key), t.Output, lev.MinDistance(t.FinalState)));

        Assert.Equal([("kitchen", 3L, 2), ("kitten", 1L, 0)], got);
    }

    #region Allocation-light output-collector paths

    [Fact]
    public void CollectOutputsWithPrefix_Returns_Correct_Outputs()
    {
        var reader = FstReader.Open(Build(
            [("alpha", 10), ("alpine", 20), ("apple", 30), ("banana", 40), ("band", 50), ("cat", 60)]));

        Assert.Equal([10L, 20], Collect("al"));
        Assert.Equal([10L, 20, 30, 40, 50, 60], Collect(""));
        Assert.Empty(Collect("zzz"));
        Assert.Equal([20L], Collect("alpine"));

        IEnumerable<long> Collect(string prefix)
        {
            var sink = new List<long>();
            reader.CollectOutputsWithPrefix(Encoding.UTF8.GetBytes(prefix), sink);
            return sink.Order();
        }
    }

    [Fact]
    public void CollectIntersectOutputs_Returns_Correct_Outputs()
    {
        var reader = FstReader.Open(Build(
            [("alpha", 10), ("alpine", 20), ("apple", 30), ("banana", 40), ("band", 50), ("car", 70), ("cat", 60)]));

        Assert.Equal([10L, 20], Collect(new PrefixAutomaton("al")));
        Assert.Equal([60L, 70], Collect(new WildcardAutomaton("ca?")));
        Assert.Equal([40L, 50], Collect(new WildcardAutomaton("b*n*")));
        // Once this one accepts, it accepts everything after it.
        Assert.Equal([10L, 20, 30, 40, 50, 60, 70], Collect(new WildcardAutomaton("*")));
        Assert.Empty(Collect(new LevenshteinAutomaton("bt", 1)));
        Assert.Equal([60L], Collect(new LevenshteinAutomaton("bat", 1)));

        IEnumerable<long> Collect(IAutomaton automaton)
        {
            var sink = new List<long>();
            reader.CollectIntersectOutputs(automaton, ReadOnlySpan<byte>.Empty, sink);
            var collected = sink.Order().ToArray();
            Assert.Equal(reader.IntersectAutomaton(automaton).Select(t => t.Output).Order(), collected);
            return collected;
        }
    }

    [Fact]
    public void CollectContainsOutputs_SkipLineFeedKeys_LeavesOutLineFeedKeysOnly()
    {
        var entries = new (string, long)[]
        {
            ("\nnation", 5),
            ("nation", 10),
            ("nation\n", 20),
            ("nation\rx", 30),
            ("nations", 40),
            ("x\nnation", 50),
        };
        var reader = FstReader.Open(Build(entries.OrderBy(static e => e.Item1, StringComparer.Ordinal).ToArray()));

        var all = new List<long>();
        reader.CollectContainsOutputs(ReadOnlySpan<byte>.Empty, "nation"u8, all, skipLineFeedKeys: false);
        Assert.Equal(new long[] { 5, 10, 20, 30, 40, 50 }, all.Order());

        var skipped = new List<long>();
        reader.CollectContainsOutputs(ReadOnlySpan<byte>.Empty, "nation"u8, skipped, skipLineFeedKeys: true);
        Assert.Equal(new long[] { 10, 30, 40 }, skipped.Order());

        var empty = new List<long>();
        reader.CollectContainsOutputs(ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty, empty, skipLineFeedKeys: true);
        Assert.Equal(new long[] { 10, 30, 40 }, empty.Order());

        Assert.Throws<ArgumentException>(() => reader.CollectContainsOutputs(ReadOnlySpan<byte>.Empty, "a\nb"u8, [], skipLineFeedKeys: true));
    }

    [Fact]
    public void CollectContainsOutputs_Returns_Correct_Outputs()
    {
        var reader = FstReader.Open(Build(
            [("alpha", 10), ("alpine", 20), ("banana", 40), ("band", 50), ("canada", 60)]));

        Assert.Equal([40L, 60], Collect("na"));
        Assert.Equal([10L, 20], Collect("alp"));
        Assert.Empty(Collect("zz"));
        Assert.Equal([10L, 20, 40, 50, 60], Collect(""));
        Assert.Equal([40L, 50, 60], Collect("an"));

        IEnumerable<long> Collect(string needle)
        {
            var sink = new List<long>();
            reader.CollectContainsOutputs(ReadOnlySpan<byte>.Empty, Encoding.UTF8.GetBytes(needle), sink);
            return sink.Order();
        }
    }

    [Fact]
    public void EnumerateOutputsWithPrefix_Returns_Correct_Outputs()
    {
        var entries = new (string, long)[]
        {
            ("alpha", 10),
            ("alpine", 20),
            ("apple", 30),
            ("banana", 40),
        };
        var blob = Build(entries);
        var reader = FstReader.Open(blob);

        var got = reader.EnumerateOutputsWithPrefix("al"u8).OrderBy(x => x).ToList();
        Assert.Equal(new long[] { 10, 20 }, got);

        // Empty prefix returns all
        var all = reader.EnumerateOutputsWithPrefix(ReadOnlySpan<byte>.Empty).OrderBy(x => x).ToList();
        Assert.Equal(new long[] { 10, 20, 30, 40 }, all);

        // Non-existent prefix
        var none = reader.EnumerateOutputsWithPrefix("zzz"u8).ToList();
        Assert.Empty(none);
    }

    [Fact]
    public void EnumerateContainsOutputs_Returns_Correct_Outputs()
    {
        var entries = new (string, long)[]
        {
            ("alpha", 10),
            ("alpine", 20),
            ("banana", 40),
            ("band", 50),
        };
        var blob = Build(entries);
        var reader = FstReader.Open(blob);

        // Needle "na" matches "banana"(40)
        var got = reader.EnumerateContainsOutputs(ReadOnlySpan<byte>.Empty, "na"u8).ToList();
        Assert.Single(got, 40L);

        // Needle "alp" matches "alpha"(10), "alpine"(20)
        got = reader.EnumerateContainsOutputs(ReadOnlySpan<byte>.Empty, "alp"u8).OrderBy(x => x).ToList();
        Assert.Equal(new long[] { 10, 20 }, got);

        // Needle "zz" matches nothing
        got = reader.EnumerateContainsOutputs(ReadOnlySpan<byte>.Empty, "zz"u8).ToList();
        Assert.Empty(got);

        // Empty needle matches all
        var all = reader.EnumerateContainsOutputs(ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty)
            .OrderBy(x => x).ToList();
        Assert.Equal(new long[] { 10, 20, 40, 50 }, all);
    }

    [Fact]
    public void IntersectAutomaton_With_Qualifier_Filters_By_Qualifier_Then_Automaton()
    {
        // Build FST with field-qualified terms ("body\0term").
        // The qualifier overload applies the automaton to the suffix only.
        var entries = new (string, long)[]
        {
            ("body\0alpha", 10),
            ("body\0alpine", 20),
            ("body\0apple", 30),
            ("title\0alpha", 40),
            ("title\0banana", 50),
        };
        var sorted = entries
            .Select(e => (KeyUtf8: Encoding.UTF8.GetBytes(e.Item1), Output: e.Item2))
            .OrderBy(e => e.KeyUtf8, ByteArrayComparer.Instance)
            .ToList();
        var b = new FstBuilder();
        foreach (var (key, output) in sorted)
            b.Add(key, output);
        var blob = b.Finish();
        var reader = FstReader.Open(blob);

        // Intersect with "body\0" qualifier and prefix "al" — should match body\0alpha, body\0alpine
        var prefix = new PrefixAutomaton("al");
        var results = reader.IntersectAutomaton(prefix, "body\0"u8)
            .Select(t => Encoding.UTF8.GetString(t.Key))
            .OrderBy(s => s)
            .ToList();

        Assert.Equal(new[] { "body\0alpha", "body\0alpine" }, results);
    }

    [Fact]
    public void IntersectAutomatonOutputs_Returns_Correct_Outputs_And_FinalStates()
    {
        var reader = FstReader.Open(Build([("bat", 5), ("cat", 10), ("cats", 20), ("cot", 30), ("dog", 40)]));
        var automaton = new LevenshteinAutomaton("cat", 1);

        var results = reader.IntersectAutomatonOutputs(automaton, ReadOnlySpan<byte>.Empty)
            .Select(result => (result.Output, automaton.MinDistance(result.FinalState)))
            .Order();

        Assert.Equal([(5L, 1), (10L, 0), (20L, 1), (30L, 1)], results);
    }

    #endregion

    #region FstReader edge cases

    [Fact]
    public void Open_Rejects_Corrupt_Headers_And_Bad_Addresses_Find_Nothing()
    {
        // Truncated header (<4 bytes)
        Assert.Throws<InvalidDataException>(() => FstReader.Open([0x46, 0x53]));

        // Wrong magic bytes
        Assert.Throws<InvalidDataException>(() => FstReader.Open([0x46, 0x53, 0x54, 0x32, 0x00, 0x00]));

        // Open does not check the root address. A walk from one outside the data finds nothing.
        var outside = new byte[16];
        "FST1"u8.CopyTo(outside);
        int position = 4 + FstBuilder.WriteVarInt(outside, 4, 1000L);
        FstBuilder.WriteVarInt(outside, position, 1L);
        var reader = FstReader.Open(outside);
        Assert.False(reader.TryGetOutput("any"u8, out _));
        Assert.Empty(reader.EnumerateAll());
    }

    [Fact]
    public void Large_VarInt_Outputs_RoundTrip()
    {
        var entries = new (string, long)[]
        {
            ("a", 127),                    // 1-byte boundary
            ("b", 128),                    // 2-byte start
            ("c", 16383),                  // 2-byte boundary
            ("d", 16384),                  // 3-byte start
            ("e", 2097151),                // 3-byte boundary
            ("f", 2097152),                // 4-byte start
            ("g", long.MaxValue),          // maximum
            ("h", 0),
        };
        var blob = Build(entries);
        var reader = FstReader.Open(blob);

        foreach (var (term, expected) in entries)
        {
            Assert.True(reader.TryGetOutput(Encoding.UTF8.GetBytes(term), out long got),
                $"missing key '{term}'");
            Assert.Equal(expected, got);
        }
    }

    [Fact]
    public void FinalOutput_VirtualArc_RoundTrip()
    {
        // "ab" is smaller than "a", so "a" has to keep 90 of its own on top of the shared 10.
        var entries = new (string, long)[] { ("a", 100), ("ab", 10), ("ac", 300) };
        var blob = Build(entries);
        Assert.True(blob.AsSpan().IndexOf(new byte[] { FstBuilder.FlagIsFinal | FstBuilder.FlagHasOutput, 0xFF, 90 }) > 0);
        var reader = FstReader.Open(blob);

        foreach (var (key, output) in entries)
        {
            Assert.True(reader.TryGetOutput(Encoding.UTF8.GetBytes(key), out long found));
            Assert.Equal(output, found);
        }
        Assert.Equal(entries, reader.EnumerateAll().Select(p => (Encoding.UTF8.GetString(p.Key), p.Output)));
    }

    [Fact]
    public void Deep_FST_With_LongKeys_RoundTrips()
    {
        // 100 keys of length ~1KB each
        var keys = new List<string>();
        var expected = new Dictionary<string, long>();
        var rng = new Random(42);
        for (int i = 0; i < 100; i++)
        {
            var sb = new StringBuilder();
            sb.Append($"prefix_{i:D4}_");
            while (sb.Length < 1000)
                sb.Append((char)('a' + rng.Next(26)));
            var key = sb.ToString();
            keys.Add(key);
            expected[key] = i * 10L;
        }
        keys.Sort(StringComparer.Ordinal);

        var b = new FstBuilder();
        foreach (var key in keys)
            b.Add(Encoding.UTF8.GetBytes(key), expected[key]);
        var blob = b.Finish();
        var reader = FstReader.Open(blob);

        Assert.Equal(100, reader.Count);
        foreach (var key in keys)
        {
            Assert.True(reader.TryGetOutput(Encoding.UTF8.GetBytes(key), out long got),
                $"missing key starting '{key[..20]}...'");
            Assert.Equal(expected[key], got);
        }

        // Enumerate all
        var enumerated = reader.EnumerateAll()
            .Select(p => (Encoding.UTF8.GetString(p.Key), p.Output))
            .ToList();
        Assert.Equal(keys.Select(key => (key, expected[key])), enumerated);
    }

    #endregion

    #region Corruption / bounds-checking tests

    [Fact]
    public void Truncated_Node_At_LastByte_Does_Not_Crash()
    {
        // Node section has a single byte — reading flags+label would go OOB.
        var blob = MakeBlob(rootAddress: 0, count: 1, nodes: new byte[] { 0x00 });
        var reader = FstReader.Open(blob);

        // All traversal paths should return empty/false, not throw.
        Assert.False(reader.TryGetOutput("a"u8, out _));
        Assert.Empty(reader.EnumerateAll());
        Assert.Empty(reader.EnumerateWithPrefix("a"u8));
    }

    [Fact]
    public void Truncated_Arc_Missing_VarInt_Does_Not_Crash()
    {
        // A node whose first (and only) arc has flags indicating target + output
        // but the node section ends right after the label byte.
        byte flags = FstBuilder.FlagIsLastArc | FstBuilder.FlagHasTarget | FstBuilder.FlagHasOutput;
        byte label = (byte)'a';
        var nodes = new byte[] { flags, label };
        var blob = MakeBlob(rootAddress: 0, count: 1, nodes: nodes);
        var reader = FstReader.Open(blob);

        // Must not throw — exact results from corrupt data are undefined.
        _ = reader.TryGetOutput("a"u8, out _);
        Assert.Empty(reader.EnumerateWithPrefix("a"u8));
    }

    [Fact]
    public void Arc_With_ContinuationByte_Overflow_Does_Not_Crash()
    {
        // An arc with FlagHasTarget, followed by 12 bytes of 0x80 (continuation),
        // exceeding MaxVarInt64Size. The reader must not loop forever or read past buffer.
        byte flags = FstBuilder.FlagIsLastArc | FstBuilder.FlagHasTarget;
        byte label = (byte)'x';
        var nodes = new byte[2 + 12];
        nodes[0] = flags;
        nodes[1] = label;
        for (int i = 0; i < 12; i++)
            nodes[2 + i] = 0x80;

        var blob = MakeBlob(rootAddress: 0, count: 1, nodes: nodes);
        var reader = FstReader.Open(blob);

        // Must not throw or loop forever.
        _ = reader.TryGetOutput("x"u8, out _);
        Assert.Empty(reader.EnumerateWithPrefix("x"u8));
    }

    [Fact]
    public void Bogus_RootAddress_Does_Not_Crash()
    {
        // rootAddress points into the header area (before node data).
        var blob = MakeBlob(rootAddress: -5, count: 1, nodes: [0x00]);
        var reader = FstReader.Open(blob);

        Assert.False(reader.TryGetOutput("a"u8, out _));
        Assert.Empty(reader.EnumerateAll());
    }

    [Fact]
    public void Arc_With_Both_VarInts_But_Only_Room_For_One_Does_Not_Crash()
    {
        // Flags say target and output. The target VarInt is a single valid byte,
        // but the output byte is a continuation (0x80) with no following bytes,
        // forcing TryReadVarInt to fail at the buffer boundary.
        byte flags = FstBuilder.FlagIsLastArc | FstBuilder.FlagHasTarget | FstBuilder.FlagHasOutput;
        byte label = (byte)'z';
        var nodes = new byte[4];
        nodes[0] = flags;
        nodes[1] = label;
        nodes[2] = 0x01; // target = 1, a single-byte VarInt
        nodes[3] = 0x80; // continuation — expects more bytes but buffer ends

        var blob = MakeBlob(rootAddress: 0, count: 1, nodes: nodes);
        var reader = FstReader.Open(blob);

        // Must not throw.
        _ = reader.TryGetOutput("z"u8, out _);
        Assert.Empty(reader.EnumerateWithPrefix("z"u8));
    }


    /// <summary>
    /// Terms that share common suffixes must survive node deduplication with correct outputs.
    /// The FST builder compiles suffix nodes once and reuses them via hash lookup; this test
    /// ensures that the content comparison guards against any theoretical hash collision.
    /// </summary>
    [Fact]
    public void SuffixSharing_Dedup_Preserves_Outputs()
    {
        // Groups sharing suffixes:
        //   "aaaaa" (1), "baaaa" (2), "caaaa" (3)  -- share "aaaa" suffix
        //   "aaabb" (4), "bbabb" (5), "ccabb" (6)  -- share "abb" suffix
        //   "zzzzz" (7)                             -- unique
        var entries = new (string Key, long Output)[]
        {
            ("aaaaa", 1), ("aaabb", 4), ("baaaa", 2), ("bbabb", 5),
            ("caaaa", 3), ("ccabb", 6), ("zzzzz", 7),
        };
        var blob = Build(entries);
        var reader = FstReader.Open(blob);
        Assert.Equal(entries.Length, reader.Count);

        foreach (var (key, expectedOutput) in entries)
        {
            var keyBytes = Encoding.UTF8.GetBytes(key);
            Assert.True(reader.TryGetOutput(keyBytes, out long got),
                $"Lookup failed for '{key}'");
            Assert.Equal(expectedOutput, got);
        }
    }

    [Theory(DisplayName = "FST: A walk finds keys that end on an arc without a next node")]
    [InlineData("", "ab=13|ac=14")]
    [InlineData("a", "ab=13|ac=14")]
    [InlineData("ab", "ab=13")]
    [InlineData("abc", "")]
    [InlineData("b", "")]
    public void Visit_ArcWithoutNextNode(string qualifier, string expected)
    {
        // The writer always adds a node, but a reader accepts a dictionary without it.
        var blob = MakeBlob(rootAddress: 6, count: 2, nodes:
        [
            FstBuilder.FlagHasOutput, (byte)'b', 3,
            FstBuilder.FlagHasOutput | FstBuilder.FlagIsLastArc, (byte)'c', 4,
            FstBuilder.FlagHasTarget | FstBuilder.FlagHasOutput | FstBuilder.FlagIsLastArc, (byte)'a', 0, 10,
        ]);
        var reader = FstReader.Open(blob);
        var visitor = new ListVisitor([]);
        reader.Visit(default(AnyKeyAutomaton), Encoding.UTF8.GetBytes(qualifier), ref visitor);

        Assert.Equal(expected, string.Join('|', visitor.Found));
        Assert.Equal(expected, string.Join('|', reader.EnumerateWithPrefix(Encoding.UTF8.GetBytes(qualifier))
            .Select(static hit => $"{Encoding.UTF8.GetString(hit.Key)}={hit.Output}")));
    }

    private readonly struct ListVisitor(List<string> found) : IFstVisitor
    {
        internal List<string> Found => found;
        public void Visit(ReadOnlySpan<byte> key, long output, int finalState) => found.Add($"{Encoding.UTF8.GetString(key)}={output}");
    }

    private static byte[] MakeBlob(long rootAddress, long count, byte[] nodes)
    {
        // Build a minimal FST1 blob: [magic 4B][rootAddress VarInt][count VarInt][nodes...]
        int headerSize = 4 + FstBuilder.VarIntSize(rootAddress) + FstBuilder.VarIntSize(count);
        var blob = new byte[headerSize + nodes.Length];
        "FST1"u8.CopyTo(blob);
        int pos = 4;
        pos += FstBuilder.WriteVarInt(blob, pos, rootAddress);
        FstBuilder.WriteVarInt(blob, pos, count);
        Buffer.BlockCopy(nodes, 0, blob, headerSize, nodes.Length);
        return blob;
    }

    /// <summary>
    /// A changed target once led back to its own node: listing terms then used all memory, and the recursive walks
    /// ended the process with a stack overflow. This tries every single changed bit, and values near each
    /// byte's own position, which are the ones that lead back.
    /// </summary>
    [Fact(DisplayName = "FST: No changed byte makes a lookup run for ever or fail with an unexpected error")]
    public void ChangedByte_EveryLookupEnds()
    {
        string[] terms = ["body\0alpha", "body\0alphabet", "body\0beta", "body\0bet", "body\0zeta", "id\01", "id\012", "id\02"];
        var builder = new FstBuilder();
        long next = 300;
        foreach (string term in terms.Order(StringComparer.Ordinal))
            builder.Add(System.Text.Encoding.UTF8.GetBytes(term), next += 1000);
        byte[] valid = builder.Finish();

        byte[] body = "body\0"u8.ToArray();
        var lookups = new (string Name, Action<FstReader> Run)[]
        {
            ("exact", static reader => { foreach (byte[] key in new[] { "body\0alpha"u8.ToArray(), "id\02"u8.ToArray() }) reader.TryGetOutput(key, out _); }),
            ("all", static reader => Consume(reader.EnumerateAll())),
            ("prefix", reader => Consume(reader.EnumerateWithPrefix(body))),
            ("prefix outputs", reader => Consume(reader.EnumerateOutputsWithPrefix(body))),
            ("collected prefix", reader => reader.CollectOutputsWithPrefix(body, [])),
            ("contains", reader => Consume(reader.EnumerateContainsOutputs(body, "et"u8))),
            ("collected contains", reader => reader.CollectContainsOutputs(body, "et"u8, [])),
            ("contains keys", reader => reader.CollectContainsKeys(body, "et"u8, [])),
            ("wildcard", reader => Consume(reader.IntersectAutomaton(new WildcardAutomaton("*et*"), body))),
            ("wildcard outputs", reader => Consume(reader.IntersectAutomatonOutputs(new WildcardAutomaton("*et*"), body))),
            ("collected wildcard", reader => reader.CollectIntersectOutputs(new WildcardAutomaton("*et*"), body, [])),
        };

        int refused = 0;
        for (int offset = 0; offset < valid.Length; offset++)
        {
            var values = Enumerable.Range(0, 8).Select(bit => valid[offset] ^ 1 << bit)
                .Concat(Enumerable.Range(offset - 6, 8).Select(static value => value & 0xFF));
            foreach (int value in values)
            {
                byte[] damaged = (byte[])valid.Clone();
                damaged[offset] = (byte)value;
                foreach (var (name, run) in lookups)
                {
                    try { run(FstReader.Open(damaged)); }
                    catch (InvalidDataException) { refused++; }
                    catch (Exception exception) { Assert.Fail($"Byte {offset} = {value}, {name}: {exception}"); }
                }
            }
        }

        Assert.True(refused > lookups.Length, "No damage was refused.");

        static void Consume<TItem>(IEnumerable<TItem> items) { foreach (var _ in items) { } }
    }

    [Fact(DisplayName = "Dictionary: A very long key does not overflow the stack")]
    public void LongKeys_AreCollected()
    {
        // The last byte differs, so the walk also has to come back from the bottom.
        string longKey = "x" + new string('a', 200_000);
        var reader = FstReader.Open(Build([(longKey + "b", 1), (longKey + "c", 2), ("y", 3)]));
        List<long> prefixed = [], matching = [], sink = [], containing = [], withoutLineFeeds = [];
        List<(byte[] Key, long Output)> keys = [];

        reader.CollectOutputsWithPrefix("x"u8, prefixed);
        reader.CollectIntersectOutputs(new WildcardAutomaton("x*c"), default, matching);
        reader.CollectIntersectOutputs(new WildcardAutomaton("x*"), default, sink);
        reader.CollectContainsOutputs(default, "ab"u8, containing);
        reader.CollectContainsOutputs(default, "xa"u8, withoutLineFeeds, skipLineFeedKeys: true);
        reader.CollectContainsKeys(default, "ac"u8, keys);

        Assert.Equal([1, 2], prefixed);
        Assert.Equal([2], matching);
        Assert.Equal([1, 2], sink);
        Assert.Equal([1], containing);
        Assert.Equal([1, 2], withoutLineFeeds);
        Assert.Equal(longKey + "c", Encoding.UTF8.GetString(Assert.Single(keys).Key));
    }

    [Fact(DisplayName = "Dictionary: Collecting returns what enumerating every key returns")]
    public void Collecting_MatchesEnumeration()
    {
        var random = new Random(11); // NOSONAR: S2245, repeatable test data, not security.
        for (int round = 0; round < 40; round++)
        {
            var words = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < 150; i++)
                words.Add(string.Concat(Enumerable.Range(0, random.Next(1, 9)).Select(_ => "ab\nc"[random.Next(4)])));
            (string Key, long Output)[] entries = [.. words.Select((word, index) => (word, (long)index * 7))];
            var reader = FstReader.Open(Build(entries));

            foreach (string text in (string[])["a", "ab", "b", "cab", "ca"])
            {
                byte[] needle = Encoding.UTF8.GetBytes(text);
                List<long> prefixed = [], matching = [], containing = [], withoutLineFeeds = [];
                List<(byte[] Key, long Output)> keys = [];
                reader.CollectOutputsWithPrefix(needle, prefixed);
                reader.CollectIntersectOutputs(new WildcardAutomaton($"*{text}?c*"), default, matching);
                reader.CollectContainsOutputs(default, needle, containing);
                reader.CollectContainsOutputs(default, needle, withoutLineFeeds, skipLineFeedKeys: true);
                reader.CollectContainsKeys(default, needle, keys);

                Assert.Equal(Outputs(key => key.StartsWith(text, StringComparison.Ordinal)), prefixed.Order());
                Assert.Equal(Outputs(key => Rowles.LeanCorpus.Search.Queries.WildcardQuery.Matches(key, $"*{text}?c*")), matching.Order());
                Assert.Equal(Outputs(key => key.Contains(text, StringComparison.Ordinal)), containing.Order());
                Assert.Equal(Outputs(key => key.Contains(text, StringComparison.Ordinal) && !key.Contains('\n')), withoutLineFeeds.Order());
                Assert.Equal(Outputs(key => key.Contains(text, StringComparison.Ordinal)), keys.Select(static hit => hit.Output).Order());
            }

            IEnumerable<long> Outputs(Func<string, bool> matches)
                => entries.Where(entry => matches(entry.Key)).Select(static entry => entry.Output).Order();
        }
    }

    #endregion
}
