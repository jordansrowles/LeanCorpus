using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Readers;

internal sealed class ReaderAddOperation(ModelDocument document) : IndexReaderLifecycleOperation
{
    public override IndexReaderLifecycleModel Run(IndexReaderLifecycleModel model) => model.Add(document);

    public override Property Check(IndexReaderLifecycleHarness actual, IndexReaderLifecycleModel model)
    {
        actual.Add(document);
        return Succeeds();
    }

    public override string ToString() => $"Add({document.Id})";
}
