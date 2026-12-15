using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal sealed class CommitOperation : IndexLifecycleOperation
{
    public override IndexModel Run(IndexModel model) => model.Commit();

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.Commit();
        actual.AssertCommitted(model);
        return Succeeds();
    }

    public override string ToString() => "Commit()";
}
