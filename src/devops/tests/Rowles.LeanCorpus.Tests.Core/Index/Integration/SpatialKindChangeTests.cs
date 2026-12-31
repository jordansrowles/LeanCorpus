using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.XY;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// A spatial field keeps the kind of its values for as long as a document that is kept has one (ADR034). Whether the
/// other values are still buffered, flushed or committed makes no difference.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class SpatialKindChangeTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly Dictionary<SpatialFieldKind, Func<IField>> s_values = new()
    {
        [SpatialFieldKind.GeoPoint] = static () => new GeoPointField("place", 51.5, -0.1),
        [SpatialFieldKind.XYPoint] = static () => new XYPointField("place", 1, 2),
        [SpatialFieldKind.GeoShape] = static () => new LatLonShapeField("place", new GeoRectangle(0, 0, 1, 1)),
        [SpatialFieldKind.XYShape] = static () => new XYShapeField("place", new XYRectangle(0, 0, 1, 1)),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    #region Refusal

    public static TheoryData<SpatialFieldKind, SpatialFieldKind, string> Changes
    {
        get
        {
            var data = new TheoryData<SpatialFieldKind, SpatialFieldKind, string>();
            foreach (SpatialFieldKind held in s_values.Keys)
            {
                foreach (SpatialFieldKind other in s_values.Keys.Where(kind => kind != held))
                {
                    foreach (string state in (string[])["buffered", "flushed", "committed", "merged", "reopened"])
                        data.Add(held, other, state);
                }
            }
            return data;
        }
    }

    [Theory(DisplayName = "Spatial Kind Change: Refused wherever the other values are, and the writer goes on")]
    [MemberData(nameof(Changes))]
    public void Change_IsRefused(SpatialFieldKind held, SpatialFieldKind other, string state)
    {
        using var directory = NewDirectory();
        var writer = new IndexWriter(directory, new IndexWriterConfig { MaxBufferedDocs = state == "flushed" ? 1 : 1_000 });
        try
        {
            writer.AddDocument(Document("one", held));
            if (state is "committed" or "merged" or "reopened")
                writer.Commit();
            if (state == "merged")
            {
                writer.AddDocument(Document("two", held));
                writer.Commit();
                Assert.Equal(2, writer.ForceMerge(1));
            }
            if (state == "reopened")
            {
                writer.Dispose();
                writer = new IndexWriter(directory, new IndexWriterConfig());
            }

            var refused = Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("refused", other)));
            Assert.Contains("'place'", refused.Message, StringComparison.Ordinal);
            Assert.Contains($"holds {held} values", refused.Message, StringComparison.Ordinal);
            Assert.Contains($"a {other} value", refused.Message, StringComparison.Ordinal);

            writer.AddDocument(Document("after", held));
            writer.Commit();
        }
        finally
        {
            writer.Dispose();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal((1, 0, 1), (Count(searcher, "one"), Count(searcher, "refused"), Count(searcher, "after")));
        Assert.All(searcher.GetSegmentReaders(), reader => Assert.Equal(held, Assert.Single(reader.Info.SpatialFields).Kind));
    }

    public static TheoryData<string> Additions => ["block", "list", "concurrent", "async", "async list", "async block", "update", "update by query", "updates"];

    [Theory(DisplayName = "Spatial Kind Change: No way of adding documents gets round it, and an update keeps what it would replace")]
    [MemberData(nameof(Additions))]
    public async Task EveryAddition_Refuses(string way)
    {
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            writer.AddDocument(Document("kept", SpatialFieldKind.GeoPoint));
            writer.Commit();
            LeanDocument other = Document("kept", SpatialFieldKind.XYPoint);
            LeanDocument plain = Document("plain");

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                switch (way)
                {
                    case "block": writer.AddDocumentBlock([plain, other]); break;
                    case "list": writer.AddDocuments([other]); break;
                    case "concurrent": writer.AddDocumentsConcurrent([other]); break;
                    case "async": await writer.AddDocumentAsync(other, Ct); break;
                    case "async list": await writer.AddDocumentsAsync([other], Ct); break;
                    case "async block": await writer.AddDocumentBlockAsync([plain, other], Ct); break;
                    case "update": writer.UpdateDocument("id", "kept", other); break;
                    case "update by query": writer.UpdateDocuments(new TermQuery("id", "kept"), other); break;
                    default: writer.UpdateDocuments("id", [("plain", plain), ("kept", other)]); break;
                }
            });
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal((1, 0), (Count(searcher, "kept"), Count(searcher, "plain")));
        Assert.Equal(1, searcher.Search(new GeoDistanceQuery("place", 51.5, -0.1, 10), 10, Ct).TotalHits);
    }

    [Fact(DisplayName = "Spatial Kind Change: Two kinds in one document, block or set of updates are refused and leave the field free")]
    public void TwoNewKinds_LeaveTheFieldFree()
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        LeanDocument both = Document("both", SpatialFieldKind.GeoPoint);
        both.Add(s_values[SpatialFieldKind.GeoShape]());
        LeanDocument geo = Document("geo", SpatialFieldKind.GeoPoint);
        LeanDocument xy = Document("xy", SpatialFieldKind.XYPoint);

        Assert.Throws<InvalidOperationException>(() => writer.AddDocument(both));
        Assert.Throws<InvalidOperationException>(() => writer.AddDocumentBlock([geo, xy]));
        Assert.Throws<InvalidOperationException>(() => writer.UpdateDocuments("id", [("geo", geo), ("xy", xy)]));

        writer.AddDocument(Document("free", SpatialFieldKind.XYShape));
        writer.Commit();
        using var searcher = new IndexSearcher(directory);
        Assert.Equal((1, 1), (searcher.Stats.TotalDocCount, Count(searcher, "free")));
    }

    #endregion

    #region Freeing a kind

    [Theory(DisplayName = "Spatial Kind Change: A kind is free once its last document is deleted and committed, whatever shares its segment")]
    [InlineData(true)]
    [InlineData(false)]
    public void DeletedKind_IsFree(bool sharesSegment)
    {
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            writer.AddDocument(Document("old", SpatialFieldKind.GeoShape));
            if (!sharesSegment)
                writer.Commit();
            writer.AddDocument(Document("plain"));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("id", "old"));
            Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("new", SpatialFieldKind.XYPoint)));
            writer.Commit();
            writer.AddDocument(Document("new", SpatialFieldKind.XYPoint));
            writer.Commit();
            Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("old", SpatialFieldKind.GeoShape)));

            // Nothing of the old kind stands in the way of one segment.
            writer.ForceMerge(1);
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal((0, 1, 1), (Count(searcher, "old"), Count(searcher, "plain"), Count(searcher, "new")));
        SegmentReader segment = Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal(SpatialFieldKind.XYPoint, Assert.Single(segment.Info.SpatialFields).Kind);
        Assert.Equal(1, searcher.Search(new XYDistanceQuery("place", new XYPoint(1, 2), 1), 10, Ct).TotalHits);
    }

    [Fact(DisplayName = "Spatial Kind Change: A merge that drops the last value of a kind frees it, also for the merges after it")]
    public void MergedAwayKind_IsNotRecorded()
    {
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            writer.AddDocument(Document("old", SpatialFieldKind.GeoPoint));
            writer.AddDocument(Document("plain"));
            writer.Commit();
            writer.DeleteDocuments(new TermQuery("id", "old"));
            writer.Compact();
            writer.AddDocument(Document("new", SpatialFieldKind.GeoShape));
            writer.Commit();
            writer.ForceMerge(1);
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(SpatialFieldKind.GeoShape, Assert.Single(Assert.Single(searcher.GetSegmentReaders()).Info.SpatialFields).Kind);
        Assert.Equal((1, 1), (Count(searcher, "plain"), Count(searcher, "new")));
    }

    [Fact(DisplayName = "Spatial Kind Change: A soft-deleted document holds its kind until its retention ends")]
    public void SoftDeletedDocument_HoldsItsKind()
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { SoftDeletesEnabled = true, SoftDeleteRetentionSeconds = 3_600 });
        writer.AddDocument(Document("old", SpatialFieldKind.GeoPoint));
        writer.AddDocument(Document("plain"));
        writer.Commit();
        writer.SoftDeleteDocuments(new TermQuery("id", "old"));
        writer.Commit();

        Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("new", SpatialFieldKind.XYPoint)));
    }

    [Fact(DisplayName = "Spatial Kind Change: A document that failed holds its kind no longer than the next commit")]
    public void FailedDocument_FreesItsKind()
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = new FailingAnalyser() });
        writer.AddDocument(Document("plain"));
        LeanDocument failing = Document("failing", SpatialFieldKind.GeoPoint);
        failing.Add(new TextField("body", "Banquo"));
        Assert.Throws<NotSupportedException>(() => writer.AddDocument(failing));
        writer.Commit();

        writer.AddDocument(Document("new", SpatialFieldKind.XYPoint));
        writer.Commit();

        using var searcher = new IndexSearcher(directory);
        Assert.Equal((0, 1), (Count(searcher, "failing"), Count(searcher, "new")));
    }

    [Theory(DisplayName = "Spatial Kind Change: A document added while a commit writes the earlier ones holds its kind after it")]
    [InlineData(false)]
    [InlineData(true)]
    public void DocumentDuringCommit_HoldsItsKind(bool flushed)
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MaxBufferedDocs = 2, IndexingConcurrency = 1, MaxConcurrentFlushes = 2 });
        writer.AddDocument(Document("one"));
        int left = 1;
        using (writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point != WriterSyncPoint.PhysicalFlushStarted || Interlocked.Exchange(ref left, 0) == 0)
                return;
            writer.AddDocument(Document("two", SpatialFieldKind.GeoPoint));
            if (flushed)
                writer.AddDocument(Document("three"));
        }))
        {
            writer.Commit();
        }

        Assert.Equal(0, left);
        Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("four", SpatialFieldKind.XYPoint)));
        writer.Commit();
        Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("four", SpatialFieldKind.XYPoint)));
        writer.DeleteDocuments(new TermQuery("id", "two"));
        writer.Commit();
        writer.AddDocument(Document("four", SpatialFieldKind.XYPoint));
    }

    [Fact(DisplayName = "Spatial Kind Change: Rolling a prepared commit back brings the kinds of its documents back")]
    public void Rollback_BringsKindsBack()
    {
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        writer.AddDocument(Document("old", SpatialFieldKind.GeoPoint));
        writer.Commit();
        writer.DeleteDocuments(new TermQuery("id", "old"));
        writer.PrepareCommit();
        // The delete is only prepared, so the document can still come back.
        Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("new", SpatialFieldKind.XYPoint)));
        writer.Rollback();

        Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("new", SpatialFieldKind.XYPoint)));
        writer.AddDocument(Document("more", SpatialFieldKind.GeoPoint));
        writer.Commit();
        using var searcher = new IndexSearcher(directory);
        Assert.Equal((1, 1), (Count(searcher, "old"), Count(searcher, "more")));
    }

    #endregion

    #region Indexes that already mix kinds

    [Fact(DisplayName = "Spatial Kind Change: An index that mixes kinds accepts those, in any order, until one is replaced")]
    public void MixedIndex_CanBeRepaired()
    {
        using var directory = NewDirectory();
        WriteMixed(directory);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            SpatialFieldKind[] kinds = [SpatialFieldKind.XYPoint, SpatialFieldKind.GeoPoint, SpatialFieldKind.XYPoint];
            for (int i = 0; i < kinds.Length; i++)
                writer.AddDocument(Document("mixed", kinds[i]));
            writer.UpdateDocuments("id", [("geo", Document("geo", SpatialFieldKind.GeoPoint)), ("xy", Document("xy", SpatialFieldKind.XYPoint))]);
            var refused = Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("third", SpatialFieldKind.XYShape)));
            Assert.Contains("GeoPoint and XYPoint", refused.Message, StringComparison.Ordinal);
            writer.Commit();
            using (var mixed = new IndexSearcher(directory))
                Assert.Equal((3, 1, 1), (Count(mixed, "mixed"), Count(mixed, "geo"), Count(mixed, "xy")));

            writer.DeleteDocuments(new TermQuery("id", "mixed"));
            writer.UpdateDocument("id", "xy", Document("xy", SpatialFieldKind.GeoPoint));
            writer.Commit();
            Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("again", SpatialFieldKind.XYPoint)));
            writer.ForceMerge(1);
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal((0, 1, 1), (Count(searcher, "mixed"), Count(searcher, "geo"), Count(searcher, "xy")));
        Assert.Equal(2, searcher.Search(new GeoDistanceQuery("place", 51.5, -0.1, 10), 10, Ct).TotalHits);
        Assert.Equal(SpatialFieldKind.GeoPoint, Assert.Single(Assert.Single(searcher.GetSegmentReaders()).Info.SpatialFields).Kind);
    }

    [Fact(DisplayName = "Spatial Kind Change: Older Geo points, which record no kind, count as Geo points")]
    public void OlderGeoPoints_Count()
    {
        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            LeanDocument older = Document("older");
            older.Add(new NumericField("place_lat", 51.5, stored: false));
            older.Add(new NumericField("place_lon", -0.1, stored: false));
            writer.AddDocument(older);
            writer.AddDocument(Document("plain"));
            writer.Commit();
        }

        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            var refused = Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("new", SpatialFieldKind.XYPoint)));
            Assert.Contains("GeoPoint", refused.Message, StringComparison.Ordinal);
            writer.AddDocument(Document("geo", SpatialFieldKind.GeoPoint));
            writer.DeleteDocuments(new TermQuery("id", "older"));
            writer.DeleteDocuments(new TermQuery("id", "geo"));
            writer.Commit();
            writer.AddDocument(Document("new", SpatialFieldKind.XYPoint));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal((0, 1, 1), (Count(searcher, "older"), Count(searcher, "plain"), Count(searcher, "new")));
    }

    #endregion

    #region Imports

    [Fact(DisplayName = "Spatial Kind Change: AddIndexes refuses another kind and changes nothing")]
    public void Import_IsRefused()
    {
        using var source = NewDirectory();
        Write(source, Document("imported", SpatialFieldKind.XYShape));
        using var directory = NewDirectory();
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        writer.AddDocument(Document("buffered", SpatialFieldKind.GeoPoint));
        string[] before = Directory.GetFiles(directory.DirectoryPath);

        Assert.Throws<InvalidOperationException>(() => writer.AddIndexes(source));

        // Not even the buffer was flushed.
        Assert.Equal(before, Directory.GetFiles(directory.DirectoryPath));
        writer.Commit();
        using var searcher = new IndexSearcher(directory);
        Assert.Equal((1, 0), (Count(searcher, "buffered"), Count(searcher, "imported")));
    }

    [Fact(DisplayName = "Spatial Kind Change: AddIndexes goes by the documents it brings, and its kind holds from then on")]
    public void Import_CountsKeptDocuments()
    {
        using var source = NewDirectory();
        using (var writer = new IndexWriter(source, new IndexWriterConfig()))
        {
            writer.AddDocument(Document("deleted", SpatialFieldKind.XYShape));
            writer.AddDocument(Document("imported"));
            writer.Commit();
            writer.DeleteDocuments(new TermQuery("id", "deleted"));
            writer.Commit();
        }
        using var second = NewDirectory();
        Write(second, Document("second", SpatialFieldKind.GeoShape));

        using var directory = NewDirectory();
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            writer.AddIndexes(second);
            Assert.Throws<InvalidOperationException>(() => writer.AddDocument(Document("other", SpatialFieldKind.GeoPoint)));
            writer.AddIndexes(source);
            writer.Commit();
            writer.ForceMerge(1);
        }
        using var searcher = new IndexSearcher(directory);
        Assert.Equal((1, 1), (Count(searcher, "imported"), Count(searcher, "second")));
    }

    #endregion

    [Fact(DisplayName = "Spatial Kind Change: Threads that add the first documents of a field at once agree on its kind")]
    public void FirstDocuments_AgreeOnTheKind()
    {
        SpatialFieldKind[] kinds = [.. s_values.Keys];
        for (int round = 0; round < 25; round++)
        {
            using var directory = NewDirectory();
            var added = new int[kinds.Length];
            using (var writer = new IndexWriter(directory, new IndexWriterConfig { MaxBufferedDocs = 3 }))
            {
                using var start = new Barrier(kinds.Length * 2 + 1);
                Thread[] threads = [.. Enumerable.Range(0, kinds.Length * 2).Select(number => new Thread(() =>
                {
                    int kind = number % kinds.Length;
                    start.SignalAndWait(Ct);
                    for (int i = 0; i < 10; i++)
                    {
                        if (Record.Exception(() => writer.AddDocument(Document("any", kinds[kind]))) is not { } refused)
                            Interlocked.Increment(ref added[kind]);
                        else
                            Assert.IsType<InvalidOperationException>(refused);
                    }
                }))];
                foreach (Thread thread in threads)
                    thread.Start();
                start.SignalAndWait(Ct);
                // Commits in between move the documents from buffers to segments.
                for (int i = 0; i < 3; i++)
                    writer.Commit();
                foreach (Thread thread in threads)
                    thread.Join();
                writer.Commit();
                writer.ForceMerge(1);
            }

            int kept = Assert.Single(added, static count => count > 0);
            Assert.Equal(20, kept);
            using var searcher = new IndexSearcher(directory);
            Assert.Equal(kept, Count(searcher, "any"));
            Assert.Equal(kinds[Array.IndexOf(added, kept)], Assert.Single(Assert.Single(searcher.GetSegmentReaders()).Info.SpatialFields).Kind);
        }
    }

    private static void WriteMixed(MMapDirectory directory)
    {
        using var writer = new IndexWriter(directory, new IndexWriterConfig()) { AcceptsAnySpatialKindForTests = true };
        writer.AddDocument(Document("geo", SpatialFieldKind.GeoPoint));
        writer.Commit();
        writer.AddDocument(Document("xy", SpatialFieldKind.XYPoint));
        writer.Commit();
    }

    private static void Write(MMapDirectory directory, LeanDocument document)
    {
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        writer.AddDocument(document);
        writer.Commit();
    }

    private static LeanDocument Document(string id, SpatialFieldKind? kind = null)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        if (kind is { } value)
            document.Add(s_values[value]());
        return document;
    }

    private static int Count(IndexSearcher searcher, string id) => searcher.Search(new TermQuery("id", id), 100, Ct).TotalHits;

    private MMapDirectory NewDirectory()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return new MMapDirectory(path);
    }

    private sealed class FailingAnalyser : IThreadLocalAnalyser
    {
        public IAnalyser CreateThreadLocalAnalyser() => new FailingAnalyser();

        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink) => throw new NotSupportedException("Out, damned spot.");
    }
}
