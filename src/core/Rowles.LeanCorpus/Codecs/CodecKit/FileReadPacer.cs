using System.Diagnostics;

namespace Rowles.LeanCorpus.Codecs.CodecKit;

/// <summary>Keeps a long sequential read under a speed limit and lets it be cancelled between steps.</summary>
internal sealed class FileReadPacer(long bytesPerSecond, CancellationToken cancellationToken)
{
    // Short waits are inaccurate, so they are saved up.
    private const double MinimumWaitMilliseconds = 10;
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private long _bytes;

    internal void Advance(int count)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bytesPerSecond <= 0)
            return;

        _bytes += count;
        double due = _bytes * 1000.0 / bytesPerSecond;
        double wait = due - Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds;
        if (wait < MinimumWaitMilliseconds)
            return;

        cancellationToken.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(wait));
        cancellationToken.ThrowIfCancellationRequested();
    }
}
