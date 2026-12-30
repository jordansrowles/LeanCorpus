namespace Rowles.LeanCorpus.Tests.Core.Index;

internal static class SoftDeleteTiming
{
    internal static void WaitForMillisecondRetention()
    {
        long expiry = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1;
        Assert.True(SpinWait.SpinUntil(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > expiry,
            TimeSpan.FromSeconds(10)), "The clock did not advance past the soft delete retention period.");
    }
}
