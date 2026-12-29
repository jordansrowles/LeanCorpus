using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Tests that BlockPostingsWriter correctly writes per-block impact metadata
/// (MaxFreqInBlock, MaxNormInBlock) into skip entries, and that
/// BlockPostingsEnum reads them back faithfully.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class ImpactMetadataTests
{

    /// <summary>
    /// Writes 512 docs (4 full blocks) where each block has a distinct max freq and
    /// max norm. Verifies all 4 skip entries round-trip correctly.
    /// </summary>
    [Fact(DisplayName = "Skip Entries: Hold the highest frequency and norm of each block, wherever they are")]
    public void ImpactMetadata_RoundTrip_MultipleBlocks()
    {
        const int BlockSize = 128;
        // For each block: which document has the highest frequency and the highest norm, and what they are.
        (int FreqAt, int Freq, int NormAt, byte Norm)[] peaks =
            [(0, 50, 127, 10), (127, 100, 0, 80), (64, 200, 3, 180), (5, 70_000, 100, 250), (90, 1, 90, 1)];
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            var docPath = Path.Combine(dir, "multiblock.doc");
            TermPostingMetadata meta;
            using (var docOut = new IndexOutput(docPath))
            {
                using var writer = new BlockPostingsWriter(docOut);
                writer.StartTerm();
                for (int doc = 0; doc < BlockSize * peaks.Length; doc++)
                {
                    var peak = peaks[doc / BlockSize];
                    int inBlock = doc % BlockSize;
                    writer.AddPosting(doc, inBlock == peak.FreqAt ? peak.Freq : 1, inBlock == peak.NormAt ? peak.Norm : (byte)1);
                }

                meta = writer.FinishTerm();
            }

            using var input = new IndexInput(docPath);
            using var postings = BlockPostingsEnum.Create(input, meta.DocStartOffset, meta.SkipOffset, meta.DocFreq);

            // A frequency above 65,535 is recorded as that.
            Assert.Equal(
                peaks.Select(static peak => ((int)Math.Min(peak.Freq, ushort.MaxValue), peak.Norm)),
                postings.SkipEntries.ToArray().Select(static entry => ((int)entry.MaxFreqInBlock, entry.MaxNormInBlock)));
            for (int doc = 0; doc < BlockSize * peaks.Length; doc++)
                Assert.Equal(doc, postings.NextDoc());
            Assert.Equal(BlockPostingsEnum.NoMoreDocs, postings.NextDoc());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
