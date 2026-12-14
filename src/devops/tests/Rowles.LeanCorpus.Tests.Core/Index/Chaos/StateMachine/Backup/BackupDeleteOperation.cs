using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed class BackupDeleteOperation(string id) : BackupRestoreOperation
{
    public override bool Pre(BackupRestoreModel model) => model.Working.ContainsKey(id);

    public override BackupRestoreModel Run(BackupRestoreModel model) => model.Delete(id);

    public override Property Check(BackupRestoreHarness actual, BackupRestoreModel model)
    {
        using var measurement = BackupRestoreMeasurement.Operation(ToString());
        actual.Delete(id);
        return Succeeds();
    }

    public override string ToString() => $"Delete({id})";
}
