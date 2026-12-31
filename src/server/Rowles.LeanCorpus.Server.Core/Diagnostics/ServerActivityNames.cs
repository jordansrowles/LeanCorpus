using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics;

internal static class ServerActivityNames
{
    internal static string For(OperationKind operation) => operation switch
    {
        OperationKind.ReadHealth => "leancorpus.server.request.read_health",
        OperationKind.ReadReadiness => "leancorpus.server.request.read_readiness",
        OperationKind.ListIndexes => "leancorpus.server.request.list_indexes",
        OperationKind.CreateIndex => "leancorpus.server.request.create_index",
        OperationKind.DeleteIndex => "leancorpus.server.request.delete_index",
        OperationKind.UpdateIndexSettings => "leancorpus.server.request.update_index_settings",
        OperationKind.WriteDocuments => "leancorpus.server.request.write_documents",
        OperationKind.RefreshIndex => "leancorpus.server.request.refresh_index",
        OperationKind.Search => "leancorpus.server.request.search",
        OperationKind.ReadIndexMetadata => "leancorpus.server.request.read_index_metadata",
        OperationKind.Inspect => "leancorpus.server.request.inspect",
        OperationKind.ReadCluster => "leancorpus.server.request.read_cluster",
        OperationKind.ReadShards => "leancorpus.server.request.read_shards",
        OperationKind.DrainNode => "leancorpus.server.request.drain_node",
        OperationKind.RecoverShard => "leancorpus.server.request.recover_shard",
        OperationKind.ManageLicence => "leancorpus.server.request.manage_licence",
        OperationKind.ManageSnapshot => "leancorpus.server.request.manage_snapshot",
        OperationKind.ReadDiagnostics => "leancorpus.server.request.read_diagnostics",
        OperationKind.CommitIndex => "leancorpus.server.request.commit_index",
        OperationKind.ForceMergeIndex => "leancorpus.server.request.force_merge_index",
        OperationKind.SignIn => "leancorpus.server.request.sign_in",
        OperationKind.ManageSecurity => "leancorpus.server.request.manage_security",
        OperationKind.ReadAudit => "leancorpus.server.request.read_audit",
        OperationKind.Scan => "leancorpus.server.request.scan",
        OperationKind.UpdateIndexSchema => "leancorpus.server.request.update_index_schema",
        OperationKind.ReadCapabilities => "leancorpus.server.request.read_capabilities",
        OperationKind.ManageOperations => "leancorpus.server.request.manage_operations",
        OperationKind.ReadOperations => "leancorpus.server.request.read_operations",
        OperationKind.ReadTelemetry => "leancorpus.server.request.read_telemetry",
        OperationKind.EnableTelemetry => "leancorpus.server.request.enable_telemetry",
        OperationKind.DisableTelemetry => "leancorpus.server.request.disable_telemetry",
        _ => "leancorpus.server.request.other",
    };
}
