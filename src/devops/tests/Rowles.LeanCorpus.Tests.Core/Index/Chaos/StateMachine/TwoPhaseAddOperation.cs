using FsCheck;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

internal sealed class TwoPhaseAddOperation(ModelDocument document) : TwoPhaseCommitOperation
{
    public override bool Pre(TwoPhaseCommitModel model) => !model.HasPreparedCommit;
    public override TwoPhaseCommitModel Run(TwoPhaseCommitModel model) => model.Add(document);
    public override Property Check(TwoPhaseCommitHarness actual, TwoPhaseCommitModel model) { actual.Add(document); return Succeeds(); }
    public override string ToString() => $"Add({document.Id})";
}
