using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal sealed class UpdateOperation(ModelDocument replacement) : IndexLifecycleOperation
{
    public override bool Pre(IndexModel model) =>
        model.Committed.ContainsKey(replacement.Id) && model.Working.ContainsKey(replacement.Id);

    public override IndexModel Run(IndexModel model) => model.Update(replacement);

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.Update(replacement);
        actual.AssertCommitted(model);
        return Succeeds();
    }

    public override string ToString() => $"Update({replacement.Id})";
}
