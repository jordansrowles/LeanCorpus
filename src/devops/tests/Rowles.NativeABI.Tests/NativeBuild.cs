using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Rowles.NativeABI.Tests;

/// <summary>Packs the generator, then publishes and checks native libraries that use the package.</summary>
internal sealed class NativeBuild
{
    private static readonly Lock s_packing = new();
    private static readonly Lock s_log = new();
    private static Task<string>? s_pack;
    private readonly string _configuration = Setting("ABI_CONFIGURATION");
    private readonly string _framework = Setting("ABI_FRAMEWORK");
    private readonly string _rid = Setting("ABI_RID");
    private readonly string _packages;
    private readonly CancellationToken _cancellation = TestContext.Current.CancellationToken;

    public NativeBuild()
    {
        WindowsCompiler.Prepare();
        Assert.Equal(RuntimeInformation.RuntimeIdentifier, _rid);
        Root = Setting("ABI_ROOT");
        Output = Path.GetFullPath(Setting("LEANCORPUS_ARTIFACT_DIR"), Root);
        _packages = Path.Combine(Output, "packages");
    }

    public static string Python => OperatingSystem.IsWindows() ? "python" : "python3";
    public string Root { get; }
    public string Output { get; }

    private string[] Settings => ["-c", _configuration, "-m:2", "-p:NuGetAudit=false"];

    private static string Setting(string name) => Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException("Run through devops test abi --native.");

    public async Task<string> Run(string directory, string command, params string[] arguments)
    {
        var start = new ProcessStartInfo(command)
        {
            WorkingDirectory = directory, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancellation);
        timeout.CancelAfter(command == "dotnet" ? TimeSpan.FromMinutes(15) : TimeSpan.FromMinutes(5));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        var log = await stdout + await stderr;
        lock (s_log) File.AppendAllText(Path.Combine(Output, "qualification.log"),
            command + " " + string.Join(" ", arguments) + Environment.NewLine + log);
        Assert.True(process.ExitCode == 0, $"{command} exited with {process.ExitCode}\n{log}");
        return log;
    }

    /// <summary>Publishes a project and checks the result against its header and committed lock.</summary>
    /// <returns>The path of the native library. Its header is beside it, named after the assembly.</returns>
    public async Task<string> Publish(string project, string assembly, string name)
    {
        string library = await PublishLibrary(project, assembly, name, []);
        string directory = Path.GetDirectoryName(library)!;
        string managed = Managed(project, assembly);
        await Tool("verify", managed, library, Path.Combine(directory, assembly + ".h"), Path.Combine(Root, project, "native-abi.lock"), "--json");
        await Tool("report", managed, "--json");
        string candidate = Path.Combine(directory, "review.tsv");
        string baseline = Path.Combine(directory, "reviewed.tsv");
        await Tool("review", managed, candidate, "-");
        await Tool("accept-review", candidate, baseline);
        await Tool("review", managed, candidate, baseline, "--strict", "--json");
        if (OperatingSystem.IsLinux())
            Assert.Contains("NODELETE", await Run(Root, "readelf", "-d", library));
        return library;
    }

    /// <summary>Publishes the committed lock or a frozen selection of operations.</summary>
    /// <returns>The path of the native library.</returns>
    public async Task<string> PublishLibrary(string project, string assembly, string name, string[] selection)
    {
        // Both fixtures use the same package.
        Task<string> pack;
        lock (s_packing)
            pack = s_pack ??= Run(Root, "dotnet", ["pack", "src/native/Rowles.NativeABI", .. Settings, "-o", Path.Combine(Root, "artifacts/native")]);
        await pack;
        string source = Path.Combine(Root, project);
        string directory = Path.Combine(Output, name);
        string fallback = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        string[] settings = [source, .. Settings, "-f", _framework, "-r", _rid,
            "-p:UseNativePackage=true", "-p:IlcSingleThreaded=true",
            "-p:RestorePackagesPath=" + _packages, "-p:RestoreFallbackFolders=" + fallback,
            "-p:RestoreConfigFile=" + Path.Combine(Root, "src/native/Rowles.LeanCorpus.Native/NuGet.local.config")];
        string? contract = null;
        string[] options = ["-p:NativeABIRequireLock=true"];
        if (selection.Length > 0)
        {
            await Run(Root, "dotnet", ["build", .. settings]);
            contract = Path.Combine(Output, name + ".lock");
            await Tool(["select", Managed(project, assembly), contract, "0.2.0", .. selection]);
            options = ["-p:NativeABIMode=Frozen", "-p:NativeABIContractPath=" + contract, "-p:NativeABIExpectedVersion=0.2.0"];
        }
        await Run(Root, "dotnet", ["publish", .. settings, .. options, "-o", directory]);
        string extension = OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() ? ".dylib" : ".so";
        await Tool("header", Managed(project, assembly), Path.Combine(directory, assembly + ".h"));
        string binary = Directory.GetFiles(directory, "*" + assembly + extension).Single();
        if (contract != null)
        {
            var header = Path.Combine(directory, assembly + ".h");
            await Tool("report", Managed(project, assembly), "--json");
            await Tool("verify", Managed(project, assembly), binary, header, contract, "--json");
        }
        return binary;
    }

    /// <summary>Compiles a client beside the library, with warnings as errors.</summary>
    /// <returns>The path of the program.</returns>
    public async Task<string> Compile(string library, string source, bool cpp)
    {
        string directory = Path.GetDirectoryName(library)!;
        string client = Path.GetFileNameWithoutExtension(source) + (cpp ? "-cpp" : "-c");
        if (OperatingSystem.IsWindows())
        {
            // Both languages can compile at the same time, so each has its own object file.
            string compiled = client + ".obj";
            client += ".exe";
            await Run(directory, "cl", "/nologo", "/W4", "/WX", "/I.", cpp ? "/std:c++17" : "/std:c11",
                (cpp ? "/Tp" : "/Tc") + source, Path.ChangeExtension(library, ".lib"), "/Fo" + compiled, "/Fe:" + client);
        }
        else
        {
            bool mac = OperatingSystem.IsMacOS();
            await Run(directory, cpp ? "c++" : "cc", cpp ? "-std=c++17" : "-std=c11",
                "-Wall", "-Wextra", "-Werror", "-pedantic", "-I.", "-x", cpp ? "c++" : "c", source,
                "-x", "none", "-L.", mac ? library : "-l:" + Path.GetFileName(library),
                mac ? "-Wl,-rpath,@loader_path" : "-Wl,-rpath,$ORIGIN", "-o", client);
        }
        return Path.Combine(directory, client);
    }

    private string Managed(string project, string assembly) => Path.Combine(Root, "artifacts/bin", Path.GetFileName(project),
        $"{_configuration.ToLowerInvariant()}_{_framework}_{_rid}", assembly + ".dll");

    public Task<string> Tool(params string[] arguments) => Run(Root, "dotnet",
        [Path.Combine(_packages, "rowles.nativeabi", "0.1.0", "tools", _framework, "Rowles.NativeABI.Tool.dll"), .. arguments]);
}
