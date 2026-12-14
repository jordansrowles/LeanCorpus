using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Readers;

internal sealed class ReaderRefreshOperation : IndexReaderLifecycleOperation
{
    public override IndexReaderLifecycleModel Run(IndexReaderLifecycleModel model) => model.Refresh();

    public override Property Check(IndexReaderLifecycleHarness actual, IndexReaderLifecycleModel model)
    {
        actual.Refresh();
        actual.AssertCurrentGeneration(model.ManagerGeneration);
        return Succeeds();
    }

    public override string ToString() => "Refresh()";
}
