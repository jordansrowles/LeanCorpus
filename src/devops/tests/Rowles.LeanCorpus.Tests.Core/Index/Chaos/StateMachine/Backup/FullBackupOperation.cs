using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed class FullBackupOperation(int backupId) : BackupRestoreOperation
{
    public override BackupRestoreModel Run(BackupRestoreModel model) => model.AddFullBackup(backupId);

    public override Property Check(BackupRestoreHarness actual, BackupRestoreModel model)
    {
        using var measurement = BackupRestoreMeasurement.Operation(ToString());
        var expected = model.GetBackup(backupId);
        var result = actual.CreateFullBackup(backupId, expected.Snapshot.Generation);
        Assert.Equal(IndexBackupKind.Full, result.Manifest.Kind);
        Assert.Equal(expected.Snapshot.Generation, result.Manifest.CommitGeneration);
        Assert.Equal(expected.Snapshot.ContentToken, result.Manifest.ContentToken);
        Assert.Equal(expected.Snapshot.Generation, actual.ValidateBackup(expected).CommitGeneration);
        return Succeeds();
    }

    public override string ToString() => $"FullBackup({backupId})";
}
