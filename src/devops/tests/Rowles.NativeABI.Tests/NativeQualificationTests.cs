using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Rowles.NativeABI.Tests;

public sealed class NativeQualificationTests
{
    private static string Setting(string name) => Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException("Run through devops test abi --native.");

    [Fact(Explicit = true)]
    public async Task PublishedLibrariesServeCompiledClients()
    {
        WindowsCompiler.Prepare();
        string root = Setting("ABI_ROOT");
        string framework = Setting("ABI_FRAMEWORK");
        string configuration = Setting("ABI_CONFIGURATION");
        string rid = Setting("ABI_RID");
        Assert.Equal(RuntimeInformation.RuntimeIdentifier, rid);
        string output = Path.GetFullPath(Setting("LEANCORPUS_ARTIFACT_DIR"), root);
        string zoo = Path.Combine(root, "src/examples/Rowles.NativeABI.Example.Zoo");
        string feed = Path.Combine(root, "artifacts/native");
        string cache = Path.Combine(output, "packages");
        string fallback = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        string managed = Path.Combine(root, "artifacts/bin/Rowles.NativeABI.Example.Zoo",
            $"{configuration.ToLowerInvariant()}_{framework}_{rid}", "zoo.dll");
        bool windows = OperatingSystem.IsWindows();
        bool mac = OperatingSystem.IsMacOS();
        string extension = windows ? ".dll" : mac ? ".dylib" : ".so";
        string[] settings = ["-c", configuration, "-m:2", "-p:NuGetAudit=false"];
        var cancellation = TestContext.Current.CancellationToken;

        async Task<string> Run(string directory, string command, params string[] arguments)
        {
            var start = new ProcessStartInfo(command)
            {
                WorkingDirectory = directory, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(command == "dotnet" ? TimeSpan.FromMinutes(15) : TimeSpan.FromMinutes(1));
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw;
            }
            var log = await stdout + await stderr;
            await File.AppendAllTextAsync(Path.Combine(output, "qualification.log"),
                command + " " + string.Join(" ", arguments) + Environment.NewLine + log, cancellation);
            Assert.True(process.ExitCode == 0, $"{command} exited with {process.ExitCode}\n{log}");
            return log;
        }

        await Run(root, "dotnet", ["pack", "src/native/Rowles.NativeABI", .. settings, "-o", feed]);
        string tool = Path.Combine(cache, "rowles.nativeabi", "0.1.0", "tools", framework, "Rowles.NativeABI.Tool.dll");
        async Task<string> Publish(string revision)
        {
            string directory = Path.Combine(output, revision);
            await Run(root, "dotnet", ["publish", zoo, .. settings, "-f", framework, "-r", rid,
                "-p:UseNativePackage=true", "-p:NativeABIRequireLock=true", "-p:IlcSingleThreaded=true",
                "-p:ZooRevision=" + revision, "-p:RestorePackagesPath=" + cache,
                "-p:RestoreFallbackFolders=" + fallback, "-p:RestoreConfigFile=" + Path.Combine(zoo, "NuGet.local.config"),
                "-o", directory]);
            string library = Directory.GetFiles(directory, "*zoo" + extension).Single();
            string header = Path.Combine(directory, "zoo.h");
            await Run(root, "dotnet", tool, "header", managed, header);
            await Run(root, "dotnet", tool, "verify", managed, library, header, Path.Combine(zoo, "native-abi.lock"), "--json");
            await Run(root, "dotnet", tool, "report", managed, "--json");
            string candidate = Path.Combine(directory, "review.tsv");
            string baseline = Path.Combine(directory, "reviewed.tsv");
            await Run(root, "dotnet", tool, "review", managed, candidate, "-");
            await Run(root, "dotnet", tool, "accept-review", candidate, baseline);
            await Run(root, "dotnet", tool, "review", managed, candidate, baseline, "--strict", "--json");
            if (OperatingSystem.IsLinux())
                Assert.Contains("NODELETE", await Run(root, "readelf", "-d", library));
            return library;
        }

        var first = await Publish("Original");
        string original = Path.GetDirectoryName(first)!;
        string source = Path.Combine(zoo, "contracts.c");
        foreach (bool cpp in new[] { false, true })
        {
            var client = cpp ? "consumer" : "contracts";
            if (windows)
                await Run(original, "cl", "/nologo", "/W4", "/WX", "/I.",
                    cpp ? "/std:c++17" : "/std:c11", (cpp ? "/Tp" : "/Tc") + source, Path.ChangeExtension(first, ".lib"), "/Fe:" + client + ".exe");
            else
                await Run(original, cpp ? "c++" : "cc", cpp ? "-std=c++17" : "-std=c11",
                    "-Wall", "-Wextra", "-Werror", "-pedantic", "-I.", "-x", cpp ? "c++" : "c", source,
                    "-x", "none", "-L.", mac ? first : "-l:" + Path.GetFileName(first),
                    mac ? "-Wl,-rpath,@loader_path" : "-Wl,-rpath,$ORIGIN", "-o", client);
            await Run(original, Path.Combine(original, client + (windows ? ".exe" : "")));
        }
        var second = await Publish("Next");
        string next = Path.GetDirectoryName(second)!;
        Assert.NotEqual(await File.ReadAllTextAsync(Path.Combine(original, "review.tsv"), cancellation),
            await File.ReadAllTextAsync(Path.Combine(next, "review.tsv"), cancellation));
        string executable = windows ? "contracts.exe" : "contracts";
        File.Copy(Path.Combine(original, executable), Path.Combine(next, executable));
        await Run(next, Path.Combine(next, executable));
        await Run(next, windows ? "python" : "python3", "-B", Path.Combine(zoo, "test.py"), first, second);
    }
}
