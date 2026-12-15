using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Execution;

namespace Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Evidence;

/// <summary>
/// Attaches chaos evidence through the ADR030 test route only when a test fails. A passing test
/// leaves nothing behind. Each attachment name is written once, replacing any earlier value.
/// </summary>
internal sealed class ChaosEvidence
{
    private readonly FailureEvidence _sources = new((name, content) =>
        TestContext.Current.AddAttachment(name, content, replaceExistingValue: true));

    internal ChaosEvidence Replay(Func<ChaosReplayEnvelope?> replay)
    {
        _sources.Add("Chaos replay", () => replay()?.Serialise());
        return this;
    }

    internal ChaosEvidence Plan(StorageFaultPlan plan)
    {
        _sources.Add("Chaos trace", () => plan.Trace);
        _sources.Add("Chaos resources", plan.ResourceState);
        return this;
    }

    internal ChaosEvidence Directory(string root)
    {
        _sources.Add("Store snapshot", () =>
        {
            using var directory = new MMapDirectory(root);
            return Describe(directory.CaptureDiagnostics(new StoreSnapshotOptions { IncludeFiles = true }));
        });
        return this;
    }

    internal ChaosEvidence Writer(IndexWriter writer)
    {
        _sources.Add("Store checkpoints", () => Describe(writer.CaptureStoreDiagnostics(
            new StoreSnapshotOptions { IncludeFiles = true })));
        return this;
    }

    internal ChaosEvidence Text(string name, Func<string?> capture)
    {
        _sources.Add(name, capture);
        return this;
    }

    internal void Run(Action body) => _sources.Run(body);

    internal static string Describe(StoreDiagnosticSnapshot snapshot) => string.Join(Environment.NewLine,
        [
            (snapshot with { Files = [], Trace = [] }).ToString(),
            .. snapshot.Files.Select(file => file.ToString()),
            .. snapshot.Trace.Select(entry => entry.ToString())
        ]);
}
