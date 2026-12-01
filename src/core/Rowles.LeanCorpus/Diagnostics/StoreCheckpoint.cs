namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// Semantic boundaries in the Store lifecycle (ADR055). The vocabulary is permanent: commit
/// diagnostics, the bounded Store trace and test tooling all name the same points, and a value is
/// added only for a stable product boundary.
/// </summary>
/// <remarks>
/// A checkpoint describes a boundary that has been reached. Reaching one performs no
/// filesystem inspection, carries no file identity and never changes commit ordering.
/// Add a value only for a stable product boundary, never for one experiment.
/// </remarks>
public enum StoreCheckpoint
{
    /// <summary>Every codec file of a new segment has been written and closed.</summary>
    SegmentFilesComplete,

    /// <summary>A compound container's temporary output has been written and closed.</summary>
    CompoundTemporaryClosed,

    /// <summary>A compound container has been renamed to its final name.</summary>
    CompoundPublished,

    /// <summary>The loose members packed into a compound container have been deleted.</summary>
    CompoundLooseMembersDeleted,

    /// <summary>A durable commit has selected the dirty files it will persist.</summary>
    DurabilityCandidatesSelected,

    /// <summary>A durable commit has persisted every selected data file.</summary>
    DataFilesPersisted,

    /// <summary>The temporary commit marker has been written.</summary>
    CommitMarkerTemporaryWritten,

    /// <summary>The temporary commit marker has been flushed to storage.</summary>
    CommitMarkerTemporaryPersisted,

    /// <summary>The commit marker is about to be published by atomic rename.</summary>
    BeforeCommitPublication,

    /// <summary>The commit marker has been published; readers can observe the generation.</summary>
    AfterCommitPublication,

    /// <summary>The directory entry for the published marker has been persisted.</summary>
    AfterPublicationDirectoryPersist,

    /// <summary>The commit operation is about to return to its caller.</summary>
    CommitReturned,
}

/// <summary>Receives Store checkpoints from an operation that owns explicit diagnostics.</summary>
internal interface IStoreCheckpointSink
{
    void Reach(StoreCheckpoint checkpoint);
}
