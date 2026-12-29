using System.Reflection;
using System.Threading.Tasks;
using Rowles.LeanCorpus.Codecs.Hnsw;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class SegmentReaderVectorFirstTouchTests : IDisposable
{
    private const int VectorFieldCount = 4;
    private const int DocumentCount = 64;
    private readonly string _path = RepositoryTemporaryStorage.NewPath("tests", "ll-vector-first-touch-");

    [Fact]
    public void FirstTouchForOneField_DoesNotWaitForAnotherFieldInitialisation()
    {
        SegmentInfo info = BuildIndex();
        using var directory = new MMapDirectory(_path);
        using var reader = new SegmentReader(directory, info);
        using var lease = reader.AcquireReadLease();
        SegmentReaderState state = lease.State;

        using var otherStarted = new ManualResetEventSlim();
        Task<HnswGraph?> other;
        Task<HnswGraph?> load;
        bool loaded;
        bool otherWaited;
        object otherLock = VectorFieldInternals.LoadLock(state, FieldName(0));
        Monitor.Enter(otherLock);
        try
        {
            // The first field stays in the middle of its first use, with every lock it takes before its own.
            other = Start(0, otherStarted);
            otherWaited = otherStarted.Wait(TimeSpan.FromSeconds(5)) && !WaitForCompletion(other, TimeSpan.FromMilliseconds(200));
            load = Start(1, null);
            loaded = WaitForCompletion(load, TimeSpan.FromSeconds(5));
        }
        finally
        {
            Monitor.Exit(otherLock);
        }

        Assert.True(WaitForCompletion(other, TimeSpan.FromSeconds(5)));
        Assert.True(WaitForCompletion(load, TimeSpan.FromSeconds(5)));
        Assert.True(otherWaited, "The first field did not wait for its own lock.");
        Assert.True(loaded, "The first use of one vector field waited for another field.");
        Assert.Equal(OpenAlone(info, 1), Describe(load.GetAwaiter().GetResult()));

        Task<HnswGraph?> Start(int field, ManualResetEventSlim? started) => Task.Factory.StartNew(() =>
        {
            started?.Set();
            return state.GetHnswGraph(FieldName(field));
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    [Fact]
    public async Task ParallelMultiFieldFirstTouches_AreIsolatedAcrossRepeatedReaderLifetimes()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        SegmentInfo info = BuildIndex();
        const int rounds = 8;
        const int documentId = 5;

        string[] expected = [.. Enumerable.Range(0, VectorFieldCount).Select(field => OpenAlone(info, field))];
        Assert.Equal(VectorFieldCount, expected.Distinct().Count());

        for (int round = 0; round < rounds; round++)
        {
            using var directory = new MMapDirectory(_path);
            using var reader = new SegmentReader(directory, info);
            var tasks = Enumerable.Range(0, VectorFieldCount)
                .Select(field => Task.Run(() =>
                {
                    HnswGraph? graph = reader.GetHnswGraph(FieldName(field));
                    float[]? vector = reader.GetVector(FieldName(field), documentId);
                    return (Graph: Describe(graph), Vector: vector);
                }, cancellationToken))
                .ToArray();

            var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            for (int field = 0; field < VectorFieldCount; field++)
            {
                Assert.Equal(expected[field], results[field].Graph);
                Assert.Equal(ExpectedVector(field, documentId), results[field].Vector);
            }
        }

        System.IO.Directory.Delete(_path, recursive: true);
        Assert.False(System.IO.Directory.Exists(_path));
    }

    private SegmentInfo BuildIndex()
    {
        using (var directory = new MMapDirectory(_path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            BuildHnswOnFlush = false,
            DurableCommits = false,
            MaxBufferedDocs = DocumentCount + 1,
            MergePolicy = NoMergePolicy.Instance,
            NormaliseVectors = false,
        }))
        {
            for (int docId = 0; docId < DocumentCount; docId++)
            {
                var document = new LeanDocument();
                for (int field = 0; field < VectorFieldCount; field++)
                    document.Add(new VectorField(FieldName(field), ExpectedVector(field, docId)));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        return Assert.Single(HistoricalHnswGraphFixtures.AttachToFloat32Index(
            _path, new HnswBuildConfig { M = 4, M0 = 8, EfConstruction = 16 }, seed: 1L));
    }

    private string OpenAlone(SegmentInfo info, int field)
    {
        using var directory = new MMapDirectory(_path);
        using var reader = new SegmentReader(directory, info);
        return Describe(reader.GetHnswGraph(FieldName(field)));
    }

    /// <summary>Every node of a graph with its neighbours on each level.</summary>
    private static string Describe(HnswGraph? graph)
    {
        Assert.NotNull(graph);
        return string.Join('\n', Enumerable.Range(0, graph.LevelCount).SelectMany(level => graph.GetNodesAtLevel(level).Order()
            .Select(node => $"{level} {node}: {string.Join(' ', graph.GetNeighbours(node, level).ToArray())}")));
    }

    private static float[] ExpectedVector(int field, int docId)
        => [field + 1f, 1f, MathF.Sin((field + 1f) * docId), MathF.Cos((field + 2f) * docId)];

    private static string FieldName(int field) => $"embedding-{field}";

    // Monitor locks are thread-affine, so this bounded wait must remain synchronous
    // on the test thread while it holds the simulated competing initialisation lock.
    private static bool WaitForCompletion(Task task, TimeSpan timeout) => task.Wait(timeout);

    public void Dispose()
    {
        if (System.IO.Directory.Exists(_path))
            System.IO.Directory.Delete(_path, recursive: true);
    }
}
