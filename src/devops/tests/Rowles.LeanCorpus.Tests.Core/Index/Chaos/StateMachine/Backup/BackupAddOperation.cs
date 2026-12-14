using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed class BackupAddOperation(ModelDocument document) : BackupRestoreOperation
{
    public override BackupRestoreModel Run(BackupRestoreModel model) => model.Add(document);

    public override Property Check(BackupRestoreHarness actual, BackupRestoreModel model)
    {
        using var measurement = BackupRestoreMeasurement.Operation(ToString());
        actual.Add(document);
        return Succeeds();
    }

    public override string ToString() => $"Add({document.Id})";
}
