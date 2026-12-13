using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>Adapts existing boundary assertions to an individual writer.</summary>
internal sealed class WriterTestHooks : IDisposable
{
    private readonly IDisposable _registration;

    internal WriterTestHooks(IndexWriter writer) => _registration = writer.RegisterSyncSink(Hit);

    internal Action<string>? CommitBeforePublication { get; set; }
    internal Action<string>? MergeCheckpoint { get; set; }
    internal Action? MergeStarting { get; set; }
    internal Action? AdmissionPermitAcquired { get; set; }
    internal Action? FlushSubmissionReserved { get; set; }
    internal Action? PhysicalFlushStarted { get; set; }
    internal Action? PhysicalFlushCompleted { get; set; }

    private void Hit(in WriterSyncContext context)
    {
        switch (context.Point)
        {
            case WriterSyncPoint.CommitBeforePublication: CommitBeforePublication?.Invoke(context.Detail!); break;
            case WriterSyncPoint.MergeCheckpoint: MergeCheckpoint?.Invoke(context.Detail!); break;
            case WriterSyncPoint.MergeStarting: MergeStarting?.Invoke(); break;
            case WriterSyncPoint.AdmissionPermitAcquired: AdmissionPermitAcquired?.Invoke(); break;
            case WriterSyncPoint.FlushSubmissionReserved: FlushSubmissionReserved?.Invoke(); break;
            case WriterSyncPoint.PhysicalFlushStarted: PhysicalFlushStarted?.Invoke(); break;
            case WriterSyncPoint.PhysicalFlushCompleted: PhysicalFlushCompleted?.Invoke(); break;
        }
    }

    public void Dispose() => _registration.Dispose();
}
