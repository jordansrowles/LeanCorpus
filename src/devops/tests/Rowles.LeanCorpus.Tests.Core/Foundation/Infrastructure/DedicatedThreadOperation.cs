using System.Runtime.ExceptionServices;

namespace Rowles.LeanCorpus.Tests.Core.Foundation;

internal sealed class DedicatedThreadOperation : IDisposable
{
    private static readonly TimeSpan GuardTimeout = TimeSpan.FromSeconds(10);
    private readonly ManualResetEventSlim _started = new();
    private readonly ManualResetEventSlim _completed = new();
    private readonly Thread _thread;
    private Exception? _failure;

    internal DedicatedThreadOperation(Action operation, string name)
    {
        _thread = new Thread(() =>
        {
            _started.Set();
            try { operation(); }
            catch (Exception exception) { _failure = exception; }
            finally { _completed.Set(); }
        })
        {
            IsBackground = false,
            Name = name,
        };
        _thread.Start();
        WaitFor(_started, "thread started");
    }

    internal bool IsCompleted => _completed.IsSet;

    internal void Join()
    {
        WaitFor(_completed, "thread completed");
        if (!_thread.Join(GuardTimeout))
            throw new TimeoutException($"Dedicated thread '{_thread.Name}' did not join.");
        if (_failure is not null)
            ExceptionDispatchInfo.Capture(_failure).Throw();
    }

    /// <summary>
    /// Waits until the operation is blocked, so that a test can tell a call that waits from one that has not got there yet.
    /// Fails if the operation finishes instead.
    /// </summary>
    internal void WaitUntilBlocked(string message = "The operation finished instead of waiting.")
    {
        long deadline = Environment.TickCount64 + (long)GuardTimeout.TotalMilliseconds;
        // One sample could be a short wait for a lock on the way, so ask for ten in a row.
        for (int samples = 0; samples < 10;)
        {
            Assert.False(IsCompleted, message);
            Assert.True(Environment.TickCount64 < deadline, $"Thread '{_thread.Name}' neither finished nor waited.");
            samples = (_thread.ThreadState & ThreadState.WaitSleepJoin) != 0 ? samples + 1 : 0;
            Thread.Sleep(5);
        }
    }

    internal static void WaitFor(ManualResetEventSlim signal, string state)
    {
        if (!signal.Wait(GuardTimeout))
            throw new TimeoutException($"Timed out waiting for expected state: {state}.");
    }

    public void Dispose()
    {
        Join();
        _started.Dispose();
        _completed.Dispose();
    }
}
