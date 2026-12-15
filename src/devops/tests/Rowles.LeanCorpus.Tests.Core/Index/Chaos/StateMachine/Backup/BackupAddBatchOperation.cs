using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed class BackupAddBatchOperation(IReadOnlyList<ModelDocument> documents) : BackupRestoreOperation
{
    public override BackupRestoreModel Run(BackupRestoreModel model) => model.AddBatch(documents);

    public override Property Check(BackupRestoreHarness actual, BackupRestoreModel model)
    {
        using var measurement = BackupRestoreMeasurement.Operation(ToString());
        actual.AddBatch(documents);
        return Succeeds();
    }

    public override string ToString() => $"AddBatch([{string.Join(",", documents.Select(static document => document.Id))}])";
}
