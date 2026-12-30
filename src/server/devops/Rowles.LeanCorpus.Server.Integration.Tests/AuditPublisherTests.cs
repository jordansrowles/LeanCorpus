using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.Audit;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

[Area(TestArea.Server)]
public sealed class AuditPublisherTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RecordsThatCannotBeWrittenAreKeptAndWrittenOnceTheLogRecovers()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "audit-");
        try
        {
            LeanCorpusSecurityOptions options = new() { SystemRoot = root };
            await using JsonlAuditPublisher publisher = new(options);
            await publisher.StartAsync(Ct);
            // A directory where the active file belongs makes every append fail, on every platform.
            string active = Path.Combine(root, "audit", "unauthenticated.jsonl");
            Directory.CreateDirectory(active);

            for (int i = 0; i < 3; i++)
                await publisher.PublishSecurityEventAsync(OperationKind.SignIn, CallerIdentity.Anonymous, false, "invalid_credentials", $"attempt {i}", Ct);
            await WaitUntilAsync(() => publisher.Status is { PendingRecords: 3, LastFailure: not null });
            Assert.Equal(0, publisher.Status.LostRecords);

            Directory.Delete(active);
            await WaitUntilAsync(() => publisher.Status.PendingRecords == 0);
            Assert.True(publisher.Status.IsComplete);
            await publisher.StopAsync(Ct);
            string[] lines = await File.ReadAllLinesAsync(active, Ct);
            Assert.Equal(3, lines.Length);
            Assert.Contains("attempt 2", lines[^1], StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LongTextFromACallerIsCutBeforeItReachesTheLog()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "audit-");
        try
        {
            LeanCorpusSecurityOptions options = new() { SystemRoot = root };
            await using JsonlAuditPublisher publisher = new(options);
            // The names and the detail come from callers, who need not be signed in. Uncut, a few dozen large
            // requests would rotate every older record out of the log. A pair at the cut must not be split.
            string text = new string('n', 255) + string.Concat(Enumerable.Repeat("\U0001F600", 200_000));
            OperationContext context = new("request", OperationKind.Search, new CallerIdentity(text, null, [], false), DateTimeOffset.UtcNow, text);
            await publisher.PublishAsync(new AuditEvent(context, false, "unauthenticated"), Ct);
            await publisher.PublishSecurityEventAsync(OperationKind.SignIn, new CallerIdentity(text, null, [], false), false, "invalid_credentials", text, Ct);

            string log = await File.ReadAllTextAsync(Path.Combine(root, "audit", "unauthenticated.jsonl"), Ct);
            Assert.InRange(log.Length, 1, 16_384);
            IReadOnlyList<AuditRecord> records = new AuditLogReader(options).ReadRecent(10);
            Assert.Equal(2, records.Count);
            Assert.Equal(new string('n', 255), records[1].IndexName);
            Assert.Equal(new string('n', 255), records[0].Subject);
            Assert.StartsWith(new string('n', 255), records[0].Detail, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AFullSpoolDropsTheOldestRecordsAndCountsThem()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "audit-");
        try
        {
            LeanCorpusSecurityOptions options = new() { SystemRoot = root, MaximumPendingAuditRecords = 2 };
            await using JsonlAuditPublisher publisher = new(options);
            await publisher.StartAsync(Ct);
            Directory.CreateDirectory(Path.Combine(root, "audit", "unauthenticated.jsonl"));

            for (int i = 0; i < 5; i++)
                await publisher.PublishSecurityEventAsync(OperationKind.SignIn, CallerIdentity.Anonymous, false, "invalid_credentials", null, Ct);
            await WaitUntilAsync(() => publisher.Status.PendingRecords + publisher.Status.LostRecords == 5);
            Assert.Equal((2L, 3L), (publisher.Status.PendingRecords, publisher.Status.LostRecords));
            Assert.False(publisher.Status.IsComplete);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WithoutTheWriterAFailedWriteIsCountedInsteadOfFailingTheCaller()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "audit-");
        try
        {
            // Never started, as in a host that does not run hosted services: records are written inline.
            LeanCorpusSecurityOptions options = new() { SystemRoot = root };
            await using JsonlAuditPublisher publisher = new(options);
            Directory.CreateDirectory(Path.Combine(root, "audit", "unauthenticated.jsonl"));

            await publisher.PublishSecurityEventAsync(OperationKind.SignIn, CallerIdentity.Anonymous, false, "invalid_credentials", null, Ct);

            Assert.Equal(1, publisher.Status.LostRecords);
            Assert.NotNull(publisher.Status.LastFailure);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CallersWhoAreNotSignedInCannotPushOutOtherRecords()
    {
        using AuditDirectoryScope scope = new();
        LeanCorpusSecurityOptions options = new() { SystemRoot = scope.Root, MaximumAuditFileBytes = 4096, MaximumAuditFiles = 3, MaximumUnauthenticatedAuditFiles = 2 };
        TestClock clock = new();
        await using JsonlAuditPublisher publisher = new(options, time: clock);
        await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, s_administrator, true, null, "create user writer", Ct);
        for (int i = 0; i < 500; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await publisher.PublishSecurityEventAsync(OperationKind.SignIn, CallerIdentity.Anonymous, false, "invalid_credentials", $"attempt {i}", Ct);
        }

        Assert.Equal("audit.jsonl", Assert.Single(Directory.GetFiles(scope.Audit, "audit*")).Split(Path.DirectorySeparatorChar)[^1]);
        Assert.Equal(3, Directory.GetFiles(scope.Audit, "unauthenticated*").Length);
        IReadOnlyList<AuditRecord> records = new AuditLogReader(options).ReadRecent(1000);
        Assert.Equal("create user writer", records[^1].Detail);
        Assert.InRange(records.Count, 20, 100);
        Assert.Equal(Enumerable.Range(0, records.Count - 1).Select(static back => $"attempt {499 - back}"), records.SkipLast(1).Select(static record => record.Detail));
        AuditRecord administration = Assert.Single(new AuditLogReader(options).ReadRecent(1, new AuditQuery(Operation: "ManageSecurity")));
        Assert.Equal("user:admin", administration.Subject);
    }

    [Fact]
    public async Task AFullSpoolDropsRecordsOfCallersWhoAreNotSignedInFirst()
    {
        using AuditDirectoryScope scope = new();
        LeanCorpusSecurityOptions options = new() { SystemRoot = scope.Root, MaximumPendingAuditRecords = 3 };
        await using JsonlAuditPublisher publisher = new(options);
        await publisher.StartAsync(Ct);
        string[] blocked = [Path.Combine(scope.Audit, "audit.jsonl"), Path.Combine(scope.Audit, "unauthenticated.jsonl")];
        foreach (string path in blocked)
            Directory.CreateDirectory(path);

        await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, s_administrator, true, null, "first", Ct);
        await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, s_administrator, true, null, "second", Ct);
        for (int i = 0; i < 5; i++)
            await publisher.PublishSecurityEventAsync(OperationKind.SignIn, CallerIdentity.Anonymous, false, "invalid_credentials", $"attempt {i}", Ct);
        await WaitUntilAsync(() => publisher.Status is { PendingRecords: 3, LostRecords: 4 });
        foreach (string path in blocked)
            Directory.Delete(path);
        await WaitUntilAsync(() => publisher.Status.PendingRecords == 0);

        Assert.Equal(["attempt 4", "second", "first"], new AuditLogReader(options).ReadRecent(10).Select(static record => record.Detail));

        // With only signed-in users' records left, the limit still holds and the oldest go.
        File.Move(blocked[0], blocked[0] + ".kept");
        Directory.CreateDirectory(blocked[0]);
        for (int i = 0; i < 5; i++)
            await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, s_administrator, true, null, $"change {i}", Ct);
        await WaitUntilAsync(() => publisher.Status is { PendingRecords: 3, LostRecords: 6 });
        Directory.Delete(blocked[0]);
        await WaitUntilAsync(() => publisher.Status.PendingRecords == 0);
        Assert.Equal(["change 4", "change 3", "change 2"],
            new AuditLogReader(options).ReadRecent(10, new AuditQuery(Subject: "user:admin")).Select(static record => record.Detail));
    }

    [Fact]
    public async Task AFileThatCannotBeWrittenDoesNotHoldUpTheOther()
    {
        using AuditDirectoryScope scope = new();
        LeanCorpusSecurityOptions options = new() { SystemRoot = scope.Root };
        await using JsonlAuditPublisher publisher = new(options);
        await publisher.StartAsync(Ct);
        string blocked = Path.Combine(scope.Audit, "audit.jsonl");
        Directory.CreateDirectory(blocked);

        await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, s_administrator, true, null, "held", Ct);
        await publisher.PublishSecurityEventAsync(OperationKind.SignIn, CallerIdentity.Anonymous, false, "invalid_credentials", "written", Ct);
        await WaitUntilAsync(() => File.Exists(Path.Combine(scope.Audit, "unauthenticated.jsonl")) && publisher.Status.PendingRecords == 1);
        Directory.Delete(blocked);
        await WaitUntilAsync(() => publisher.Status.PendingRecords == 0);

        await publisher.StopAsync(Ct);
        Assert.Single(await File.ReadAllLinesAsync(blocked, Ct));
        Assert.Single(await File.ReadAllLinesAsync(Path.Combine(scope.Audit, "unauthenticated.jsonl"), Ct));
    }

    [Fact]
    public async Task RecordsOlderThanTheRetentionAreRemovedFromEveryFile()
    {
        using AuditDirectoryScope scope = new();
        LeanCorpusSecurityOptions options = new() { SystemRoot = scope.Root, MaximumAuditFileBytes = 4096, MaximumAuditFiles = 50, AuditRetention = TimeSpan.FromDays(10) };
        TestClock clock = new();
        await using (JsonlAuditPublisher writer = new(options, time: clock))
        {
            for (int day = 0; day < 40; day++)
            {
                await writer.PublishSecurityEventAsync(OperationKind.ManageSecurity, s_administrator, true, null, $"day {day}", Ct);
                await writer.PublishSecurityEventAsync(OperationKind.SignIn, CallerIdentity.Anonymous, false, "invalid_credentials", $"day {day}", Ct);
                clock.Advance(TimeSpan.FromDays(1));
            }
        }
        // Without a running server, writing a record removes old ones. The last was written on day 39, so 29 to 39 stay.
        Assert.Equal(22, new AuditLogReader(options).ReadRecent(100).Count);

        // A running server removes them without new records, and keeps what follows a damaged line.
        string active = Path.Combine(scope.Audit, "audit.jsonl");
        await File.WriteAllBytesAsync(active, [0xFF, 0xFE, (byte)'\n', .. await File.ReadAllBytesAsync(active, Ct)], Ct);
        clock.Advance(TimeSpan.FromDays(5));
        await using JsonlAuditPublisher server = new(options, time: clock);
        await server.StartAsync(Ct);
        await server.StopAsync(Ct);
        Assert.Equal(10, new AuditLogReader(options).ReadRecent(100).Count);
        Assert.Equal(Enumerable.Range(35, 5).Reverse().Select(static day => $"day {day}"),
            new AuditLogReader(options).ReadRecent(100, new AuditQuery(Subject: "user:admin")).Select(static record => record.Detail));
        foreach (string file in Directory.GetFiles(scope.Audit))
        {
            Assert.DoesNotContain("day 34", await File.ReadAllTextAsync(file, Ct), StringComparison.Ordinal);
            Assert.EndsWith(".jsonl", file, StringComparison.Ordinal);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }

        // When every record is too old, the files go as well.
        clock.Advance(TimeSpan.FromDays(100));
        await using JsonlAuditPublisher later = new(options, time: clock);
        await later.StartAsync(Ct);
        Assert.Empty(Directory.GetFiles(scope.Audit));
    }

    [Fact]
    public async Task ARemovalThatFailedIsTriedAgainAMinuteLater()
    {
        using AuditDirectoryScope scope = new();
        LeanCorpusSecurityOptions options = new() { SystemRoot = scope.Root, AuditRetention = TimeSpan.FromDays(10) };
        TestClock clock = new();
        await using JsonlAuditPublisher publisher = new(options, time: clock);
        await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, s_administrator, true, null, "old", Ct);
        await publisher.PublishSecurityEventAsync(OperationKind.SignIn, CallerIdentity.Anonymous, false, "invalid_credentials", "old", Ct);
        clock.Advance(TimeSpan.FromDays(11));

        // The log cannot be replaced, as on Windows while somebody reads it.
        string blocked = Path.Combine(scope.Audit, "trimmed.tmp");
        Directory.CreateDirectory(blocked);
        await publisher.StartAsync(Ct);
        Assert.Equal(2, new AuditLogReader(options).ReadRecent(10).Count);
        Directory.Delete(blocked);
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(2, new AuditLogReader(options).ReadRecent(10).Count);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(new AuditLogReader(options).ReadRecent(10));
    }

    [Fact]
    public async Task OneFileThatCannotBeRemovedDoesNotStopTheOthersAndIsTriedAgain()
    {
        using AuditDirectoryScope scope = new();
        LeanCorpusSecurityOptions options = new() { SystemRoot = scope.Root, AuditRetention = TimeSpan.FromDays(10) };
        TestClock clock = new();
        await using JsonlAuditPublisher publisher = new(options, time: clock);
        await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, s_administrator, true, null, "old", Ct);
        clock.Advance(TimeSpan.FromDays(11));

        // Two older files that still hold an expired record. Nobody can open the newer one, which comes first.
        string active = Path.Combine(scope.Audit, "audit.jsonl");
        string free = AuditFileSet.SignedIn.RotatedPath(scope.Audit, clock.GetUtcNow() - TimeSpan.FromDays(2));
        string busy = AuditFileSet.SignedIn.RotatedPath(scope.Audit, clock.GetUtcNow() - TimeSpan.FromDays(1));
        File.Copy(active, free);
        File.Copy(active, busy);
        FileStream? block = null;
        if (OperatingSystem.IsWindows())
            block = new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.None);
        else
            File.SetUnixFileMode(busy, UnixFileMode.None);

        await publisher.StartAsync(Ct);
        Assert.Equal([busy], Directory.GetFiles(scope.Audit));

        if (OperatingSystem.IsWindows())
            await block!.DisposeAsync();
        else
            File.SetUnixFileMode(busy, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(Directory.GetFiles(scope.Audit));
    }

    [Fact]
    public async Task AReaderOfTheLogOnlyDelaysTheRemoval()
    {
        using AuditDirectoryScope scope = new();
        LeanCorpusSecurityOptions options = new() { SystemRoot = scope.Root, AuditRetention = TimeSpan.FromDays(10) };
        TestClock clock = new();
        await using JsonlAuditPublisher publisher = new(options, time: clock);
        foreach (string detail in new[] { "old", "kept" })
        {
            await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, s_administrator, true, null, detail, Ct);
            await publisher.PublishSecurityEventAsync(OperationKind.SignIn, CallerIdentity.Anonymous, false, "invalid_credentials", detail, Ct);
            clock.Advance(TimeSpan.FromDays(8));
        }

        string active = Path.Combine(scope.Audit, "audit.jsonl");
        await using (new FileStream(active, FileMode.Open, FileAccess.Read, OperatingSystem.IsWindows() ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete))
        {
            await publisher.StartAsync(Ct);
            Assert.DoesNotContain("old", await File.ReadAllTextAsync(Path.Combine(scope.Audit, "unauthenticated.jsonl"), Ct), StringComparison.Ordinal);
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        await publisher.StopAsync(Ct);
        Assert.Equal(["kept", "kept"], new AuditLogReader(options).ReadRecent(10).Select(static record => record.Detail));
    }

    [Fact]
    public async Task WithoutARetentionOldRecordsStay()
    {
        using AuditDirectoryScope scope = new();
        LeanCorpusSecurityOptions options = new() { SystemRoot = scope.Root, AuditRetention = TimeSpan.Zero };
        TestClock clock = new();
        await using JsonlAuditPublisher publisher = new(options, time: clock);
        await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, s_administrator, true, null, "old", Ct);
        clock.Advance(TimeSpan.FromDays(5000));
        await publisher.StartAsync(Ct);
        await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, s_administrator, true, null, "new", Ct);
        await publisher.StopAsync(Ct);

        Assert.Equal(["new", "old"], new AuditLogReader(options).ReadRecent(10).Select(static record => record.Detail));
        Assert.Equal(TimeSpan.FromDays(90), new LeanCorpusSecurityOptions().AuditRetention);
        Assert.Throws<InvalidOperationException>(new LeanCorpusSecurityOptions { SystemRoot = scope.Root, AuditRetention = TimeSpan.FromDays(-1) }.Validate);
        Assert.Throws<InvalidOperationException>(new LeanCorpusSecurityOptions { SystemRoot = scope.Root, MaximumUnauthenticatedAuditFiles = 0 }.Validate);
    }

    [Fact]
    public async Task ReadingALongLogKeepsOnlyTheAnswerInMemory()
    {
        using AuditDirectoryScope scope = new();
        LeanCorpusSecurityOptions options = new() { SystemRoot = scope.Root, MaximumAuditFileBytes = 64 * 1024 * 1024 };
        await using (JsonlAuditPublisher publisher = new(options))
        {
            await publisher.StartAsync(Ct);
            string detail = new('\u00E9', 1000);
            for (int i = 0; i < 20_000; i++)
                await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, s_administrator, i % 10_000 != 0, null, $"{i} {detail}", Ct);
        }
        string active = Path.Combine(scope.Audit, "audit.jsonl");
        long length = new FileInfo(active).Length;
        Assert.True(length > 20_000_000, $"The log has {length} bytes.");
        AuditLogReader reader = new(options);

        long before = GC.GetAllocatedBytesForCurrentThread();
        IReadOnlyList<AuditRecord> newest = reader.ReadRecent(500, cancellationToken: Ct);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(Enumerable.Range(0, 500).Select(static back => 19_999 - back), newest.Select(static record => int.Parse(record.Detail!.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture)));
        Assert.True(allocated < length / 4, $"Reading 500 records allocated {allocated} bytes from a log of {length}.");

        // Records that cross the borders of the pieces are read whole, to the first line of the file.
        Assert.Equal(["10000", "0"], reader.ReadRecent(500, new AuditQuery(FailuresOnly: true), Ct).Select(static record => record.Detail!.Split(' ')[0]));
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();
        Assert.Throws<OperationCanceledException>(() => reader.ReadRecent(500, cancellationToken: cancelled.Token));
    }

    [Fact]
    public async Task OnlyTheServersOwnAccountCanReadTheLog()
    {
        using AuditDirectoryScope scope = new();
        // The directories exist already, and others may read them.
        Directory.CreateDirectory(scope.Audit);
        string older = Path.Combine(scope.Audit, "audit-20260101T000000000Z.jsonl");
        await File.WriteAllTextAsync(older, string.Empty, Ct);
        // Kept however old it is, so that its permissions can be checked.
        await using JsonlAuditPublisher publisher = new(new LeanCorpusSecurityOptions { SystemRoot = scope.Root, AuditRetention = TimeSpan.Zero });
        await publisher.PublishSecurityEventAsync(OperationKind.ManageSecurity, s_administrator, true, null, null, Ct);
        Assert.True(File.Exists(older));

        if (OperatingSystem.IsWindows())
        {
            foreach (string path in new[] { scope.Root, scope.Audit })
                Assert.True(new DirectoryInfo(path).GetAccessControl().AreAccessRulesProtected);
            AssertPrivateOnWindows(new DirectoryInfo(scope.Root).GetAccessControl());
            AssertPrivateOnWindows(new DirectoryInfo(scope.Audit).GetAccessControl());
            AssertPrivateOnWindows(new FileInfo(Path.Combine(scope.Audit, "audit.jsonl")).GetAccessControl());
            AssertPrivateOnWindows(new FileInfo(older).GetAccessControl());
        }
        else
        {
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Assert.Equal((ownerOnly, ownerOnly), (File.GetUnixFileMode(scope.Root), File.GetUnixFileMode(scope.Audit)));
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void AssertPrivateOnWindows(FileSystemSecurity security)
    {
        using WindowsIdentity server = WindowsIdentity.GetCurrent();
        string[] accounts = [.. security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(static rule => rule.IdentityReference.Value).Distinct().Order(StringComparer.Ordinal)];
        // The system account and administrators.
        Assert.Equal(new[] { server.User!.Value, "S-1-5-18", "S-1-5-32-544" }.Distinct().Order(StringComparer.Ordinal), accounts);
    }

    private static readonly CallerIdentity s_administrator = new("user:admin", null, [LeanCorpusRoles.Administrator], true);

    /// <summary>Time that only moves when a test says so. A timer that is due runs before <see cref="Advance"/> returns.</summary>
    private sealed class TestClock : TimeProvider
    {
        private readonly List<Timer> _timers = [];
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Timer timer = new(this, () => callback(state));
            _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan time)
        {
            _now += time;
            foreach (Timer timer in _timers)
                timer.RunIfDue();
        }

        private sealed class Timer(TestClock clock, Action run) : ITimer
        {
            private DateTimeOffset? _due;
            private TimeSpan _period;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                _period = period;
                RunIfDue();
                return true;
            }

            public void RunIfDue()
            {
                if (_due is not { } due || due > clock._now)
                    return;
                _due = _period == Timeout.InfiniteTimeSpan ? null : clock._now + _period;
                run();
            }

            public void Dispose() => _due = null;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class AuditDirectoryScope : IDisposable
    {
        public string Root { get; } = RepositoryTemporaryStorage.NewPath("server-tests", "audit-");

        public string Audit => Path.Combine(Root, "audit");

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(elapsed.Elapsed < Deadline, "The audit writer did not reach the expected state in time.");
            await Task.Delay(20, Ct);
        }
    }
}
