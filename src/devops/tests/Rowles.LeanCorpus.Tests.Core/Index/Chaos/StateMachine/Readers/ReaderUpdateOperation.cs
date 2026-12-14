using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Readers;

internal sealed class ReaderUpdateOperation(ModelDocument replacement) : IndexReaderLifecycleOperation
{
    public override bool Pre(IndexReaderLifecycleModel model) =>
        model.Working.ContainsKey(replacement.Id) && model.History.Latest.Contains(replacement.Id);

    public override IndexReaderLifecycleModel Run(IndexReaderLifecycleModel model) => model.Update(replacement);

    public override Property Check(IndexReaderLifecycleHarness actual, IndexReaderLifecycleModel model)
    {
        actual.Update(replacement);
        return Succeeds();
    }

    public override string ToString() => $"Update({replacement.Id})";
}
