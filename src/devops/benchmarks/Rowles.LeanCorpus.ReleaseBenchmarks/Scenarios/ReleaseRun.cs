using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Rowles.LeanCorpus.ReleaseBenchmarks.Corpus;
using Rowles.LeanCorpus.ReleaseBenchmarks.Engines;
using Rowles.LeanCorpus.ReleaseBenchmarks.Protocol;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Scenarios;

/// <summary>
/// State for the single cell this process runs. BenchmarkDotNet constructs the scenario classes itself in
/// process, so they read their inputs from here.
/// </summary>
public sealed class ReleaseRun(ReleaseRunRequest request, IReleaseEngine engine, ReleaseQueries? queries)
{
    private static ReleaseRun? current;

    public static ReleaseRun Current
    {
        get => current ?? throw new InvalidOperationException("No release benchmark cell is active in this process.");
        set => current = value;
    }

    public ReleaseRunRequest Request { get; } = request;

    public IReleaseEngine Engine { get; } = engine;

    public ReleaseQueries Queries => queries ?? throw new InvalidOperationException("This scenario has no frozen queries.");

    public ConcurrentDictionary<string, double> Metrics { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, ReleaseAnswers> Answers { get; } = new(StringComparer.Ordinal);

    /// <summary>The index built by the single-producer ingest cell and read by every later cell of the version.</summary>
    public string SharedIndex => Path.Combine(Request.WorkDirectory, "index");

    public string ScratchIndex => Path.Combine(Request.WorkDirectory, "scratch");

    public void ResetScratch()
    {
        DeleteScratch();
        Directory.CreateDirectory(ScratchIndex);
    }

    public void CopySharedIndexToScratch()
    {
        ResetScratch();
        foreach (var file in Directory.GetFiles(SharedIndex))
            File.Copy(file, Path.Combine(ScratchIndex, Path.GetFileName(file)));
    }

    public void DeleteScratch()
    {
        if (Directory.Exists(ScratchIndex))
            Directory.Delete(ScratchIndex, recursive: true);
    }

    public void RecordAnswers(string name, IReadOnlyList<IReadOnlyList<string>> results) =>
        Answers[name] = new ReleaseAnswers(Hash(results), results.Count(static result => result.Count == 0), results);

    public static string Hash(IReadOnlyList<IReadOnlyList<string>> results) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', results.Select(static result => string.Join(',', result))))));

    public static long DirectoryBytes(string path) =>
        new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(static file => file.Length);
}
