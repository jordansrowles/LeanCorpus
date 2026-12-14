using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

internal sealed class ObserveReaderCommitOperation : IndexReaderLifecycleOperation
{
    public override IndexReaderLifecycleModel Run(IndexReaderLifecycleModel model) => model.Commit();

    public override Property Check(IndexReaderLifecycleHarness actual, IndexReaderLifecycleModel model)
    {
        actual.ObservePublication();
        actual.AssertCurrentGeneration(model.ManagerGeneration);
        return Succeeds();
    }

    public override string ToString() => "ObservePublication()";
}
