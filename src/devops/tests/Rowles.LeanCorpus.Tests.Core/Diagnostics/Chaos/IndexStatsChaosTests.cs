using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

namespace Rowles.LeanCorpus.Tests.Core.Stats;

/// <summary>
/// Chaos tests for <see cref="IndexStats.WriteTo"/> when the statistics file cannot be replaced.
/// </summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Diagnostics)]
public sealed class IndexStatsChaosTests : IClassFixture<ChaosDirectoryFixture>
{
    private readonly ChaosDirectoryFixture _fixture;

    public IndexStatsChaosTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    private static IndexStats BuildStats() => new(
        totalDocCount: 50,
        liveDocCount: 50,
        avgFieldLengths: new(StringComparer.Ordinal) { ["body"] = 8.0f },
        fieldDocCounts: new(StringComparer.Ordinal) { ["body"] = 50 },
        fieldLengthSums: new(StringComparer.Ordinal) { ["body"] = 400L });

    /// <summary>
    /// On Windows a reader holding the old file makes the final move fail. The failure is injected
    /// here because other platforms allow the move.
    /// </summary>
    [Theory(DisplayName = "IndexStats.WriteTo: a refused move keeps the previous statistics")]
    [InlineData(nameof(StorageEffect.Deny))]
    [InlineData(nameof(StorageEffect.Fail))]
    public void WriteTo_RefusedMove_KeepsThePreviousStatistics(string effect)
    {
        string root = Path.Combine(_fixture.Path, $"stats_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "stats.json");
        BuildStats().WriteTo(path);
        var next = new IndexStats(60, 60, new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal));

        // Refuse every attempt, because Windows tries again after an access denial.
        StorageRule[] rules = [.. Enumerable.Range(1, 20).Select(attempt =>
            new StorageRule(FileOperation.Move, Enum.Parse<StorageEffect>(effect), "stats.json", Occurrence: attempt))];
        using (var plan = new StorageFaultPlan(root, rules))
        {
            next.WriteTo(path);
            Assert.True(plan.HitCount(0) > 0, "The move was not refused.");
        }

        Assert.Equal(50, IndexStats.TryLoadFrom(path)!.TotalDocCount);
        Assert.Equal([path], Directory.GetFiles(root));

        next.WriteTo(path);
        Assert.Equal(60, IndexStats.TryLoadFrom(path)!.TotalDocCount);
    }

}
