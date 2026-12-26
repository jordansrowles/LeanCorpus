using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Rowles.LeanCorpus.DevOps.Distribution;

namespace Rowles.LeanCorpus.DevOps.Tests.Distribution;

public sealed class ReleaseArchiveBuilderTests
{
    [Theory]
    [InlineData("win-x64")]
    [InlineData("linux-x64")]
    [InlineData("linux-arm64")]
    [InlineData("osx-arm64")]
    public async Task CreatesSingleFileArchiveWithSourceIdentityNoticesAndChecksums(string runtimeIdentifier)
    {
        var windowsTarget = runtimeIdentifier.StartsWith("win-", StringComparison.Ordinal);
        var executableName = windowsTarget ? "devops.exe" : "devops";
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = RepositoryTemporaryStorage.NewPath("devops-tests", "DevOps release archive ");
        var repositoryRoot = Path.Combine(root, "checkout");
        var projectRoot = Path.Combine(repositoryRoot, "src", "devops", "Rowles.LeanCorpus.DevOps");
        var publishDirectory = Path.Combine(root, "publish");
        var outputDirectory = Path.Combine(root, "output");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(Path.Combine(projectRoot, "Licenses"));
        Directory.CreateDirectory(publishDirectory);
        await File.WriteAllTextAsync(Path.Combine(repositoryRoot, "LICENCE"), "project licence", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "RELEASE-ARCHIVE-README.md"), "release prerequisites", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "THIRD-PARTY-NOTICES.md"), "third-party notices", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "Licenses", "libgit2.license.txt"), "native library licence", cancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(publishDirectory, executableName), [1, 2, 3, 4, 5], cancellationToken);

        if (!OperatingSystem.IsWindows())
        {
            // Checkout modes must not make documentation executable in release archives.
            File.SetUnixFileMode(Path.Combine(repositoryRoot, "LICENCE"),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        try
        {
            var result = await new ReleaseArchiveBuilder().BuildAsync(new ReleaseArchiveRequest
            {
                RepositoryRoot = repositoryRoot,
                ProjectRoot = projectRoot,
                PublishDirectory = publishDirectory,
                OutputDirectory = outputDirectory,
                ProductVersion = "1.0.0",
                SourceCommit = "0123456789abcdef0123456789abcdef01234567",
                SourceBranch = "issue-97",
                SourceDirty = false,
                RuntimeIdentifier = runtimeIdentifier,
                SelfContained = false,
                PublishRunId = Guid.Parse("be3f71c5-3183-49a8-a736-b0800e96c4c9")
            }, cancellationToken);

            Assert.True(File.Exists(result.ArchivePath));
            Assert.True(File.Exists(result.ChecksumPath));
            Assert.Contains("devops-1.0.0-", Path.GetFileName(result.ArchivePath), StringComparison.Ordinal);
            using var archive = ZipFile.OpenRead(result.ArchivePath);
            var names = archive.Entries.Select(entry => entry.FullName).ToHashSet(StringComparer.Ordinal);
            Assert.Contains(executableName, names);
            Assert.Contains("LICENCE", names);
            Assert.Contains("README.md", names);
            Assert.Contains("THIRD-PARTY-NOTICES.md", names);
            Assert.Contains("licenses/libgit2.license.txt", names);
            Assert.Contains("distribution-manifest.json", names);
            Assert.Contains("SHA256SUMS", names);
            if (!windowsTarget)
            {
                foreach (var entry in archive.Entries)
                {
                    var expectedMode = entry.FullName == "devops" ? 0x81ED : 0x81A4; // regular 0755 / 0644
                    Assert.Equal(expectedMode, (entry.ExternalAttributes >> 16) & 0xFFFF);
                }
            }

            await using var manifestStream = await archive.GetEntry("distribution-manifest.json")!.OpenAsync(cancellationToken);
            using var manifest = await JsonDocument.ParseAsync(manifestStream, cancellationToken: cancellationToken);
            Assert.Equal("0123456789abcdef0123456789abcdef01234567", manifest.RootElement.GetProperty("sourceCommit").GetString());
            Assert.Equal("1.0.0", manifest.RootElement.GetProperty("productVersion").GetString());
            Assert.Equal(runtimeIdentifier, manifest.RootElement.GetProperty("runtimeIdentifier").GetString());
            Assert.False(manifest.RootElement.GetProperty("selfContained").GetBoolean());
            Assert.Equal("be3f71c5-3183-49a8-a736-b0800e96c4c9", manifest.RootElement.GetProperty("publishRunId").GetString());

            // The archive's own list has the hash of every other file in it.
            using (var reader = new StreamReader(await archive.GetEntry("SHA256SUMS")!.OpenAsync(cancellationToken)))
            {
                var listed = (await reader.ReadToEndAsync(cancellationToken)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(static line => line.TrimEnd('\r').Split("  ", 2)).ToDictionary(static parts => parts[1], static parts => parts[0], StringComparer.Ordinal);
                Assert.Equal(names.Where(static name => name != "SHA256SUMS").Order(StringComparer.Ordinal), listed.Keys.Order(StringComparer.Ordinal));
                foreach (var (name, hash) in listed)
                {
                    await using var content = await archive.GetEntry(name)!.OpenAsync(cancellationToken);
                    Assert.Equal(hash, Convert.ToHexStringLower(await SHA256.HashDataAsync(content, cancellationToken)));
                }
            }

            await using var archiveStream = File.OpenRead(result.ArchivePath);
            var archiveHash = Convert.ToHexString(await SHA256.HashDataAsync(archiveStream, cancellationToken)).ToLowerInvariant();
            Assert.Contains(archiveHash, await File.ReadAllTextAsync(result.ChecksumPath, cancellationToken), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
