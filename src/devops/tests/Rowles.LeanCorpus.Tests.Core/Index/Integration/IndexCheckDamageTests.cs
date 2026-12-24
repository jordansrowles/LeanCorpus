namespace Rowles.LeanCorpus.Tests.Core.Index.Integration;

/// <summary>Tests that the index check reports wrongly written files, which checksums cannot find.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexCheckDamageTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    // What reports each kind of file, and the option that checks only that kind.
    private static readonly (string Suffix, string Code, Action<IndexCheckOptions> Verify)[] Kinds =
    [
        (".dvn", IndexCheckIssueCodes.DocValuesReadFailure, static options => options.VerifyDocValues = true),
        (".dvnl", IndexCheckIssueCodes.DocValuesReadFailure, static options => options.VerifyDocValues = true),
        (".dvs", IndexCheckIssueCodes.DocValuesReadFailure, static options => options.VerifyDocValues = true),
        (".dss", IndexCheckIssueCodes.DocValuesReadFailure, static options => options.VerifyDocValues = true),
        (".dsn", IndexCheckIssueCodes.DocValuesReadFailure, static options => options.VerifyDocValues = true),
        (".dsnl", IndexCheckIssueCodes.DocValuesReadFailure, static options => options.VerifyDocValues = true),
        (".dvb", IndexCheckIssueCodes.DocValuesReadFailure, static options => options.VerifyDocValues = true),
        (".fdt", IndexCheckIssueCodes.StoredFieldsReadFailure, static options => options.VerifyStoredFields = true),
        (".pos", IndexCheckIssueCodes.PostingsReadFailure, static options => options.VerifyPostings = true),
        ("_v_vector.vec", IndexCheckIssueCodes.VectorReadFailure, static options => options.VerifyVectors = true),
        ("_v_vector.vgr", IndexCheckIssueCodes.VectorGraphReadFailure, static options => options.VerifyHnsw = true),
        // Term vectors have no option of their own: only a deep check reads them.
        (".tvd", IndexCheckIssueCodes.TermVectorsReadFailure, static options => options.Deep = true),
        (".tvx", IndexCheckIssueCodes.TermVectorsReadFailure, static options => options.Deep = true),
    ];

    [Theory(DisplayName = "Index check: A file cut short under a valid checksum is reported by the check that reads it")]
    [InlineData(false)]
    [InlineData(true)]
    public void ShortenedFile_IsReportedByItsOwnCheck(bool compound)
    {
        string template = Path.Combine(fixture.Path, $"kinds-{compound}");
        Build(template);
        foreach (var (suffix, code, verify) in Kinds)
        {
            string path = Damage(template, "seg_0" + suffix, compound);
            var options = new IndexCheckOptions();
            verify(options);
            foreach (var chosen in new[] { options, new IndexCheckOptions { Deep = true } })
            {
                var issues = Check(path, chosen).Where(issue => issue.Code == code).ToList();
                // Loose stored fields are read twice: for the block layout, then for the documents.
                Assert.Equal(suffix == ".fdt" && !compound ? 2 : 1, issues.Count);
                var issue = issues[^1];
                Assert.Equal((IndexCheckSeverity.Error, "seg_0", false), (issue.Severity, issue.SegmentId, issue.IsRepairable));
                string expected = suffix == ".tvx" ? "seg_0.tvd" : "seg_0" + suffix;
                Assert.Equal(compound && suffix is not (".pos" or ".tvd" or ".tvx") ? "seg_0.cfs" : expected, issue.FileName);
            }

            foreach (var other in Kinds.Where(kind => kind.Code != code && kind.Suffix is not (".tvd" or ".tvx")))
            {
                var unrelated = new IndexCheckOptions();
                other.Verify(unrelated);
                Assert.DoesNotContain(Check(path, unrelated), issue => issue.Code == code && (suffix != ".fdt" || compound));
            }
        }
    }

    [Theory(DisplayName = "Index check: Every other file cut short is reported, except the kinds listed here")]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryShortenedFile_IsReportedUnlessKnown(bool compound)
    {
        string template = Path.Combine(fixture.Path, $"every-{compound}");
        Build(template);
        using (var directory = new MMapDirectory(template))
            Assert.Empty(IndexValidator.Check(directory, new IndexCheckOptions { Deep = true }).DetailedIssues.Where(static issue => issue.Severity == IndexCheckSeverity.Error));

        string[] files = [.. Directory.GetFiles(template, "seg_0*").Select(Path.GetFileName).OfType<string>()
            .Where(static file => Path.GetExtension(file) is not (".seg" or ".json")).Order(StringComparer.Ordinal)];
        Assert.Equal(23, files.Length);
        var unreported = files.Where(file => Check(Damage(template, file, compound), new IndexCheckOptions { Deep = true }).Count == 0);

        // Only their checksums are checked, not what they hold.
        Assert.Equal(["seg_0.bkd", "seg_0.bkdl", "seg_0.dic", "seg_0.nrm", "seg_0.num", "seg_0.numl", "seg_0.pbkd"], unreported);
    }

    private static List<IndexCheckIssue> Check(string path, IndexCheckOptions options)
    {
        using var directory = new MMapDirectory(path);
        return [.. IndexValidator.Check(directory, options).DetailedIssues.Where(static issue => issue.Severity == IndexCheckSeverity.Error)];
    }

    /// <summary>Copies an index with one file's contents cut in half, then packs it if asked.</summary>
    private string Damage(string template, string fileName, bool compound)
    {
        string path = Directory.CreateDirectory(Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"))).FullName;
        foreach (string file in Directory.GetFiles(template))
            File.Copy(file, Path.Combine(path, Path.GetFileName(file)));
        CutInHalf(Path.Combine(path, fileName));
        if (compound)
            Pack(path);
        return path;
    }

    private static void CutInHalf(string path)
    {
        byte[] body; string format; int version; CodecFrameFlags flags;
        using (var input = new IndexInput(path))
        using (var frame = CodecFileReader.Open(input))
        {
            body = input.BorrowSpan((int)(frame.BodyEnd - input.Position)).ToArray();
            (format, version, flags) = (frame.Metadata.FormatId, frame.Metadata.FormatVersion, frame.Metadata.Flags);
        }
        File.Delete(path);
        CodecFileWriter.WriteAtomically(path, format, version, durable: false, output => output.WriteBytes(body.AsSpan(0, body.Length / 2)), flags);
    }

    private static void Pack(string path)
    {
        string metadata = Path.Combine(path, "seg_0.seg");
        var info = SegmentInfo.ReadFrom(metadata);
        Assert.True(SegmentFileSet.Pack(path, "seg_0"));
        info.IsCompoundFile = true;
        info.WriteTo(metadata);
    }

    private static void Build(string path)
    {
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { StoreTermVectors = true, BuildHnswOnFlush = true }))
        {
            for (int id = 0; id < 40; id++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("id", $"{id}", stored: true));
                document.Add(new TextField("body", $"shared word{id % 7} text"));
                document.Add(new NumericField("price", id));
                document.Add(new Int64Field("count", id));
                document.Add(new Int64Field("count", id + 100));
                document.Add(new NumericField("multi", id));
                document.Add(new NumericField("multi", id + 0.5));
                document.Add(new Int64Field("single", id));
                document.Add(new StringField("tags", $"a{id % 3}"));
                document.Add(new StringField("tags", $"b{id % 5}"));
                document.Add(new BinaryField("bytes", new byte[] { (byte)id, 1 }));
                document.Add(new VectorField("vector", new ReadOnlyMemory<float>([id, 1, 2])));
                document.Add(new GeoPointField("place", id, id));
                writer.AddDocument(document);
            }
            writer.DeleteDocuments(new TermQuery("id", "3"));
            writer.Commit();
        }
        OldIndexFormat.RemoveFileRecords(path);
    }
}
