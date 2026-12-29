using System.Globalization;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>What a merge keeps, compared document by document with a plain statement of the rule.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class MergeRetentionReferenceTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int RetentionSeconds = 3_600;

    public static MatrixTheoryData<string, int> Layouts => new(["none", "up", "down", "blocks"], [1, 2, 3]);

    private enum State
    {
        Live,
        Deleted,
        Expired,
        Retained,
    }

    [Theory(DisplayName = "Merge retention: Live documents and soft deletes within their time are kept, in order")]
    [MemberData(nameof(Layouts))]
    public void Merge_KeepsWhatTheRuleSays(string layout, int seed)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        string path = Path.Combine(fixture.Path, $"merge-retention-{layout}-{seed}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long expired = now - (RetentionSeconds + 60) * 1_000L;
        long retained = now - (RetentionSeconds - 600) * 1_000L;
        var states = new List<State>();
        var ranks = new List<int>();
        // The last document of each block is the parent. Without blocks, each document stands alone.
        var parents = new List<int>();
        using (var writer = new IndexWriter(directory, Config(layout)))
        {
            for (int segment = 0; segment < 4; segment++)
            {
                for (int i = random.Next(5, 40); i > 0; i--)
                {
                    int first = states.Count;
                    int size = layout == "blocks" ? random.Next(2, 6) : 1;
                    for (int member = 0; member < size; member++)
                    {
                        states.Add((State)random.Next(4));
                        ranks.Add(random.Next(20));
                        parents.Add(first + size - 1);
                    }

                    LeanDocument[] documents = [.. Enumerable.Range(first, size).Select(id => Document(id, ranks[id]))];
                    if (layout == "blocks")
                        writer.AddDocumentBlock(documents);
                    else
                        writer.AddDocument(documents[0]);
                }

                writer.Commit();
            }

            for (int id = 0; id < states.Count; id++)
            {
                if (states[id] == State.Deleted)
                    writer.DeleteDocuments(new TermQuery("id", $"{id}"));
                else if (states[id] != State.Live)
                    writer.SoftDeleteDocuments(new TermQuery("id", $"{id}"));
            }

            writer.Commit();
            SetDeletionTimes(writer, id => states[id] == State.Expired ? expired : retained);
            Assert.Equal(4, writer.ForceMerge(1));
        }

        // A block goes with its parent, whatever the state of its other documents.
        IEnumerable<int> kept = Enumerable.Range(0, states.Count)
            .Where(id => states[id] is State.Live or State.Retained && states[parents[id]] is State.Live or State.Retained);
        if (layout is "up" or "down")
            kept = kept.OrderBy(id => layout == "up" ? ranks[id] : -ranks[id]);

        using var searcher = new IndexSearcher(directory);
        SegmentReader merged = Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal(
            kept.Select(id => (id, states[id] == State.Live, states[id] == State.Live ? 0 : retained)),
            Enumerable.Range(0, merged.MaxDoc).Select(doc =>
            {
                merged.IsSoftDeleted(doc, out long timestamp);
                return (Id(merged, doc), merged.IsLive(doc), timestamp);
            }));
    }

#pragma warning disable CS0618 // Covers the deprecated sequence ranges until their 5.0 removal (ADR061).
    [Fact(DisplayName = "Merge retention: A merged segment covers the sequence numbers of all its sources")]
    public void Merge_CoversAllSequenceNumbers()
    {
        string path = Path.Combine(fixture.Path, "merge-sequence-numbers");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        var config = Config("none");
        config.TrackSequenceNumbers = true;
        using var writer = new IndexWriter(directory, config);
        for (int id = 0; id < 16; id++)
        {
            writer.AddDocument(Document(id, id));
            if (id % 4 == 3)
                writer.Commit();
        }

        // The segments with the lowest and the highest numbers are not at either end.
        writer.CommittedSegments.Reverse(0, 2);
        writer.CommittedSegments.Reverse(2, 2);
        long[] lowest = [.. writer.CommittedSegments.Select(static segment => segment.MinSequenceNumber!.Value)];
        long[] highest = [.. writer.CommittedSegments.Select(static segment => segment.MaxSequenceNumber!.Value)];
        Assert.Equal((1, 2), (Array.IndexOf(lowest, lowest.Min()), Array.IndexOf(highest, highest.Max())));
        writer.ForceMerge(1);

        SegmentInfo merged = Assert.Single(writer.CommittedSegments);
        Assert.Equal((lowest.Min(), highest.Max()), (merged.MinSequenceNumber, merged.MaxSequenceNumber));
        Assert.Equal(15, merged.MaxSequenceNumber - merged.MinSequenceNumber);
    }
#pragma warning restore CS0618

    /// <summary>Writes the deletion files again with other times, as if the documents had been deleted then.</summary>
    private static void SetDeletionTimes(IndexWriter writer, Func<int, long> time)
    {
        foreach (SegmentInfo segment in writer.CommittedSegments)
        {
            LiveDocs deletions;
            string file = Directory.GetFiles(writer.Directory.DirectoryPath, $"{segment.SegmentId}_gen_{segment.DelGeneration}.del").Single();
            using (var reader = new SegmentReader(writer.Directory, segment))
            {
                deletions = LiveDocs.Deserialise(file, reader.MaxDoc);
                foreach (int doc in deletions.SoftDeleteTimestamps?.Keys.ToArray() ?? [])
                    deletions.SoftDelete(doc, time(Id(reader, doc)));
            }

            LiveDocs.Serialise(file, deletions);
            segment.EarliestSoftDeleteTimestamp = deletions.EarliestSoftDeleteTimestamp;
        }
    }

    private static int Id(SegmentReader reader, int doc)
        => int.Parse(reader.GetStoredFields(doc)["id"][0], CultureInfo.InvariantCulture);

    private static IndexWriterConfig Config(string layout) => new()
    {
        MergePolicy = NoMergePolicy.Instance,
        SoftDeletesEnabled = true,
        SoftDeleteRetentionSeconds = RetentionSeconds,
        DurableCommits = false,
        IndexSort = layout is "up" or "down" ? new IndexSort(SortField.Numeric("rank", layout == "down")) : null,
    };

    private static LeanDocument Document(int id, int rank)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", $"{id}"));
        document.Add(new NumericField("rank", rank));
        return document;
    }
}
