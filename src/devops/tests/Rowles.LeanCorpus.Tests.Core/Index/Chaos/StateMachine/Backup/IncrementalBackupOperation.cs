using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed class IncrementalBackupOperation(int backupId, int parentId) : BackupRestoreOperation
{
    public override bool Pre(BackupRestoreModel model)
    {
        var parent = model.Backups.FirstOrDefault(backup => backup.Id == parentId);
        return parent is not null
            && parent.Healthy
            && model.History.Latest.Generation > parent.Snapshot.Generation;
    }

    public override BackupRestoreModel Run(BackupRestoreModel model) => model.AddIncrementalBackup(backupId, parentId);

    public override Property Check(BackupRestoreHarness actual, BackupRestoreModel model)
    {
        using var measurement = BackupRestoreMeasurement.Operation(ToString());
        var expected = model.GetBackup(backupId);
        var result = actual.CreateIncrementalBackup(
            backupId,
            parentId,
            expected.Snapshot.Generation);
        Assert.Equal(IndexBackupKind.Incremental, result.Manifest.Kind);
        Assert.Equal(expected.ChainIds.Count, result.Manifest.ChainDepth);
        Assert.NotNull(result.Manifest.ParentManifestSha256);
        Assert.Equal(expected.Snapshot.Generation, actual.ValidateBackup(expected).CommitGeneration);
        return Succeeds();
    }

    public override string ToString() => $"IncrementalBackup({backupId},parent={parentId})";
}
