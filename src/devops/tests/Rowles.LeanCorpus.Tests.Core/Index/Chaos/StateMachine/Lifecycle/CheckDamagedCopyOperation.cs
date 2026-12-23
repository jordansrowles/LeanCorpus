using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

/// <summary>Changes one bit in a copy of the committed index, which opening it or checking its files must report.</summary>
internal sealed class CheckDamagedCopyOperation(int choice) : IndexLifecycleOperation
{
    public override IndexModel Run(IndexModel model) => model;

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.CheckDamagedCopy(choice);
        return Succeeds();
    }

    public override string ToString() => $"CheckDamagedCopy({choice})";
}
