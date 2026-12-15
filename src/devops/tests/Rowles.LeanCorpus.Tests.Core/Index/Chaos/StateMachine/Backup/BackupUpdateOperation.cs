using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed class BackupUpdateOperation(ModelDocument replacement) : BackupRestoreOperation
{
    public override bool Pre(BackupRestoreModel model) =>
        model.Working.ContainsKey(replacement.Id) && model.History.Latest.Contains(replacement.Id);

    public override BackupRestoreModel Run(BackupRestoreModel model) => model.Update(replacement);

    public override Property Check(BackupRestoreHarness actual, BackupRestoreModel model)
    {
        using var measurement = BackupRestoreMeasurement.Operation(ToString());
        actual.Update(replacement);
        return Succeeds();
    }

    public override string ToString() => $"Update({replacement.Id})";
}
