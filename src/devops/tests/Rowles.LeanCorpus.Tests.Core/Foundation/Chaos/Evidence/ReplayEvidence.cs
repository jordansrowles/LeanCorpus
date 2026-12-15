using Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Shrinking;

namespace Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Evidence;

internal static class ReplayEvidence
{
    internal static void Check(ChaosReplayEnvelope replay, Action<ChaosReplayEnvelope> execute)
    {
        try
        {
            execute(replay);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            string signature = Signature(failure);
            var minimal = ChaosShrinker.Minimise(replay, candidate =>
            {
                if (TestContext.Current.CancellationToken.IsCancellationRequested)
                    return false;
                try { execute(candidate); }
                catch (Exception error) { return Signature(error) == signature; }
                return false;
            }, maximumAttempts: 32);
            TestContext.Current.AddAttachment("Original chaos replay", replay.Serialise(), replaceExistingValue: true);
            TestContext.Current.AddAttachment("Chaos replay", minimal.Serialise(), replaceExistingValue: true);
            throw;
        }
    }

    // Keep the failing operation and assertion site stable even as document counts and paths change.
    private static string Signature(Exception error)
    {
        string? site = error.StackTrace?.Split(Environment.NewLine)
            .FirstOrDefault(line => line.Contains("Rowles.LeanCorpus.Tests.Core.", StringComparison.Ordinal));
        return $"{error.GetType().FullName}|{error.Data["ChaosOperation"]}|{site}";
    }
}
