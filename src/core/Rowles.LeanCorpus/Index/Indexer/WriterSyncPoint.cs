namespace Rowles.LeanCorpus.Index.Indexer;

internal enum WriterSyncPoint
{
    // The writer owns the command. Observe before inline execution or signalling the consumer.
    AsyncCommandAdmitted,
    // Under the submission gate after ownership transfer. Do not wait for another submission.
    FlushSubmissionReserved,
    // Detached execution owns the snapshot. Start may fail, completion must allow clean-up.
    PhysicalFlushStarted,
    PhysicalFlushCompleted,
    // Block admission holds the gate. Exceptions unwind acquired permits.
    AdmissionPermitAcquired,
    // Merge owns its sources. Stored-field processing runs outside the publication lock.
    MergeStarting,
    MergeCheckpoint,
    // The prepared marker has not been published. Failure is recoverable.
    CommitBeforePublication
}
