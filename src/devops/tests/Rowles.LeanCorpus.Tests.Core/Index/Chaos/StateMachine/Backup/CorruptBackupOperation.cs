using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed class CorruptBackupOperation(int backupId, int restoreId, bool removeFile) : BackupRestoreOperation
{
    public override bool Pre(BackupRestoreModel model) =>
        model.Backups.Any(backup => backup.Id == backupId && backup.Healthy && backup.CanCorrupt);

    public override BackupRestoreModel Run(BackupRestoreModel model) => model.MarkCorrupt(backupId).AllocateRestoreTarget();

    public override Property Check(BackupRestoreHarness actual, BackupRestoreModel model)
    {
        using var measurement = BackupRestoreMeasurement.Operation(ToString());
        actual.CorruptAndAssertRestoreFails(model.GetBackup(backupId), restoreId, removeFile);
        return Succeeds();
    }

    public override string ToString() =>
        $"CorruptBackup({backupId},target={restoreId},remove={removeFile})";
}
