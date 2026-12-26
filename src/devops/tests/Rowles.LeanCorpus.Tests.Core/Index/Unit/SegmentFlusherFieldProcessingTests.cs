namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Unit tests for the pure field-processing helpers in <see cref="SegmentFlusher"/>:
/// multi-value sort selection, dense column materialisation, and vector quantisation parameters.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Index)]
public sealed class SegmentFlusherFieldProcessingTests
{
    [Fact]
    public void SelectNumericValue_Min_ReturnsLowest()
    {
        Assert.Equal(1.5, SegmentFlusher.SelectNumericValue(new double[] { 3.5, 1.5, 2.5 }, SortValueSelector.Min));
    }

    [Fact]
    public void SelectNumericValue_Max_ReturnsHighest()
    {
        Assert.Equal(3.5, SegmentFlusher.SelectNumericValue(new double[] { 3.5, 1.5, 2.5 }, SortValueSelector.Max));
    }

    [Fact]
    public void SelectInt64Value_Min_ReturnsLowest()
    {
        Assert.Equal(10L, SegmentFlusher.SelectInt64Value(new long[] { 30L, 10L, 20L }, SortValueSelector.Min));
    }

    [Fact]
    public void SelectInt64Value_Max_ReturnsHighest()
    {
        Assert.Equal(30L, SegmentFlusher.SelectInt64Value(new long[] { 30L, 10L, 20L }, SortValueSelector.Max));
    }

    [Fact]
    public void DenseMultiValueColumns_DensifiesSparseColumns()
    {
        var source = new Dictionary<string, Dictionary<int, List<string>>>
        {
            ["tags"] = new() { [0] = ["a", "b"], [2] = ["c"] }
        };

        var dense = SegmentFlusher.DenseMultiValueColumns(source, 3)
            .Select(static column => (column.Key, column.Value.Take(3).ToArray()));

        var (field, tags) = Assert.Single(dense);
        Assert.Equal("tags", field);
        Assert.Equal(new[] { "a", "b" }, tags[0]);
        Assert.Null(tags[1]);
        Assert.Equal(new[] { "c" }, tags[2]);
    }

    [Fact]
    public void DenseMultiValueColumns_SkipsOutOfRangeAndEmpty()
    {
        var source = new Dictionary<string, Dictionary<int, List<string>>>
        {
            ["tags"] = new() { [5] = ["x"], [1] = [] }
        };

        var dense = SegmentFlusher.DenseMultiValueColumns(source, 3);

        // No document carried a valid in-range, non-empty value, so the field is omitted.
        Assert.Empty(dense);
    }

    [Fact]
    public void DenseMultiValueColumns_EmptySource_ReturnsEmpty()
    {
        var dense = SegmentFlusher.DenseMultiValueColumns(
            new Dictionary<string, Dictionary<int, List<int>>>(), 10);

        Assert.Empty(dense);
    }

    [Fact]
    public void DenseColumns_FillsEachColumnAfresh()
    {
        var source = new Dictionary<string, List<double>> { ["price"] = [3, 0, 7, 9], ["weight"] = [5], ["stock"] = [] };

        var dense = SegmentFlusher.DenseColumns(source, 3)
            .Select(static column => (column.Key, string.Join(' ', column.Value.Take(3)))).ToArray();

        Assert.Equal([("price", "3 0 7"), ("weight", "5 0 0"), ("stock", "0 0 0")], dense);
    }

    [Fact(DisplayName = "Flush: many columns take no more memory than one")]
    public void DenseMultiValueColumns_ShareOneArray()
    {
        const int docCount = 10_000;
        var source = Enumerable.Range(0, 500).ToDictionary(
            static field => $"field{field}", static field => new Dictionary<int, List<double>> { [field] = [field] });

        long before = GC.GetAllocatedBytesForCurrentThread();
        int columns = 0;
        foreach (var (_, values) in SegmentFlusher.DenseMultiValueColumns(source, docCount))
        {
            Assert.Equal([columns], values[columns]!);
            Assert.True(columns == 0 || values[columns - 1] is null);
            columns++;
        }

        Assert.Equal(500, columns);
        // An array for each column would take 40 MB.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 2_000_000);
    }
}
