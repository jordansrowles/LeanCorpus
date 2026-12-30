using System.Diagnostics;
using System.Text;
using Rowles.LeanCorpus.Labs;

namespace Rowles.LeanCorpus.DevOps.Labs;

internal sealed record LabSource(string Commit, bool Dirty, string Fingerprint)
{
    // Read-only probes do not create log directories during validate/dry-run.
    public static async Task<LabSource> CaptureAsync(string root, CancellationToken token)
    {
        var commit = (await Git(root, ["rev-parse", "HEAD"], token)).Trim();
        var status = await Git(root, ["status", "--porcelain=v1", "--untracked-files=all"], token);
        var files = await Git(root, ["ls-files", "-z", "--cached", "--others", "--exclude-standard"], token);
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(commit + "\n" + status));
        foreach (var path in files.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(Encoding.UTF8.GetBytes(path + "\0"));
            var full = Path.Combine(root, path);
            hash.AppendData(Encoding.UTF8.GetBytes(File.Exists(full) ? LabPlanner.HashFile(full) : "missing"));
        }
        return new(commit, status.Length != 0, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    private static async Task<string> Git(string root, string[] arguments, CancellationToken token)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo("git") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } }; // NOSONAR S4036: resolved from PATH, like every DevOps git probe.
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        if (!process.Start()) throw new IOException("Could not start git provenance probe.");
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token);
        }
        catch
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        var result = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0) throw new IOException($"Git provenance probe failed: {error}");
        return result;
    }
}
