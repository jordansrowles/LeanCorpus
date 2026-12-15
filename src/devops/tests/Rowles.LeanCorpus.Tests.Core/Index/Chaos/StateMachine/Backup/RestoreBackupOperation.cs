using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed class RestoreBackupOperation(int backupId, int restoreId) : BackupRestoreOperation
{
    public override bool Pre(BackupRestoreModel model) =>
        model.Backups.Any(backup => backup.Id == backupId && backup.Healthy);

    public override BackupRestoreModel Run(BackupRestoreModel model) => model.AllocateRestoreTarget();

    public override Property Check(BackupRestoreHarness actual, BackupRestoreModel model)
    {
        using var measurement = BackupRestoreMeasurement.Operation(ToString());
        var expected = model.GetBackup(backupId);
        var result = actual.Restore(expected, restoreId);
        actual.AssertRestored(result, expected.Snapshot);
        return Succeeds();
    }

    public override string ToString() => $"RestoreBackup({backupId},target={restoreId})";
}
