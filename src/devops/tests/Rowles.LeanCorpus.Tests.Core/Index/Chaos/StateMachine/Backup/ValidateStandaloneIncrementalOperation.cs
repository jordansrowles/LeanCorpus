using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed class ValidateStandaloneIncrementalOperation(int backupId) : BackupRestoreOperation
{
    public override bool Pre(BackupRestoreModel model) =>
        model.Backups.Any(backup =>
            backup.Id == backupId
            && backup.Healthy
            && backup.IsIncremental
            && backup.RequiresParent);

    public override BackupRestoreModel Run(BackupRestoreModel model) => model;

    public override Property Check(BackupRestoreHarness actual, BackupRestoreModel model)
    {
        using var measurement = BackupRestoreMeasurement.Operation(ToString());
        actual.ValidateStandaloneIncremental(model.GetBackup(backupId));
        return Succeeds();
    }

    public override string ToString() => $"ValidateStandaloneIncremental({backupId})";
}
