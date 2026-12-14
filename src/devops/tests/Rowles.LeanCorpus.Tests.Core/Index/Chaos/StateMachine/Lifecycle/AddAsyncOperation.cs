using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal sealed class AddAsyncOperation(ModelDocument document) : IndexLifecycleOperation
{
    public override IndexModel Run(IndexModel model) => model.Add(document);

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.AddAsync(document);
        actual.AssertCommitted(model);
        return Succeeds();
    }

    public override string ToString() => $"AddAsync({document.Id})";
}
