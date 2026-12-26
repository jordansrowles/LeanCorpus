using System.Diagnostics;
using System.Collections.Concurrent;
using Rowles.LeanCorpus.Codecs.PackedBkd.Internal;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class PackedBkdWriterTests
{
    [Theory(DisplayName = "Packed BKD field names use strict ordinal UTF-8 prefix ordering")]
    [InlineData("a", "aa")]
    [InlineData("a", "ab")]
    [InlineData("é", "ê")]
    [InlineData("é", "😀")]
    [InlineData("😀", "😀a")]
    [InlineData("\uE000", "😀")] // The other way round when UTF-16 units are compared.
    public void FieldNameComparer_OrdersPrefixesAndUnicode(string lower, string higher)
    {
        Assert.True(PackedBkdFieldNameComparer.Instance.Compare(lower, higher) < 0);
        Assert.True(PackedBkdFieldNameComparer.Instance.Compare(higher, lower) > 0);
    }

    [Fact(DisplayName = "Packed BKD comparer validates identical invalid names")]
    public void FieldNameComparer_RejectsInvalidUtf16EvenForSameReference()
    {
        // A lone high surrogate cannot be encoded by the strict UTF-8 field-name codec.
        string invalid = "\uD800";
        Assert.Throws<ArgumentException>(() => PackedBkdFieldNameComparer.Instance.Compare(invalid, invalid));
    }

    [Fact(DisplayName = "DWPT packed BKD capacity is tracked without metadata enumeration")]
    public void DocumentsWriterTracksPackedBkdCapacity()
    {
        var dwpt = new DocumentsWriterPerThread(
            new WhitespaceAnalyser(),
            new Dictionary<string, IAnalyser>(),
            new IndexWriterConfig { DurableCommits = false });
        try
        {
            long before = dwpt.EstimatedRamBytes;
            Span<byte> packed = stackalloc byte[8];
            XYEncodingUtils.Encode(12, packed[..4]);
            XYEncodingUtils.Encode(34, packed[4..]);
            dwpt.AddPackedBkdValue("location", PackedBkdConfig.Point2D(), packed, 0);
            Assert.True(dwpt.EstimatedRamBytes > before);

            // 100,000 points of eight bytes with a four byte document number need the buffer to grow many times.
            for (int document = 1; document < 100_000; document++)
                dwpt.AddPackedBkdValue("location", PackedBkdConfig.Point2D(), packed, document);
            Assert.InRange(dwpt.EstimatedRamBytes - before, 1_200_000, 3_000_000);
        }
        finally
        {
            dwpt.Dispose();
        }
        Assert.Equal(0, dwpt.EstimatedRamBytes);
    }

    [Fact(DisplayName = "Packed BKD document remapping preserves the known unique count")]
    public void FieldBuffer_RemapPreservesKnownUniqueDocumentCount()
    {
        using var buffer = PackedBkdTestSupport.CreateBuffer(reverse: false);
        Assert.Equal(10, buffer.UniqueDocumentCount);

        buffer.RemapDocumentIds([9, 8, 7, 6, 5, 4, 3, 2, 1, 0]);

        Assert.False(buffer.DocumentIdsAreOrdered);
        Assert.Equal(10, buffer.UniqueDocumentCount);
        int recordLength = buffer.Records.Length / buffer.Count;
        Assert.Equal([9, 8, 7, 6, 5, 4, 3, 2, 1, 0],
            Enumerable.Range(0, 10).Select(point => buffer.GetDocId(buffer.Records.Slice(point * recordLength, recordLength))));
    }

    [Fact(DisplayName = "Packed BKD writes deterministic multidimensional fields")]
    public void WriterReader_RoundTripsAndIsDeterministic()
    {
        string directory = PackedBkdTestSupport.CreateDirectory();
        try
        {
            var random = new Random(7); // NOSONAR: S2245, repeatable test data.
            var points = Enumerable.Range(0, 200).Select(_ => new XYPoint(random.Next(20), random.Next(-30, 5))).ToArray();
            using var first = new PackedBkdFieldBuffer(PackedBkdConfig.Point2D(maxPointsPerLeaf: 4));
            using var second = new PackedBkdFieldBuffer(PackedBkdConfig.Point2D(maxPointsPerLeaf: 4));
            for (int i = 0; i < points.Length; i++)
            {
                int last = points.Length - 1 - i;
                PackedBkdTestSupport.AppendPoint(first, points[i].X, points[i].Y, i);
                PackedBkdTestSupport.AppendPoint(second, points[last].X, points[last].Y, last);
            }

            string firstPath = Path.Combine(directory, "first.pbkd");
            string secondPath = Path.Combine(directory, "second.pbkd");
            PackedBkdWriter.Write(firstPath, new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = first });
            PackedBkdWriter.Write(secondPath, new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = second });
            Assert.Equal(File.ReadAllBytes(firstPath), File.ReadAllBytes(secondPath));

            using var reader = PackedBkdReader.Open(firstPath);
            var metadata = reader.GetFieldMetadata("location");
            Assert.Equal(200, metadata.PointCount);
            Assert.Equal(200, metadata.DocumentCount);
            Assert.Equal(2, metadata.Config.Dimensions);
            Assert.True(metadata.LeafCount > 1);

            for (int query = 0; query < 50; query++)
            {
                var minimum = new XYPoint(random.Next(20), random.Next(-30, 5));
                var maximum = new XYPoint(minimum.X + random.Next(12), minimum.Y + random.Next(12));
                var visitor = new PackedBkdTestSupport.RangeVisitor(minimum, maximum);
                Assert.True(reader.Intersect("location", ref visitor));
                Assert.Equal(
                    Enumerable.Range(0, points.Length).Where(i => points[i].X >= minimum.X && points[i].X <= maximum.X
                        && points[i].Y >= minimum.Y && points[i].Y <= maximum.Y),
                    visitor.Documents.Order());
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Packed BKD spill files are cleaned after success")]
    public void Writer_SpillPathIsCleaned()
    {
        string directory = PackedBkdTestSupport.CreateDirectory();
        try
        {
            string path = Path.Combine(directory, "spill.pbkd");
            using var buffer = PackedBkdTestSupport.CreateBuffer(reverse: false);
            using var builds = new CapturedBuilds();
            PackedBkdWriter.Write(path,
                new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = buffer },
                new PackedBkdBuildOptions(1024, directory, ForceSpill: true));
            Assert.Equal(["spill"], builds.Paths);
            Assert.Equal([path], Directory.EnumerateFileSystemEntries(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Packed BKD in-memory and spill builds are byte-identical")]
    public void Writer_SpillBuildMatchesInMemoryBuild()
    {
        string directory = PackedBkdTestSupport.CreateDirectory();
        try
        {
            string memoryPath = Path.Combine(directory, "memory.pbkd");
            string spillPath = Path.Combine(directory, "spill.pbkd");
            using var memory = PackedBkdTestSupport.CreateBuffer(reverse: false);
            using var spill = PackedBkdTestSupport.CreateBuffer(reverse: false);
            using var builds = new CapturedBuilds();
            PackedBkdWriter.Write(memoryPath, new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = memory });
            PackedBkdWriter.Write(spillPath, new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = spill },
                new PackedBkdBuildOptions(1024, directory, ForceSpill: true));

            Assert.Equal(["memory", "spill"], builds.Paths);
            Assert.Equal(File.ReadAllBytes(memoryPath), File.ReadAllBytes(spillPath));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.spill"));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.leaf"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Packed BKD reports a build peak within the hard memory budget")]
    public void Writer_ReportsBuildPeakWithinBudget()
    {
        string directory = PackedBkdTestSupport.CreateDirectory();
        var captured = new ConcurrentBag<Activity>();
        using var testSource = new ActivitySource("Rowles.LeanCorpus.Tests.PackedBkd");
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name is "Rowles.LeanCorpus" or "Rowles.LeanCorpus.Tests.PackedBkd",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity => captured.Add(activity)
        };
        ActivitySource.AddActivityListener(listener);
        try
        {
            const long budget = 64L * 1024;
            using var scope = testSource.StartActivity("packed-bkd-budget-test")
                ?? throw new InvalidOperationException("The Packed BKD test scope activity could not be started.");
            string path = Path.Combine(directory, "budget.pbkd");
            using var buffer = PackedBkdTestSupport.CreateBuffer(reverse: false);
            PackedBkdWriter.Write(
                path,
                new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = buffer },
                new PackedBkdBuildOptions(budget, directory));

            Activity activity = Assert.Single(captured,
                candidate => candidate.RootId == scope.RootId
                    && candidate.OperationName == LeanCorpusActivitySource.PackedBkdBuild);
            long peak = Assert.IsType<long>(activity.GetTagItem("packed_bkd.build_peak_bytes"));
            // The points themselves are counted, so the peak is never less than their size.
            Assert.InRange(peak, buffer.Count * sizeof(int), budget);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Packed BKD preflight selects spill before renting the full order vector")]
    public void Writer_PreflightSelectsSpillAtMemoryBoundary()
    {
        string directory = PackedBkdTestSupport.CreateDirectory();
        try
        {
            const long budget = 8L * 1024;
            using var builds = new CapturedBuilds();
            using var buffer = new PackedBkdFieldBuffer(PackedBkdConfig.Point2D(maxPointsPerLeaf: 2));
            for (int document = 0; document < 256; document++)
                PackedBkdTestSupport.AppendPoint(buffer, document, document, document);

            string spillPath = Path.Combine(directory, "preflight-spill.pbkd");
            string memoryPath = Path.Combine(directory, "preflight-memory.pbkd");
            var fields = new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = buffer };
            PackedBkdWriter.Write(spillPath, fields, new PackedBkdBuildOptions(budget, directory));
            PackedBkdWriter.Write(memoryPath, fields, new PackedBkdBuildOptions(1024 * 1024, directory));

            Assert.Equal(["spill", "memory"], builds.Paths);
            Assert.InRange(Assert.IsType<long>(builds.All[0].GetTagItem("packed_bkd.build_peak_bytes")), 0, budget);
            Assert.Equal(File.ReadAllBytes(memoryPath), File.ReadAllBytes(spillPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Packed BKD writes multiple fields in UTF-8 ordinal order")]
    public void Writer_OrdersMultipleFieldsDeterministically()
    {
        string directory = PackedBkdTestSupport.CreateDirectory();
        try
        {
            string path = Path.Combine(directory, "multiple-fields.pbkd");
            string[] expected = ["a", "aa", "ab", "zeta", "é", "ê", "\uE000", "😀", "😀a"];
            var buffers = new Dictionary<string, PackedBkdFieldBuffer>(StringComparer.Ordinal);
            try
            {
                foreach (string name in expected.Reverse())
                    buffers.Add(name, PackedBkdTestSupport.CreateBuffer(reverse: false));
                PackedBkdWriter.Write(path, buffers);
            }
            finally
            {
                foreach (var buffer in buffers.Values)
                    buffer.Dispose();
            }

            using var input = new IndexInput(path);
            using var session = CodecFileReader.Open(input, PackedBkdCodecFiles.Descriptor, ownsInput: true);
            using var body = session.OpenBodyInput();
            body.Seek(body.Length - 16);
            _ = body.ReadInt32();
            Assert.Equal(expected.Length, body.ReadInt32());
            long directoryOffset = body.ReadInt64();
            body.Seek(directoryOffset);
            Assert.Equal(expected.Length, body.ReadInt32());
            foreach (string name in expected)
            {
                Assert.Equal(name, body.ReadLengthPrefixedString());
                _ = body.ReadInt64();
                _ = body.ReadInt64();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Packed BKD writes nothing when already cancelled")]
    public void Writer_AlreadyCancelled_WritesNothing()
    {
        string directory = PackedBkdTestSupport.CreateDirectory();
        try
        {
            using var buffer = PackedBkdTestSupport.CreateBuffer(reverse: false);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Assert.Throws<OperationCanceledException>(() => PackedBkdWriter.Write(
                Path.Combine(directory, "cancelled.pbkd"),
                new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = buffer },
                new PackedBkdBuildOptions(1024, directory, ForceSpill: true, CancellationToken: cancellation.Token)));
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Packed BKD active in-memory cancellation cleans output and preserves the source")]
    public async Task Writer_ActiveMemoryCancellationCleansOutput()
        => await AssertActiveCancellationCleansAsync(forceSpill: false);

    [Fact(DisplayName = "Packed BKD active spill cancellation cleans output and preserves the source")]
    public async Task Writer_ActiveSpillCancellationCleansOutput()
        => await AssertActiveCancellationCleansAsync(forceSpill: true);

    [Fact(DisplayName = "Packed BKD failed spill setup removes the output and preserves the source buffer")]
    public void Writer_FailedSpillSetupCleansOutput()
    {
        string directory = PackedBkdTestSupport.CreateDirectory();
        try
        {
            string blockedPath = Path.Combine(directory, "spill-blocker");
            File.WriteAllBytes(blockedPath, [1]);
            string path = Path.Combine(directory, "failed.pbkd");
            using var buffer = PackedBkdTestSupport.CreateBuffer(reverse: false);
            var error = Assert.ThrowsAny<IOException>(() => PackedBkdWriter.Write(
                path,
                new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = buffer },
                new PackedBkdBuildOptions(1024, blockedPath, ForceSpill: true)));
            Assert.Contains(blockedPath, error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(path));
            Assert.Equal(10, buffer.Count);
            buffer.Append(buffer.Records[..8], 10);
            Assert.Equal(11, buffer.Count);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Packed BKD supports the legal leaf size extremes")]
    public void Writer_SupportsLeafSizeExtremes()
    {
        string directory = PackedBkdTestSupport.CreateDirectory();
        try
        {
            foreach (int leafSize in new[] { 1, 4096 })
            {
                string path = Path.Combine(directory, $"leaf-{leafSize}.pbkd");
                using var buffer = new PackedBkdFieldBuffer(PackedBkdConfig.Point2D(maxPointsPerLeaf: leafSize));
                for (int document = 0; document < 3; document++)
                    PackedBkdTestSupport.AppendPoint(buffer, document, document + 10, document);
                PackedBkdWriter.Write(path, new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = buffer });
                using var reader = PackedBkdReader.Open(path);
                Assert.Equal(leafSize == 1 ? 3 : 1, reader.GetFieldMetadata("location").LeafCount);
                for (int document = 0; document < 3; document++)
                {
                    var visitor = new PackedBkdTestSupport.RangeVisitor(new XYPoint(document, document + 10), new XYPoint(document, document + 10));
                    Assert.True(reader.Intersect("location", ref visitor));
                    Assert.Equal([document], visitor.Documents);
                }
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Packed BKD rejects an impossible build budget without leaving spill files")]
    public void Writer_RejectsInsufficientBuildBudgetWithoutSpill()
    {
        string directory = PackedBkdTestSupport.CreateDirectory();
        try
        {
            string path = Path.Combine(directory, "insufficient-budget.pbkd");
            using var buffer = new PackedBkdFieldBuffer(PackedBkdConfig.Point2D(maxPointsPerLeaf: 4096));
            PackedBkdTestSupport.AppendPoint(buffer, 0, 0, 0);
            Assert.Throws<ArgumentOutOfRangeException>(() => PackedBkdWriter.Write(
                path,
                new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = buffer },
                new PackedBkdBuildOptions(1024, directory, ForceSpill: true)));
            Assert.False(File.Exists(path));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.spill"));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.leaf"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task AssertActiveCancellationCleansAsync(bool forceSpill)
    {
        string directory = PackedBkdTestSupport.CreateDirectory();
        try
        {
            const int pointCount = 1_000_000;
            string path = Path.Combine(directory, forceSpill ? "active-spill-cancelled.pbkd" : "active-memory-cancelled.pbkd");
            using var buffer = CreateLargeBuffer(pointCount);
            using var cancellation = new CancellationTokenSource();
            using var scope = new Activity("packed-bkd-active-cancellation").Start();
            var boundsScanStarted = new TaskCompletionSource<(string BuildPath, int PointCount, long SpillBytes, bool LeafExists)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var listener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == "Rowles.LeanCorpus",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = activity =>
                {
                    if (activity.OperationName != LeanCorpusActivitySource.PackedBkdBoundsScan
                        || activity.TraceId != scope.TraceId
                        || activity.GetTagItem("packed_bkd.points_scanned") is not 1)
                        return;

                    string? spillPath = Directory.EnumerateFiles(directory, "*.spill").SingleOrDefault();
                    var observed = (
                        (string)activity.GetTagItem("packed_bkd.build_path")!,
                        (int)activity.GetTagItem("packed_bkd.point_count")!,
                        spillPath is null ? 0L : new FileInfo(spillPath).Length,
                        Directory.EnumerateFiles(directory, "*.leaf").Any());
                    cancellation.Cancel();
                    boundsScanStarted.TrySetResult(observed);
                }
            };
            ActivitySource.AddActivityListener(listener);

            Task write = Task.Run(() => PackedBkdWriter.Write(
                path,
                new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = buffer },
                new PackedBkdBuildOptions(
                    MemoryBudgetBytes: forceSpill ? 64L * 1024 * 1024 : 512L * 1024 * 1024,
                    SpillDirectory: directory,
                    ForceSpill: forceSpill,
                    CancellationToken: cancellation.Token)));

            var observed = await boundsScanStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.Equal(forceSpill ? "spill" : "memory", observed.BuildPath);
            Assert.Equal(pointCount, observed.PointCount);
            Assert.Equal(forceSpill ? (long)pointCount * buffer.Config.RecordBytes : 0L, observed.SpillBytes);
            Assert.Equal(forceSpill, observed.LeafExists);
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await write.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            Assert.False(File.Exists(path));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.spill"));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.leaf"));
            Assert.Empty(Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories));
            Assert.Equal(pointCount, buffer.Count);
            PackedBkdTestSupport.AppendPoint(buffer, 0, 0, pointCount);
            Assert.Equal(pointCount + 1, buffer.Count);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static PackedBkdFieldBuffer CreateLargeBuffer(int pointCount)
    {
        var buffer = new PackedBkdFieldBuffer(PackedBkdConfig.Point2D(maxPointsPerLeaf: 512));
        Span<byte> packed = stackalloc byte[8];
        for (int point = 0; point < pointCount; point++)
        {
            XYEncodingUtils.Encode(point % 10_000, packed[..4]);
            XYEncodingUtils.Encode(point / 10_000, packed[4..]);
            buffer.Append(packed, point / 2);
        }
        return buffer;
    }

    /// <summary>The builds of this test, in order, as their activities report them.</summary>
    private sealed class CapturedBuilds : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly ActivityTraceId _trace;
        private readonly Activity _scope;
        private readonly ConcurrentQueue<Activity> _builds = new();

        internal CapturedBuilds()
        {
            _scope = new Activity("packed-bkd-test").SetIdFormat(ActivityIdFormat.W3C).Start();
            _trace = _scope.TraceId;
            _listener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == "Rowles.LeanCorpus",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (activity.TraceId == _trace && activity.OperationName == LeanCorpusActivitySource.PackedBkdBuild)
                        _builds.Enqueue(activity);
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        internal Activity[] All => [.. _builds];
        internal IEnumerable<object?> Paths => All.Select(static build => build.GetTagItem("packed_bkd.build_path"));

        public void Dispose()
        {
            _listener.Dispose();
            _scope.Dispose();
        }
    }

    [Theory(DisplayName = "Packed BKD cancellation at any time leaves either nothing or the whole file")]
    [InlineData(false)]
    [InlineData(true)]
    public void Writer_CancellationAtAnyTimeCleansOutput(bool forceSpill)
    {
        const int Points = 150_000;
        const int Moments = 10;
        string directory = PackedBkdTestSupport.CreateDirectory();
        try
        {
            string path = Path.Combine(directory, "cancelled.pbkd");
            using var buffer = CreateLargeBuffer(Points);
            var watch = Stopwatch.StartNew();
            Write(CancellationToken.None);
            TimeSpan whole = watch.Elapsed;
            byte[] expected = File.ReadAllBytes(path);
            File.Delete(path);

            for (int moment = 0; moment < Moments; moment++)
            {
                using var cancellation = new CancellationTokenSource();
                if (moment == 0)
                    cancellation.Cancel();
                else
                    cancellation.CancelAfter(whole * moment / Moments);

                Exception? error = Record.Exception(() => Write(cancellation.Token));
                if (error is null)
                {
                    Assert.NotEqual(0, moment);
                    Assert.Equal([path], Directory.EnumerateFileSystemEntries(directory));
                    Assert.Equal(expected, File.ReadAllBytes(path));
                    File.Delete(path);
                }
                else
                {
                    Assert.IsAssignableFrom<OperationCanceledException>(error);
                    Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
                }

                Assert.Equal(Points, buffer.Count);
            }

            void Write(CancellationToken cancellationToken) => PackedBkdWriter.Write(
                path,
                new Dictionary<string, PackedBkdFieldBuffer> { ["location"] = buffer },
                new PackedBkdBuildOptions(MemoryBudgetBytes: 64L * 1024 * 1024, SpillDirectory: directory, ForceSpill: forceSpill, CancellationToken: cancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
