using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Readers;

internal sealed class ReaderCommitOperation : IndexReaderLifecycleOperation
{
    public override IndexReaderLifecycleModel Run(IndexReaderLifecycleModel model) => model.Commit();

    public override Property Check(IndexReaderLifecycleHarness actual, IndexReaderLifecycleModel model)
    {
        actual.Commit();
        actual.AssertCurrentGeneration(model.ManagerGeneration);
        actual.AssertCommitted(model.History.Latest.Documents);
        return Succeeds();
    }

    public override string ToString() => "Commit()";
}
