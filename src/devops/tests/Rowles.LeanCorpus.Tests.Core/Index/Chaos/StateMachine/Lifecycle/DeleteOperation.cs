using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal sealed class DeleteOperation(string id) : IndexLifecycleOperation
{
    public override bool Pre(IndexModel model) => model.Working.ContainsKey(id);

    public override IndexModel Run(IndexModel model) => model.Delete(id);

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.Delete(id);
        actual.AssertCommitted(model);
        return Succeeds();
    }

    public override string ToString() => $"Delete({id})";
}
