using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed class BackupCommitOperation : BackupRestoreOperation
{
    public override BackupRestoreModel Run(BackupRestoreModel model) => model.Commit();

    public override Property Check(BackupRestoreHarness actual, BackupRestoreModel model)
    {
        using var measurement = BackupRestoreMeasurement.Operation(ToString());
        actual.Commit();
        actual.AssertSourceSearch(new SearchSpec(SearchKind.MatchAll), model.History.Latest.Documents);
        return Succeeds();
    }

    public override string ToString() => "Commit()";
}
