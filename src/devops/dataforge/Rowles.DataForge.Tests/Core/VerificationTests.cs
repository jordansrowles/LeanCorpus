using Rowles.DataForge;

namespace Rowles.DataForge.Tests.Core;

public sealed class VerificationTests
{
    [Theory]
    [InlineData("empty", "Empty NDJSON record at line 1.")]
    [InlineData("array", "NDJSON record 0 is not a JSON object.")]
    [InlineData("invalid", "NDJSON record 0 is not one valid JSON object.")]
    [InlineData("cr", "CR bytes are not permitted in canonical NDJSON near record 0.")]
    [InlineData("missing-lf", "Canonical NDJSON must end with LF after its final record.")]
    [InlineData("tampered", "contentSha256 mismatch")]
    [InlineData("truncated", "logicalByteCount mismatch")]
    [InlineData("extra-record", "logicalByteCount mismatch")]
    public void Materialised_file_mutations_are_rejected(string mutation, string expected)
    {
        var directory = RepositoryTemporaryStorage.NewPath("dataforge", "dataforge-verify-");
        try
        {
            _ = DataForgeMaterialiser.Materialise(
                new GoldenProfileTests.GoldenProfile(),
                new DataForgeGenerationOptions(42, 3),
                directory);
            var path = Path.Combine(directory, "records.ndjson");
            var bytes = File.ReadAllBytes(path);
            _ = DataForgeVerifier.VerifyMaterialised(directory);
            switch (mutation)
            {
                case "empty":
                    bytes[0] = (byte)'\n';
                    File.WriteAllBytes(path, bytes);
                    break;
                case "array":
                    "[]\n"u8.CopyTo(bytes);
                    File.WriteAllBytes(path, bytes);
                    break;
                case "invalid":
                    bytes[0] = (byte)'!';
                    File.WriteAllBytes(path, bytes);
                    break;
                case "cr":
                    bytes[0] = (byte)'\r';
                    File.WriteAllBytes(path, bytes);
                    break;
                case "missing-lf":
                    bytes[^1] = (byte)' ';
                    File.WriteAllBytes(path, bytes);
                    break;
                case "tampered":
                    // Swap one letter for another, so the file stays valid JSON of the same length.
                    int letter = bytes.AsSpan().IndexOf("record-"u8);
                    bytes[letter] = (byte)'R';
                    File.WriteAllBytes(path, bytes);
                    break;
                case "truncated":
                    File.WriteAllBytes(path, bytes[..^1]);
                    break;
                case "extra-record":
                    using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None))
                        stream.Write(bytes.AsSpan(0, Array.IndexOf(bytes, (byte)'\n') + 1));
                    break;
            }

            var error = Assert.Throws<InvalidDataException>(() => DataForgeVerifier.VerifyMaterialised(directory));
            Assert.StartsWith(expected, error.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Reproduction_rejects_a_different_profile_identity()
    {
        var directory = RepositoryTemporaryStorage.NewPath("dataforge", "dataforge-profile-");
        try
        {
            _ = DataForgeMaterialiser.Materialise(
                new GoldenProfileTests.GoldenProfile(),
                new DataForgeGenerationOptions(42, 3),
                directory);
            var error = Assert.Throws<InvalidDataException>(() => DataForgeVerifier.Reproduce(directory, new AlternateProfile()));
            Assert.Contains("does not match other v1", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class AlternateProfile : IDataForgeGeneratedProfile<GoldenProfileTests.GoldenRecord>
    {
        public DataForgeProfileDescriptor Descriptor { get; } = new("other", 1, "Generated", 42, 1, "Alternate profile.");

        public IReadOnlyList<DataForgeDependencyVersion> Dependencies { get; } = [];

        public IDataForgeCanonicalRecordWriter<GoldenProfileTests.GoldenRecord> CanonicalRecordWriter => throw new NotSupportedException();

        public IEnumerable<GoldenProfileTests.GoldenRecord> Generate(DataForgeGenerationOptions options) => [];

        public IReadOnlyList<DataForgeSummary> Summarise(DataForgeGenerationOptions options) => [];
    }
}
