using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed class FailedRestoreWriteOperation(int backupId, int restoreId) : BackupRestoreOperation
{
    public override bool Pre(BackupRestoreModel model) =>
        model.Backups.Any(backup => backup.Id == backupId && backup.Healthy);

    public override BackupRestoreModel Run(BackupRestoreModel model) => model.AllocateRestoreTarget();

    public override Property Check(BackupRestoreHarness actual, BackupRestoreModel model)
    {
        actual.FailRestoreWrite(model.GetBackup(backupId), restoreId);
        return Succeeds();
    }

    public override string ToString() => $"ArmIOFault(PartialWrite, 1), Restore({backupId}, {restoreId}), ClearIOFaults()";
}
