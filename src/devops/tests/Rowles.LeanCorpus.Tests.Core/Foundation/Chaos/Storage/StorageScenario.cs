using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

namespace Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

internal sealed record StorageScenario(long? Budget, StorageRule[] Rules)
{
    internal ChaosIoPlan ToPlan() => new(Budget, Rules.Select(rule => new ChaosIoRule(
        rule.Operation.ToString(), rule.Effect.ToString(), rule.Suffix, rule.Occurrence, rule.Bytes,
        rule.After?.ToString(), rule.RelativePath?.Replace('\\', '/'), rule.Start, rule.End)).ToArray());

    /// <summary>Maps a validated replay plan back onto this adapter's vocabulary.</summary>
    internal static StorageScenario FromPlan(ChaosIoPlan plan) => new(plan.Budget, plan.Rules.Select(rule =>
        new StorageRule(
            Parse<FileOperation>(rule.Operation),
            Parse<StorageEffect>(rule.Effect),
            rule.Suffix,
            rule.Occurrence,
            rule.Bytes,
            rule.After is null ? null : Parse<StoreCheckpoint>(rule.After),
            rule.RelativePath,
            rule.Start,
            rule.End)).ToArray());

    private static T Parse<T>(string value) where T : struct, Enum =>
        Enum.TryParse(value, ignoreCase: false, out T parsed) && Enum.IsDefined(parsed) && !int.TryParse(value, out _)
            ? parsed
            : throw new InvalidDataException($"Unknown {typeof(T).Name} '{value}' in the replay.");

    internal static StorageScenario Create(StorageProfile profile, int seed, string suffix)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seed);
        return profile switch
        {
            StorageProfile.WindowsContention => new(null, [new(FileOperation.Open, StorageEffect.Sharing, suffix)]),
            StorageProfile.Antivirus => new(null, [new(FileOperation.Open, StorageEffect.Locked, suffix),
                new(FileOperation.Delete, StorageEffect.DeletePending, suffix)]),
            StorageProfile.LowDisk => new(1 + seed % 7, []),
            StorageProfile.SlowStorage => new(null, [new(FileOperation.Flush, StorageEffect.Delay, suffix, Bytes: 1 + seed % 4)]),
            StorageProfile.Durability => new(null, [new(FileOperation.SyncFile, StorageEffect.Fail, suffix)]),
            StorageProfile.Hostile => new(null, [new(FileOperation.Write, StorageEffect.Corrupt, suffix, Bytes: seed % 8),
                new(FileOperation.Enumerate, StorageEffect.Shuffle, "", Bytes: seed)]),
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        };
    }
}
