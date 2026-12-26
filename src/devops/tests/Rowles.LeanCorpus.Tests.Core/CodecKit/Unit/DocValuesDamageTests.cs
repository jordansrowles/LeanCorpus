using System.Globalization;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Reads small files of every kind of per-document value in every way there is, then changes them in every position. A
/// changed file must be refused when it is opened, or afterwards give the same answer whichever way it is read.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class DocValuesDamageTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int Documents = 6;

    public enum Kind { Numeric, Int64, Sorted, SortedSet, SortedNumeric, Int64SortedNumeric, Binary }

    public static TheoryData<Kind> Kinds => [.. Enum.GetValues<Kind>()];

    [Theory(DisplayName = "DocValues: Every way of reading a file returns what was written")]
    [MemberData(nameof(Kinds))]
    public void EveryRead_ReturnsWhatWasWritten(Kind kind)
    {
        string path = NewPath();
        Assert.Equal(Write(kind, path), Read(kind, path));
    }

    [Theory(DisplayName = "DocValues: A changed file is refused on opening or reads consistently")]
    [MemberData(nameof(Kinds))]
    public void ChangedByte_IsRefusedOrReadsConsistently(Kind kind)
    {
        string path = NewPath();
        Write(kind, path);
        var descriptor = Descriptor(kind);
        byte[] body;
        using (var input = new IndexInput(path))
        using (var session = CodecFileReader.Open(input, descriptor))
            body = session.ReadBody();

        int refused = 0;
        for (int offset = 0; offset < body.Length; offset++)
        {
            byte kept = body[offset];
            foreach (byte value in Enumerable.Range(0, 8).Select(bit => (byte)(kept ^ 1 << bit)).Append((byte)(kept + 1)).Append((byte)(kept - 1)).Distinct())
            {
                body[offset] = value;
                CodecFileWriter.WriteAtomically(path, descriptor, durable: false, output => output.WriteBytes(body));
                var failure = Record.Exception(() =>
                {
                    if (Read(kind, path) is null)
                        refused++;
                });
                Assert.True(failure is null, $"Byte {offset} of {body.Length} changed from {kept} to {value}: {failure}");
            }

            body[offset] = kept;
        }

        Assert.True(refused > body.Length, $"Only {refused} changes to {body.Length} bytes were refused.");
    }

    [Theory(DisplayName = "DocValues: A term number no dictionary could hold is refused")]
    [InlineData(1, 0b1)]
    [InlineData(31, 0x7FFF_FFFF)]
    [InlineData(40, 0x80_0000_0000)]
    [InlineData(63, 0x4000_0000_0000_0000)]
    public void ImpossibleTermNumber_IsRefused(int bits, long number)
    {
        string path = NewPath();
        CodecFileWriter.WriteAtomically(path, DocValuesCodecFiles.Sorted, durable: false, output =>
        {
            // One field called "f", with a value for its only document and one term, "x".
            output.WriteInt32(1);
            output.WriteBytes([1, (byte)'f']);
            output.WriteInt32(0);
            output.WriteInt32(1);
            output.WriteInt32(1);
            output.WriteBytes([1, (byte)'x', (byte)bits]);
            output.WriteBytes(BitConverter.GetBytes(number).AsSpan(0, (bits + 7) / 8));
        });
        using var input = new IndexInput(path);
        Assert.Contains("outside", Assert.Throws<CodecFileException>(() => SortedDocValuesReader.OpenColumns(input, 1)).Message, StringComparison.Ordinal);
    }

    #region Reading

    /// <summary>Describes the values of each document of each field, or returns null when the file cannot be opened.</summary>
    private static List<string>? Read(Kind kind, string path)
    {
        using var input = new IndexInput(path);
        Func<List<string>> describe;
        try
        {
            describe = Open(kind, input);
        }
        catch (Exception exception) when (exception is InvalidDataException or CodecFileException)
        {
            return null;
        }

        // The file has been accepted, so nothing may refuse it now.
        return describe();
    }

    private static Func<List<string>> Open(Kind kind, IndexInput input) => kind switch
    {
        Kind.Numeric => Describe(NumericDocValuesReader.OpenColumns(input, Documents), static column => column.DocumentCount, Values),
        Kind.Int64 => Describe(Int64DocValuesReader.OpenColumns(input, Documents), static column => column.DocumentCount, Values),
        Kind.Sorted => Describe(SortedDocValuesReader.OpenColumns(input, Documents), static column => column.DocumentCount, Values),
        Kind.SortedSet => Describe(SortedSetDocValuesReader.OpenColumns(input, Documents), static column => column.DocumentCount, Values),
        Kind.SortedNumeric => Describe(SortedNumericDocValuesReader.OpenColumns(input, Documents), static column => column.DocumentCount, Values),
        Kind.Int64SortedNumeric => Describe(Int64SortedNumericDocValuesReader.OpenColumns(input, Documents), static column => column.DocumentCount, Values),
        _ => Describe(BinaryDocValuesReader.OpenColumns(input, Documents), static column => column.DocumentCount, Values),
    };

    private static Func<List<string>> Describe<TColumn>(Dictionary<string, TColumn> columns, Func<TColumn, int> count, Func<TColumn, int, string> values)
        => () => [.. columns.OrderBy(static column => column.Key, StringComparer.Ordinal).SelectMany(column =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => values(column.Value, count(column.Value)));
            Assert.Throws<ArgumentOutOfRangeException>(() => values(column.Value, -1));
            return Enumerable.Range(0, count(column.Value)).Select(id => $"{column.Key} {id}: {values(column.Value, id)}");
        })];

    private static string Values(NumericDocValuesColumn column, int id)
    {
        bool stored = column.TryGetValue(id, out double value);
        if ((uint)id < (uint)column.DocumentCount)
        {
            Assert.Equal(column.Presence?.Contains(id) ?? true, stored);
            Same(column.GetValue(id), column.Materialise()[id]);
        }

        if (stored)
            Same(column.GetValue(id), value);
        else
            Assert.True(BitConverter.DoubleToInt64Bits(value) == 0 && column.GetValue(id) is var _);
        return stored ? Text(value) : "";
    }

    private static string Values(Int64DocValuesColumn column, int id)
    {
        bool stored = column.TryGetValue(id, out long value);
        long direct = column.GetValue(id);
        Assert.Equal((column.Presence?.Contains(id) ?? true, stored ? direct : 0, direct), (stored, value, column.Materialise()[id]));
        return stored ? Text(value) : "";
    }

    private static string Values(SortedDocValuesColumn column, int id)
    {
        bool stored = column.TryGetOrdinal(id, out int ordinal);
        string value = column.GetValue(id);
        Assert.Equal((column.Presence?.Contains(id) ?? true, value), (stored, column.Materialise()[id]));
        if (!stored)
        {
            Assert.Equal((-1, ""), (ordinal, value));
            return "";
        }

        Assert.Equal(ordinal, column.GetOrdinal(id));
        Assert.Equal(column.CopyTerms()[ordinal], value);
        Assert.Equal(column.ValueCount, column.CopyTerms().Length);
        return value;
    }

    private static string Values(SortedSetDocValuesColumn column, int id)
    {
        int[] span = column.GetOrdinalSpan(id).ToArray();
        Assert.True((uint)id < (uint)column.DocumentCount || span.Length == 0 && !column.HasValues(id));
        var values = column.GetValues(id);
        RequireList(values);
        Assert.Equal(span, column.GetOrdinals(id));
        Assert.Equal(span.Select(ordinal => column.CopyTerms()[ordinal]), values);
        Assert.Equal(values, column.Materialise()[id]);
        Assert.Equal(values.Count > 0, column.HasValues(id));
        return string.Join(',', values);
    }

    private static string Values(SortedNumericDocValuesColumn column, int id)
    {
        int count = column.GetValueRange(id, out int first);
        Assert.True((uint)id < (uint)column.DocumentCount || (count, first) == (0, 0) && !column.HasValues(id));
        var values = column.GetValues(id);
        RequireList(values);
        string text = string.Join(',', values.Select(Text));
        Assert.Equal(text, string.Join(',', Enumerable.Range(first, count).Select(index => Text(column.GetFlatValue(index)))));
        Assert.Equal(text, string.Join(',', column.Materialise()[id].Select(Text)));
        Assert.Equal(count > 0, column.HasValues(id));
        return text;
    }

    private static string Values(Int64SortedNumericDocValuesColumn column, int id)
    {
        int count = column.GetValueRange(id, out int first);
        Assert.True((uint)id < (uint)column.DocumentCount || (count, first) == (0, 0) && !column.HasValues(id));
        var values = column.GetValues(id);
        RequireList(values);
        Assert.Equal(Enumerable.Range(first, count).Select(column.GetFlatValue), values);
        Assert.Equal(values, column.Materialise()[id]);
        Assert.Equal(count > 0, column.HasValues(id));
        return string.Join(',', values.Select(Text));
    }

    private static string Values(BinaryDocValuesColumn column, int id)
    {
        int count = column.GetValueRange(id, out int first);
        Assert.True((uint)id < (uint)column.DocumentCount || (count, first) == (0, 0) && !column.HasValues(id));
        var values = column.GetValues(id);
        RequireList(values);
        Assert.Equal(Enumerable.Range(0, column.DocumentCount).All(column.HasValues), column.HasValuesForEveryDocument());
        Assert.Equal(count > 0, column.HasValues(id));
        for (int index = 0; index < count; index++)
        {
            byte[] value = column.GetValue(first + index);
            Assert.Equal(value, values[index]);
            Assert.Equal(value, column.Materialise()[id][index]);

            // A buffer that is too small is left alone, and one that is too large is filled only as far as needed.
            byte[] large = new byte[value.Length + 1], small = new byte[Math.Max(0, value.Length - 1)];
            large.AsSpan().Fill(0xEE);
            Assert.Equal(value.Length, column.CopyValue(first + index, large));
            Assert.Equal([.. value, 0xEE], large);
            Assert.Equal(value.Length, column.CopyValue(first + index, small));
            Assert.All(small, static untouched => Assert.Equal(0, untouched));
        }

        int total = column.GetValueRange(column.DocumentCount - 1, out int last) + last;
        foreach (int outside in new[] { -1, total })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => column.GetValue(outside));
            Assert.Throws<ArgumentOutOfRangeException>(() => column.CopyValue(outside, []));
        }

        return string.Join(',', values.Select(Convert.ToHexString));
    }

    private static void RequireList<T>(IReadOnlyList<T> values)
    {
        Assert.Equal(values.Count, values.ToArray().Length);
        Assert.ThrowsAny<Exception>(() => values[values.Count]);
        Assert.ThrowsAny<Exception>(() => values[-1]);
    }

    private static void Same(double expected, double actual) => Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(actual));

    private static string Text(double value) => BitConverter.DoubleToInt64Bits(value).ToString("X16", CultureInfo.InvariantCulture);

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    #endregion

    #region Writing

    private string NewPath() => Path.Combine(fixture.Path, $"{Guid.NewGuid():N}.dv");

    private static CodecFileDescriptor Descriptor(Kind kind) => kind switch
    {
        Kind.Numeric => DocValuesCodecFiles.Numeric,
        Kind.Int64 => DocValuesCodecFiles.Int64,
        Kind.Sorted => DocValuesCodecFiles.Sorted,
        Kind.SortedSet => DocValuesCodecFiles.SortedSet,
        Kind.SortedNumeric => DocValuesCodecFiles.SortedNumeric,
        Kind.Int64SortedNumeric => DocValuesCodecFiles.Int64SortedNumeric,
        _ => DocValuesCodecFiles.Binary,
    };

    /// <summary>
    /// Writes two or three fields: one that needs every bit of its values, one whose values are all equal, and where the
    /// kind allows it one without any. Returns the description that reading them must give.
    /// </summary>
    private static List<string> Write(Kind kind, string path)
    {
        // Documents 1 and 4 have no value in the first field.
        var present = new Dictionary<string, IReadOnlyCollection<int>> { ["all"] = new HashSet<int> { 0, 2, 3, 5 } };
        long[] whole = [long.MinValue, 0, long.MaxValue, -1, 0, 7];
        double[] fractions = [double.MinValue, 0, double.MaxValue, -0.0, 0, 0.5];
        string?[] words = ["pear", null, "apple", "pear", null, "élan"];
        IReadOnlyList<string>?[] sets = [["b", "a"], null, ["c"], ["a", "c", "b"], [], ["a"]];
        IReadOnlyList<byte[]>?[] bytes = [[[1, 2, 3]], null, [[], [255]], [[0]], [], [[9, 9]]];
        switch (kind)
        {
            case Kind.Numeric:
                NumericDocValuesWriter.Write(path, new Dictionary<string, double[]> { ["all"] = fractions, ["same"] = [3, 3, 3, 3, 3, 3] }, Documents, present);
                return Expect(id => present["all"].Contains(id) ? Text(fractions[id]) : "", _ => Text(3.0));
            case Kind.Int64:
                Int64DocValuesWriter.Write(path, new Dictionary<string, long[]> { ["all"] = whole, ["same"] = [3, 3, 3, 3, 3, 3] }, Documents, present);
                return Expect(id => present["all"].Contains(id) ? Text(whole[id]) : "", _ => "3");
            case Kind.Sorted:
                SortedDocValuesWriter.Write(path, new Dictionary<string, string?[]> { ["all"] = words, ["same"] = ["x", "x", "x", "x", "x", "x"] }, Documents);
                return Expect(id => words[id] ?? "", _ => "x");
            case Kind.SortedSet:
                SortedSetDocValuesWriter.Write(path, new Dictionary<string, IReadOnlyList<string>?[]> { ["all"] = sets, ["same"] = [["x"], ["x"], ["x"], ["x"], ["x"], ["x"]] }, Documents);
                return Expect(id => string.Join(',', (sets[id] ?? []).Order(StringComparer.Ordinal)), _ => "x");
            case Kind.SortedNumeric:
                SortedNumericDocValuesWriter.Write(path, new Dictionary<string, IReadOnlyList<double>?[]> { ["all"] = [[2.5, -1], null, [double.MaxValue], [double.MinValue, 0, 4], [], [1]], ["same"] = [[3], [3], [3], [3], [3], [3]] }, Documents);
                return Expect(id => string.Join(',', new double[][] { [-1, 2.5], [], [double.MaxValue], [double.MinValue, 0, 4], [], [1] }[id].Select(Text)), _ => Text(3.0));
            case Kind.Int64SortedNumeric:
                Int64SortedNumericDocValuesWriter.Write(path, new Dictionary<string, IReadOnlyList<long>?[]> { ["all"] = [[25, -1], null, [long.MaxValue], [long.MinValue, 0, 4], [], [1]], ["same"] = [[3], [3], [3], [3], [3], [3]] }, Documents);
                return Expect(id => new[] { "-1,25", "", Text(long.MaxValue), $"{long.MinValue},0,4", "", "1" }[id], _ => "3");
            default:
                BinaryDocValuesWriter.Write(path, new Dictionary<string, IReadOnlyList<byte[]>?[]> { ["all"] = bytes, ["same"] = [[[3]], [[3]], [[3]], [[3]], [[3]], [[3]]] }, Documents);
                return Expect(id => string.Join(',', (bytes[id] ?? []).Select(Convert.ToHexString)), _ => "03");
        }

        static List<string> Expect(Func<int, string> all, Func<int, string> same)
            => [.. Enumerable.Range(0, Documents).Select(id => $"all {id}: {all(id)}"), .. Enumerable.Range(0, Documents).Select(id => $"same {id}: {same(id)}")];
    }

    #endregion
}
