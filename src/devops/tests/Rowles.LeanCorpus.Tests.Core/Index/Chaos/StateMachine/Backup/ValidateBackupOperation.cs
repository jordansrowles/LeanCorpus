using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed class ValidateBackupOperation(int backupId) : BackupRestoreOperation
{
    public override bool Pre(BackupRestoreModel model) =>
        model.Backups.Any(backup => backup.Id == backupId && backup.Healthy);

    public override BackupRestoreModel Run(BackupRestoreModel model) => model;

    public override Property Check(BackupRestoreHarness actual, BackupRestoreModel model)
    {
        using var measurement = BackupRestoreMeasurement.Operation(ToString());
        var expected = model.GetBackup(backupId);
        Assert.Equal(expected.Snapshot.Generation, actual.ValidateBackup(expected).CommitGeneration);
        return Succeeds();
    }

    public override string ToString() => $"ValidateBackup({backupId})";
}
