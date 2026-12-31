namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

/// <summary>Identifies an externally reachable server operation.</summary>
public enum OperationKind
{
    /// <summary>Read process health.</summary>
    ReadHealth,
    /// <summary>Read process readiness.</summary>
    ReadReadiness,
    /// <summary>List indexes.</summary>
    ListIndexes,
    /// <summary>Create an index.</summary>
    CreateIndex,
    /// <summary>Delete an index.</summary>
    DeleteIndex,
    /// <summary>Update mutable index settings.</summary>
    UpdateIndexSettings,
    /// <summary>Index or delete documents.</summary>
    WriteDocuments,
    /// <summary>Refresh an index.</summary>
    RefreshIndex,
    /// <summary>Search an index.</summary>
    Search,
    /// <summary>Read index metadata.</summary>
    ReadIndexMetadata,
    /// <summary>Read a bounded inspection view.</summary>
    Inspect,
    /// <summary>Read cluster state.</summary>
    ReadCluster,
    /// <summary>Read shard placement.</summary>
    ReadShards,
    /// <summary>Drain a node.</summary>
    DrainNode,
    /// <summary>Recover a shard.</summary>
    RecoverShard,
    /// <summary>Read or validate a licence.</summary>
    ManageLicence,
    /// <summary>Create or restore a snapshot.</summary>
    ManageSnapshot,
    /// <summary>Read bounded diagnostics.</summary>
    ReadDiagnostics,
    /// <summary>Make pending writes durable without changing visibility guarantees.</summary>
    CommitIndex,
    /// <summary>Merge an index down to a bounded number of segments.</summary>
    ForceMergeIndex,
    /// <summary>Sign in to a host-owned security realm.</summary>
    SignIn,
    /// <summary>Manage users, API keys or other security state.</summary>
    ManageSecurity,
    /// <summary>Read the server audit log.</summary>
    ReadAudit,
    /// <summary>Stream every match of a query from one snapshot.</summary>
    Scan,
    /// <summary>Applies a compatible schema change to an index.</summary>
    UpdateIndexSchema,
    /// <summary>Reads the server's capabilities.</summary>
    ReadCapabilities,

    /// <summary>Starts or cancels a long-running operation such as a backup, restore, migration or reindex.</summary>
    ManageOperations,

    /// <summary>Reads or watches long-running operations and lists backups.</summary>
    ReadOperations,

    /// <summary>Reads the telemetry switch and the collected readings.</summary>
    ReadTelemetry,

    /// <summary>Switches telemetry collection on.</summary>
    EnableTelemetry,

    /// <summary>Switches telemetry collection off and discards the collected history.</summary>
    DisableTelemetry,
}
