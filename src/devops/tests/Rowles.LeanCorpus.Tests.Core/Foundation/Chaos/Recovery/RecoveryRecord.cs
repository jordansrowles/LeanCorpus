namespace Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Recovery;

internal sealed record RecoveryRecord(string? Outcome, int Generation, RecoveryRejection[] Rejections)
{
    public override string ToString() =>
        $"{Outcome} generation {Generation}; rejected [{string.Join(", ", Rejections.Select(item => $"{item.Generation}:{item.Reason}:{item.FileName}"))}]";
}
