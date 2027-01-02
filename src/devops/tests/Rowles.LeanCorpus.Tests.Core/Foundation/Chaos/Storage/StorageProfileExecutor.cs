using Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

namespace Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

internal static class StorageProfileExecutor
{
    internal static string Run(string root, ChaosReplayEnvelope replay)
    {
        if (!Enum.TryParse<StorageProfile>(replay.Id.Region, out var profile) || profile.ToString() != replay.Id.Region ||
            !Enum.IsDefined(profile) || replay.Commands is not [var command] || command != $"Exercise({profile})" ||
            replay.Io is null)
            throw new InvalidDataException("Invalid storage profile replay.");
        var scenario = StorageScenario.FromPlan(replay.Io);
        var shape = StorageScenario.Create(profile, 0, ".data");
        if (scenario.Rules.Length != shape.Rules.Length || scenario.Budget.HasValue != shape.Budget.HasValue ||
            scenario.Budget >= 8 || scenario.Rules.Where((rule, i) => (rule with { Bytes = shape.Rules[i].Bytes }) != shape.Rules[i]).Any())
            throw new InvalidDataException("The I/O plan does not match its profile.");

        string path = Path.Combine(root, "fixture.data");
        using var plan = new StorageFaultPlan(root, scenario.Budget, null, scenario.Rules);
        Stream Create() => FileOpenRetry.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        if (profile is StorageProfile.WindowsContention or StorageProfile.Antivirus)
        {
            var error = Assert.Throws<IOException>(Create);
            Assert.Equal(profile == StorageProfile.WindowsContention ? 32 : 33, error.HResult & 0xffff);
            Assert.False(File.Exists(path));
            if (profile == StorageProfile.Antivirus)
            {
                using (Create()) { }
                if (OperatingSystem.IsWindows())
                {
                    FileOpenRetry.Delete(path);
                    Assert.False(File.Exists(path));
                }
                else
                    Assert.Throws<IOException>(() => FileOpenRetry.Delete(path));
            }
        }
        else
        {
            using (var output = Create())
            {
                if (profile == StorageProfile.LowDisk)
                    Assert.Throws<IOException>(() => output.Write(new byte[8]));
                else
                    output.Write(new byte[8]);
                output.Flush();
            }
            if (profile == StorageProfile.LowDisk)
                Assert.Equal(scenario.Budget, new FileInfo(path).Length);
            else if (profile == StorageProfile.Durability)
                Assert.Throws<DiskSyncException>(() => PlatformFileSystem.SyncFile(path));
            else if (profile == StorageProfile.Hostile)
            {
                Assert.Equal(1, File.ReadAllBytes(path).Sum(value => value));
                Assert.Single(FileOpenRetry.EnumerateFiles(root));
            }
        }
        for (int i = 0; i < scenario.Rules.Length; i++)
            Assert.True(plan.HitCount(i) >= scenario.Rules[i].Occurrence);
        Assert.Equal(0, plan.OpenStreams);
        Assert.Null(plan.ObservationFailure);
        return plan.ResourceState();
    }
}
