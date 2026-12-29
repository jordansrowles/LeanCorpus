using System.Text.Json;
using Rowles.LeanCorpus.DevOps.Benchmarks;

namespace Rowles.LeanCorpus.DevOps.Tests.Benchmarks;

public sealed class EnvironmentEvidenceTests : IDisposable
{
    private readonly string _directory = RepositoryTemporaryStorage.NewPath("devops-tests", "environment evidence ");

    public EnvironmentEvidenceTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void An_explicit_instance_identifier_wins()
    {
        var probe = new FakeProbe { Variables = { [EnvironmentEvidence.InstanceOverrideVariable] = " runner-42 " }, BootId = "boot-a" };

        Assert.Equal(("runner-42", "override"), EnvironmentEvidence.ResolveInstanceId(probe));
    }

    [Fact]
    public void A_linux_allocation_is_identified_by_its_boot_without_exposing_it()
    {
        var first = EnvironmentEvidence.ResolveInstanceId(new FakeProbe { MachineId = "machine", BootId = "boot-a" });
        var again = EnvironmentEvidence.ResolveInstanceId(new FakeProbe { MachineId = "machine", BootId = "boot-a" });
        var rebooted = EnvironmentEvidence.ResolveInstanceId(new FakeProbe { MachineId = "machine", BootId = "boot-b" });

        Assert.Equal("linux-boot", first.Source);
        Assert.Equal(first, again);
        Assert.NotEqual(first.Id, rebooted.Id);
        Assert.DoesNotContain("boot-a", first.Id, StringComparison.Ordinal);
        Assert.Equal(32, first.Id.Length);
    }

    [Fact]
    public void Without_a_boot_identifier_the_instance_is_per_launch()
    {
        var first = EnvironmentEvidence.ResolveInstanceId(new FakeProbe());
        var second = EnvironmentEvidence.ResolveInstanceId(new FakeProbe());

        Assert.Equal("launch", first.Source);
        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public void Undeterminable_values_are_recorded_as_unknown()
    {
        var evidence = EnvironmentEvidence.Capture(Guid.NewGuid(), null, null, null, null, null, _directory, new FakeProbe());

        Assert.Equal(EnvironmentEvidence.Unknown, evidence.Source.Commit);
        Assert.Equal(EnvironmentEvidence.Unknown, evidence.Source.WorkingTree);
        Assert.Equal(EnvironmentEvidence.Unknown, evidence.Runtime.SdkVersion);
        Assert.Equal(EnvironmentEvidence.Unknown, evidence.Runtime.TargetFramework);
        Assert.Equal(new EnvironmentStorage(EnvironmentEvidence.Unknown, Path.GetPathRoot(Path.GetFullPath(_directory))!, EnvironmentEvidence.Unknown, EnvironmentEvidence.Unknown), evidence.Storage);
        Assert.Equal(EnvironmentEvidence.Unknown, evidence.Virtualisation.Classification);
        Assert.Equal(new EnvironmentRunner("local", EnvironmentEvidence.Unknown, EnvironmentEvidence.Unknown, EnvironmentEvidence.Unknown), evidence.Runner);
        Assert.Equal(EnvironmentEvidence.CurrentSchemaVersion, evidence.SchemaVersion);
    }

    [Fact]
    public void Captures_storage_virtualisation_and_runner_from_the_host()
    {
        var probe = new FakeProbe
        {
            BootId = "boot",
            CpuFlags = ["fpu", "hypervisor"],
            SysVendor = "QEMU",
            ProductName = "Standard PC (Q35 + ICH9, 2009)",
            Drive = new EnvironmentDrive("ext4", "/", 100, 40),
            Variables = { ["GITHUB_ACTIONS"] = "true", ["ImageOS"] = "ubuntu24", ["ImageVersion"] = "20261124.1" },
        };

        var evidence = EnvironmentEvidence.Capture(Guid.NewGuid(), "abc123", "vnext", false, "11.0.100", "net11.0", _directory, probe);

        Assert.Equal(new EnvironmentStorage("ext4", "/", "100", "40"), evidence.Storage);
        Assert.Equal("virtual", evidence.Virtualisation.Classification);
        Assert.Equal("kvm", evidence.Virtualisation.Hypervisor);
        Assert.Equal(new EnvironmentRunner("github-actions", EnvironmentEvidence.Unknown, "ubuntu24", "20261124.1"), evidence.Runner);
        Assert.Equal(new EnvironmentSource("abc123", "vnext", "clean"), evidence.Source);
        Assert.Equal("11.0.100", evidence.Runtime.SdkVersion);
        Assert.Equal("net11.0", evidence.Runtime.TargetFramework);
    }

    [Fact]
    public void A_cpu_without_the_hypervisor_flag_is_bare_metal()
    {
        var evidence = EnvironmentEvidence.Capture(Guid.NewGuid(), null, null, null, null, null, _directory,
            new FakeProbe { CpuFlags = ["fpu", "sse2"] });

        Assert.Equal("bare-metal", evidence.Virtualisation.Classification);
    }

    [Fact]
    public async Task Written_evidence_validates_and_damaged_evidence_does_not()
    {
        var evidence = EnvironmentEvidence.Capture(Guid.NewGuid(), "abc", "main", true, "11.0.100", "net10.0", _directory, new FakeProbe { BootId = "b" });
        await evidence.WriteAsync(_directory, TestContext.Current.CancellationToken);
        string path = Path.Combine(_directory, EnvironmentEvidence.FileName);

        Assert.Null(EnvironmentEvidence.Validate(path));
        using (var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)))
        {
            Assert.Equal("dirty", document.RootElement.GetProperty("source").GetProperty("workingTree").GetString());
            Assert.Equal("linux-boot", document.RootElement.GetProperty("environmentInstanceSource").GetString());
        }

        await File.WriteAllTextAsync(path, """{"schemaVersion":1,"environmentInstanceId":"x","environmentInstanceSource":"override","launchId":"y"}""", TestContext.Current.CancellationToken);
        Assert.Contains("'source'", EnvironmentEvidence.Validate(path), StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, """{"schemaVersion":2}""", TestContext.Current.CancellationToken);
        Assert.Contains("schema version 1", EnvironmentEvidence.Validate(path), StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, "not json", TestContext.Current.CancellationToken);
        Assert.Contains("could not be read", EnvironmentEvidence.Validate(path), StringComparison.Ordinal);
        // Every section and every ID on its own.
        await evidence.WriteAsync(_directory, TestContext.Current.CancellationToken);
        string whole = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        foreach (string name in new[]
                 {
                     "source", "runtime", "operatingSystem", "hardware", "storage", "virtualisation", "runner",
                     "environmentInstanceId", "environmentInstanceSource", "launchId"
                 })
        {
            var damaged = System.Text.Json.Nodes.JsonNode.Parse(whole)!.AsObject();
            damaged[name] = "";
            await File.WriteAllTextAsync(path, damaged.ToJsonString(), TestContext.Current.CancellationToken);
            Assert.Contains($"'{name}'", EnvironmentEvidence.Validate(path), StringComparison.Ordinal);
            damaged.Remove(name);
            await File.WriteAllTextAsync(path, damaged.ToJsonString(), TestContext.Current.CancellationToken);
            Assert.Contains($"'{name}'", EnvironmentEvidence.Validate(path), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Microsoft Corporation", "Virtual Machine", "hyper-v")]
    [InlineData("VMware, Inc.", "VMware7,1", "vmware")]
    [InlineData("Amazon EC2", "m6i.large", "aws-nitro")]
    [InlineData("Google", "Google Compute Engine", "gce")]
    [InlineData("innotek GmbH", "VirtualBox", "virtualbox")]
    [InlineData("QEMU", "Standard PC (Q35 + ICH9, 2009)", "kvm")]
    [InlineData("Red Hat", "KVM", "kvm")]
    [InlineData("Microsoft Corporation", "Surface Laptop", "unknown")]
    [InlineData("Dell Inc.", "PowerEdge R650", "unknown")]
    public void Classifies_hypervisors_from_firmware_strings(string vendor, string product, string expected)
        => Assert.Equal(expected, EnvironmentEvidence.ClassifyHypervisor(vendor, product));

    private sealed class FakeProbe : IEnvironmentProbe
    {
        public Dictionary<string, string> Variables { get; } = new(StringComparer.Ordinal);
        public string? BootId { get; init; }
        public string? MachineId { get; init; }
        public string? SysVendor { get; init; }
        public string? ProductName { get; init; }
        public HashSet<string>? CpuFlags { get; init; }
        public EnvironmentDrive? Drive { get; init; }

        public string? GetEnvironmentVariable(string name) => Variables.GetValueOrDefault(name);

        public string? ReadFirstLine(string path) => path switch
        {
            "/proc/sys/kernel/random/boot_id" => BootId,
            "/etc/machine-id" => MachineId,
            "/sys/class/dmi/id/sys_vendor" => SysVendor,
            "/sys/class/dmi/id/product_name" => ProductName,
            _ => null,
        };

        public IReadOnlySet<string>? ReadCpuFlags() => CpuFlags;

        public EnvironmentDrive? GetDrive(string path) => Drive;
    }
}
