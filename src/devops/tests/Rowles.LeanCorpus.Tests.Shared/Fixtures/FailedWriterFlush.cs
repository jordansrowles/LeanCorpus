using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Tests.Shared.Fixtures;

/// <summary>Leaves one failed detached flush for the owning runtime to observe during close.</summary>
public static class FailedWriterFlush
{
    /// <summary>Use on an idle test writer. The caller retains ownership of the writer.</summary>
    public static async Task InjectAsync(IndexWriter writer, IOException failure, CancellationToken cancellationToken)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = writer.RegisterSyncSink((in WriterSyncContext context) =>
        {
            if (context.Point == WriterSyncPoint.PhysicalFlushStarted)
                throw failure;
            if (context.Point == WriterSyncPoint.PhysicalFlushCompleted)
                completed.TrySetResult();
        });

        int previous = writer.Config.MaxBufferedDocs;
        try
        {
            writer.Config.MaxBufferedDocs = 1;
            var document = new LeanDocument();
            document.Add(new TextField("body", "unpublished"));
            writer.AddDocument(document);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        }
        finally
        {
            writer.Config.MaxBufferedDocs = previous;
        }
    }
}
