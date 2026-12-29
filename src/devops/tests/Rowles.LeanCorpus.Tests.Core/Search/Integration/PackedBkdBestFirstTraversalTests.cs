using System.Buffers.Binary;
using Rowles.LeanCorpus.Codecs.PackedBkd;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.XY;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Xunit;

namespace Rowles.LeanCorpus.Tests.Core.Search.Sorting;

[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class PackedBkdBestFirstTraversalTests : IDisposable
{
    private readonly string _path = RepositoryTemporaryStorage.NewPath("tests", "leancorpus_best_first_");

    public void Dispose()
        => TestDirectoryFixture.TryDeleteDirectory(_path);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TraversalVisitsNearestFrontierFirstAndPrunesStrictlyWorseCells(bool nearestIsHighest)
    {
        using (var directory = new MMapDirectory(_path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { BKDMaxLeafSize = 2 }))
        {
            for (int i = 0; i < 64; i++)
            {
                var document = new LeanDocument();
                document.Add(new XYPointField("position", i, 0));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searchDirectory = new MMapDirectory(_path);
        using var searcher = new IndexSearcher(searchDirectory);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        var visitor = new FirstPointVisitor { NearestIsHighest = nearestIsHighest };
        Assert.True(reader.TraversePackedBkdBestFirst("position", ref visitor, out PackedBkdTraversalStats stats));

        Assert.True(visitor.FirstPointSeen);
        // The first point seen is of the nearest leaf, at whichever end of the tree that is.
        Assert.InRange(visitor.FirstDocument, nearestIsHighest ? 60 : 0, nearestIsHighest ? 63 : 3);
        Assert.True(stats.CellsPruned > 0);
        Assert.True(stats.DocumentsVisited < reader.MaxDoc);
    }

    private struct FirstPointVisitor : IPackedBkdBestFirstVisitor
    {
        private double _worstCandidateDistance;

        internal bool NearestIsHighest { get; init; }

        internal int FirstDocument { get; private set; }

        internal bool FirstPointSeen { get; private set; }

        public double WorstCandidateDistance => _worstCandidateDistance;

        public bool HasFullCandidateSet => FirstPointSeen;

        public bool ShouldStop => false;

        public int CurrentCandidateCount => FirstPointSeen ? 1 : 0;

        public int PeakCandidateCount => CurrentCandidateCount;

        public long ExactDistanceCalculations => 0;

        public long FilterCandidatesRejected => 0;

        public long CandidateUpdates => CurrentCandidateCount;

        public double GetLowerBoundDistance(uint minimumX, uint maximumX, uint minimumY, uint maximumY)
            => NearestIsHighest ? uint.MaxValue - (double)maximumX : minimumX;

        public void Visit(int documentId, ReadOnlySpan<byte> packedValue)
        {
            if (FirstPointSeen)
                return;
            uint x = BinaryPrimitives.ReadUInt32BigEndian(packedValue);
            _worstCandidateDistance = NearestIsHighest ? uint.MaxValue - (double)x : x;
            FirstDocument = documentId;
            FirstPointSeen = true;
        }
    }
}
