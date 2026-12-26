using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Tests.Shared.Fixtures;

/// <summary>Holds one write of a writer, so that closing the writer times out and leaves its files in use.</summary>
public sealed class StalledWriter : IDisposable
{
    private readonly ManualResetEventSlim _released = new();
    private readonly IndexWriter _writer;
    private readonly IDisposable _registration;
    private readonly Task _write;

    private StalledWriter(IndexWriter writer)
    {
        _writer = writer;
        var stalled = new ManualResetEventSlim();
        _registration = writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point != WriterSyncPoint.FlushSubmissionReserved)
                return;
            stalled.Set();
            _released.Wait(CancellationToken.None);
        });
        writer.DisposeTimeout = TimeSpan.FromMilliseconds(100);
        writer.Config.MaxBufferedDocs = 1;
        var document = new LeanDocument();
        document.Add(new TextField("body", "held"));
        _write = Task.Run(() => writer.AddDocument(document), CancellationToken.None);
        if (!stalled.Wait(TimeSpan.FromSeconds(15), CancellationToken.None))
            throw new TimeoutException("The write did not reach its flush.");
    }

    /// <summary>Holds a write of an idle test writer until disposal.</summary>
    public static StalledWriter Hold(IndexWriter writer) => new(writer);

    /// <summary>Lets the write go on and finishes closing the writer.</summary>
    public void Dispose()
    {
        _released.Set();
        try { _write.Wait(CancellationToken.None); }
        catch (AggregateException) { /* The writer was already closing. */ }
        _writer.DisposeTimeout = TimeSpan.FromSeconds(30);
        _writer.Dispose();
        _registration.Dispose();
        _released.Dispose();
    }
}
