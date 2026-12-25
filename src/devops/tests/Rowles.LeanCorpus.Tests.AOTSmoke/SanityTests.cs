using Xunit;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.AOTSmoke;

public class SanityTests
{
    [Fact]
    public void CanonicalCodecFrameRoundTripsUnderAot()
    {
        string path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("aot"), $"lc-aot-codec-{Guid.NewGuid():N}.nrm");
        try
        {
            var catalog = new CodecCatalogBuilder().AddBuiltIns().Build();
            var descriptor = catalog.GetFile("leancorpus.norms.data");
            CodecFileWriter.WriteAtomically(path, descriptor, durable: false, body =>
            {
                body.WriteInt32(42);
                body.WriteByte(7);
            });

            using var input = new IndexInput(path);
            using var frame = CodecFileReader.Open(input, catalog);
            Assert.Equal("leancorpus.norms.data", frame.Metadata.FormatId);
            Assert.Equal(descriptor.CurrentFormatVersion, frame.Metadata.FormatVersion);
            frame.ValidateChecksum();
            Assert.Equal(new byte[] { 42, 0, 0, 0, 7 }, frame.ReadBody());
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
