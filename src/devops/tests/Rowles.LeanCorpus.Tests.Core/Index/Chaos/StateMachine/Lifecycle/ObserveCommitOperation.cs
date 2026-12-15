using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal sealed class ObserveCommitOperation : IndexLifecycleOperation
{
    public override IndexModel Run(IndexModel model) => model.Commit();

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.ObservePublication();
        actual.AssertCommitted(model);
        return Succeeds();
    }

    public override string ToString() => "ObservePublication()";
}
