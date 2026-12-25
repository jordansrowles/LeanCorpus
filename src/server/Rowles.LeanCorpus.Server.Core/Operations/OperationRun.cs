using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

namespace Rowles.LeanCorpus.Server.Core.Operations;

/// <summary>What an operation's work receives: its caller's context and a way to report progress.</summary>
internal sealed class OperationRun(OperationEntry entry, OperationContext context, TimeProvider time)
{
    internal OperationContext Context { get; } = context;

    internal string OperationId => entry.Status.OperationId;

    internal TimeProvider Time { get; } = time;

    internal void Report(long completed, long? total, string? stage) => entry.Report(new OperationProgress(completed, total, stage));
}
