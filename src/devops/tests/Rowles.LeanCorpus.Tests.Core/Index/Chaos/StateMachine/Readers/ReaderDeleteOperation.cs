using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Readers;

internal sealed class ReaderDeleteOperation(string id) : IndexReaderLifecycleOperation
{
    public override bool Pre(IndexReaderLifecycleModel model) => model.Working.ContainsKey(id);

    public override IndexReaderLifecycleModel Run(IndexReaderLifecycleModel model) => model.Delete(id);

    public override Property Check(IndexReaderLifecycleHarness actual, IndexReaderLifecycleModel model)
    {
        actual.Delete(id);
        return Succeeds();
    }

    public override string ToString() => $"Delete({id})";
}
