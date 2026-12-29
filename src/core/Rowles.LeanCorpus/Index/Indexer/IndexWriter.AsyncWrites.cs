using System.Threading.Channels;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;

namespace Rowles.LeanCorpus.Index.Indexer;

public sealed partial class IndexWriter
{
    private Exception? WaitForAsyncWriteConsumer()
    {
        Task? consumer;
        lock (_asyncWriteLock)
            consumer = _asyncWriteConsumer;

        if (consumer is null)
            return null;

        bool stopped;
        try
        {
            stopped = consumer.Wait(DisposeTimeout, CancellationToken.None);
        }
        catch (AggregateException ex) when (consumer.IsCompleted)
        {
            // The consumer has relinquished its resources even when faulted.
            // Shutdown must still release the writer's exclusive file lock.
            return ex;
        }
        if (!stopped)
        {
            throw new TimeoutException(
                $"IndexWriter.Dispose timed out after {DisposeTimeout.TotalSeconds:0.###} seconds " +
                "waiting for the asynchronous write consumer to stop; " +
                $"state=Closing, activeOperations={_indexingOperations.ActiveCount}, " +
                $"queuedCommands={GetQueuedAsyncWriteCount()}, consumer={GetAsyncConsumerState()}, " +
                $"channelCompleted={_asyncWriteChannel?.Reader.Completion.IsCompleted}.");
        }
        return null;
    }

    private enum AsyncWriteKind { Single, Batch, ConcurrentBatch, Block }

    private readonly record struct AsyncWriteCommand(
        object Payload, AsyncWriteKind Kind, TaskCompletionSource Tcs)
    {
        /// <summary>Admission request timestamp, or zero when async indexing diagnostics are disabled.</summary>
        public long RequestedTimestamp { get; init; }

        public int DocumentCount => Kind == AsyncWriteKind.Single ? 1 : ((IReadOnlyList<LeanDocument>)Payload).Count;
    }

    private Channel<AsyncWriteCommand> EnsureAsyncWriteChannel()
    {
        lock (_asyncWriteLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _closing) != 0)
                throw new ObjectDisposedException(nameof(IndexWriter), "The writer is shutting down.");

            if (_asyncWriteChannel is not null)
                return _asyncWriteChannel;

            int channelCapacity = _config.MaxQueuedDocs > 0 ? _config.MaxQueuedDocs : 4096;
            var channel = Channel.CreateBounded<AsyncWriteCommand>(new BoundedChannelOptions(channelCapacity)
            {
                SingleWriter = false, SingleReader = true, FullMode = BoundedChannelFullMode.Wait
            });
            _asyncWriteChannel = channel;
            _asyncWriteAvailable = new AutoResetEvent(false);
            _asyncWriteConsumer = Task.Factory.StartNew(
                RunAsyncWriteLoop,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            return channel;
        }
    }

    private void CompleteAsyncWrites()
    {
        lock (_asyncWriteLock)
        {
            _asyncWriteChannel?.Writer.TryComplete();
            _asyncWriteAvailable?.Set();
        }
    }

    private async ValueTask EnqueueAsyncWrite(AsyncWriteCommand command, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsBrowser())
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A streaming source can suspend between entering the operation and admitting a batch.
            _config.ValidatePlatform();
            if (AsyncIndexingDiagnostics.IsEnabled)
            {
                command = command with { RequestedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() };
                AsyncIndexingDiagnostics.RecordAdmission(command.DocumentCount);
                AsyncIndexingDiagnostics.RecordDequeued(command.RequestedTimestamp, command.DocumentCount);
            }
            try
            {
                NotifySyncPoint(WriterSyncPoint.AsyncCommandAdmitted, command.DocumentCount);
                ProcessAsyncWriteCommand(command);
                command.Tcs.TrySetResult();
            }
            catch (Exception error) { command.Tcs.TrySetException(error); }
            finally { AsyncIndexingDiagnostics.RecordCompleted(command.RequestedTimestamp); }
            return;
        }
        try
        {
            var writer = EnsureAsyncWriteChannel().Writer;
            if (!AsyncIndexingDiagnostics.IsEnabled)
            {
                await writer.WriteAsync(command, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                command = command with { RequestedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() };
                var write = writer.WriteAsync(command, cancellationToken);
                if (write.IsCompleted)
                {
                    write.GetAwaiter().GetResult();
                }
                else
                {
                    AsyncIndexingDiagnostics.RecordProducerWaitStarted();
                    try
                    {
                        await write.ConfigureAwait(false);
                    }
                    finally
                    {
                        AsyncIndexingDiagnostics.RecordProducerWaitEnded();
                    }
                }
                AsyncIndexingDiagnostics.RecordAdmission(command.DocumentCount);
            }
            NotifySyncPoint(WriterSyncPoint.AsyncCommandAdmitted, command.DocumentCount);
            Interlocked.Increment(ref _queuedAsyncWrites);
            _asyncWriteAvailable!.Set();
        }
        catch (ChannelClosedException) when (IsClosing)
        {
            throw new ObjectDisposedException(nameof(IndexWriter), "The writer is shutting down.");
        }
    }

    private void RunAsyncWriteLoop()
    {
        Channel<AsyncWriteCommand> channel;
        lock (_asyncWriteLock)
            channel = _asyncWriteChannel ?? throw new InvalidOperationException("Async write channel was not initialised.");

        var reader = channel.Reader;
        // This dedicated thread must be able to wake without a ThreadPool
        // continuation completing a ValueTask-to-Task bridge. Producers retain
        // asynchronous bounded-channel admission and command completion.
        while (true)
        {
            while (reader.TryRead(out var cmd))
            {
                Interlocked.Decrement(ref _queuedAsyncWrites);
                if (Volatile.Read(ref _closing) != 0 || Volatile.Read(ref _disposed) != 0)
                {
                    cmd.Tcs.TrySetException(new ObjectDisposedException(nameof(IndexWriter)));
                    continue;
                }
                AsyncIndexingDiagnostics.RecordDequeued(cmd.RequestedTimestamp, cmd.DocumentCount);
                try
                {
                    ProcessAsyncWriteCommand(cmd);
                    AsyncIndexingDiagnostics.RecordCompleted(cmd.RequestedTimestamp);
                    cmd.Tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    AsyncIndexingDiagnostics.RecordCompleted(cmd.RequestedTimestamp);
                    cmd.Tcs.TrySetException(ex);
                }
            }
            if (reader.Completion.IsCompleted)
                break;
            _asyncWriteAvailable!.WaitOne();
        }
        _beforeAsyncConsumerExit?.Invoke();
    }

    private int GetQueuedAsyncWriteCount() => Math.Max(0, Volatile.Read(ref _queuedAsyncWrites));

    private string GetAsyncConsumerState()
    {
        lock (_asyncWriteLock)
            return _asyncWriteConsumer is null ? "not-started" : _asyncWriteConsumer.Status.ToString();
    }

    private void ProcessAsyncWriteCommand(AsyncWriteCommand cmd)
    {
        if (Volatile.Read(ref _closing) != 0 || Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(IndexWriter));
        switch (cmd.Kind)
        {
            case AsyncWriteKind.Single:
                AddDocument((LeanDocument)cmd.Payload);
                break;
            case AsyncWriteKind.Batch:
                AddDocuments((IReadOnlyList<LeanDocument>)cmd.Payload);
                break;
            case AsyncWriteKind.ConcurrentBatch:
                DwptManager.AddDocumentsConcurrentOperationOwned(this, (IReadOnlyList<LeanDocument>)cmd.Payload);
                break;
            case AsyncWriteKind.Block:
                AddDocumentBlock((IReadOnlyList<LeanDocument>)cmd.Payload);
                break;
        }
    }
}
