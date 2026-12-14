using FsCheck;
using FsCheck.Experimental;
using FsCheck.Fluent;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.RetiredCodecs;

internal sealed class RetiredCodecOperation(RetiredCodecAction action)
    : Operation<RetiredCodecLifecycleHarness, RetiredCodecLifecycleModel>
{
    public override RetiredCodecLifecycleModel Run(RetiredCodecLifecycleModel model)
        => model with { Step = model.Step + 1 };

    public override Property Check(RetiredCodecLifecycleHarness actual, RetiredCodecLifecycleModel model)
    {
        actual.Execute(action, model.Step);
        return Prop.ToProperty(true);
    }

    public override string ToString() => $"{action}()";
}
