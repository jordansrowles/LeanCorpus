using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Backup;

internal sealed class BackupSourceSearchOperation(SearchSpec search) : BackupRestoreOperation
{
    public override BackupRestoreModel Run(BackupRestoreModel model) => model;

    public override Property Check(BackupRestoreHarness actual, BackupRestoreModel model)
    {
        using var measurement = BackupRestoreMeasurement.Operation(ToString());
        actual.AssertSourceSearch(search, model.History.Latest.Documents);
        return Succeeds();
    }

    public override string ToString() => $"SearchSource({search})";
}
