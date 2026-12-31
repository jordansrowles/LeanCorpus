namespace Rowles.LeanCorpus.Benchmarks;

/// <summary>
/// Shared helpers for benchmark temp directory management.
/// Centralises the Create/Delete pattern used across multiple benchmark classes
/// so that stale segment files don't accumulate in /tmp over a long benchmark run.
/// </summary>
public static class BenchmarkHelpers
{
    internal static string RepositoryRoot { get; } = ResolveRepositoryRoot();

    /// <summary>Carries this run's directory name to BenchmarkDotNet child processes.</summary>
    internal const string TempRunVariable = "LEANCORPUS_BENCHMARK_TEMP_RUN";

    /// <summary>
    /// This run's benchmark temporary directory (ADR046):
    /// <c>artifacts/tmp/benchmarks/run-&lt;LEANCORPUS_RUN_ID&gt;</c> for a managed run, otherwise
    /// <c>artifacts/tmp/benchmarks/local-&lt;guid&gt;</c>. Child processes inherit the same directory, and
    /// separate runs never share one.
    /// </summary>
    public static string TempRoot { get; } = ResolveTempRoot();

    /// <summary>
    /// Creates a unique temporary directory under <see cref="TempRoot"/>
    /// with the given prefix and a GUID suffix.
    /// </summary>
    public static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(TempRoot, $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Deletes this run's <see cref="TempRoot"/> tree, and only that tree. Other runs' directories
    /// under <c>artifacts/tmp/benchmarks</c> are never touched.
    /// </summary>
    public static void CleanTempRoot()
    {
        if (Directory.Exists(TempRoot))
        {
            // Aggressive GC to release any lingering mmap handles before nuking the tree.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Directory.Delete(TempRoot, recursive: true);
        }
    }

    private static string ResolveTempRoot()
    {
        // Anchor at the repository root so it works regardless of how BenchmarkDotNet sets the
        // current directory (ADR046).
        string areaRoot = Rowles.LeanCorpus.Tests.Shared.Fixtures.RepositoryTemporaryStorage.GetAreaRoot("benchmarks");
        string runName = ResolveRunName(
            Environment.GetEnvironmentVariable(TempRunVariable),
            Environment.GetEnvironmentVariable("LEANCORPUS_RUN_ID"));
        Environment.SetEnvironmentVariable(TempRunVariable, runName);
        string path = Path.Combine(areaRoot, runName);
        Rowles.LeanCorpus.Tests.Shared.Fixtures.RepositoryTemporaryStorage.EnsureSecureDirectory(path, "Benchmark run directory");
        return path;
    }

    /// <summary>
    /// Chooses this run's directory name: an inherited name, then <c>run-&lt;run id&gt;</c>, then a new
    /// <c>local-&lt;guid&gt;</c>. Names are restricted to ASCII letters, digits and hyphens.
    /// </summary>
    internal static string ResolveRunName(string? inherited, string? runId)
    {
        string name;
        if (!string.IsNullOrWhiteSpace(inherited))
            name = inherited;
        else if (!string.IsNullOrWhiteSpace(runId))
            name = string.Concat("run-", runId);
        else
            name = string.Concat("local-", Guid.NewGuid().ToString("N"));
        if (name.Length > 80 || !name.All(static character => char.IsAsciiLetterOrDigit(character) || character == '-'))
            throw new InvalidOperationException($"Benchmark temporary run name '{name}' is not a plain name.");
        return name;
    }

    private static string ResolveRepositoryRoot()
    {
        // Walk up from the benchmark assembly location until we find the
        // repository root (marked by global.json, the root build props and the
        // canonical solution under src/).
        var current = new DirectoryInfo(AppContext.BaseDirectory);

        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "global.json")) &&
                File.Exists(Path.Combine(current.FullName, "Directory.Build.props")) &&
                File.Exists(Path.Combine(current.FullName, "src", "Rowles.LeanCorpus.slnx")))
                return current.FullName;

            current = current.Parent;
        }

        // Fallback: use the current directory (shouldn't happen in practice).
        return Directory.GetCurrentDirectory();
    }

    /// <summary>
    /// Recursively deletes a directory if it exists. Retries after a full GC
    /// sweep when the first attempt fails with <see cref="IOException"/>,
    /// which can happen on Linux when mmap-backed files haven't been finalised.
    /// </summary>
    public static void DeleteDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // On Linux, MemoryMappedFile handles may not be fully released
            // until the GC finalises the SafeMemoryMappedViewHandle.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            // If it still fails after GC, let the exception propagate.
            // A transient /tmp-full run just has to clean up on the next attempt.
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
    }
}
