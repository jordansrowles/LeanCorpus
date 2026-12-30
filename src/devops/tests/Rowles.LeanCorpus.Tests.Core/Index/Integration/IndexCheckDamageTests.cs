namespace Rowles.LeanCorpus.Tests.Core.Index.Integration;

/// <summary>Tests that the index check reports wrongly written files, which checksums cannot find.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexCheckDamageTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int Documents = 40;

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
        // These have no option of their own: only a deep check reads them.
        (".nrm", IndexCheckIssueCodes.NormsReadFailure, static options => options.Deep = true),
        (".num", IndexCheckIssueCodes.NumericIndexReadFailure, static options => options.Deep = true),
        (".numl", IndexCheckIssueCodes.NumericIndexReadFailure, static options => options.Deep = true),
        (".bkd", IndexCheckIssueCodes.NumericIndexReadFailure, static options => options.Deep = true),
        (".bkdl", IndexCheckIssueCodes.NumericIndexReadFailure, static options => options.Deep = true),
        (".pbkd", IndexCheckIssueCodes.SpatialIndexReadFailure, static options => options.Deep = true),
        (".dvg", IndexCheckIssueCodes.SpatialIndexReadFailure, static options => options.Deep = true),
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

            foreach (var other in Kinds.Where(kind => kind.Code != code && !IsDeepOnly(kind.Verify)))
            {
                var unrelated = new IndexCheckOptions();
                other.Verify(unrelated);
                Assert.DoesNotContain(Check(path, unrelated), issue => issue.Code == code && (suffix != ".fdt" || compound));
            }
        }
    }

    [Theory(DisplayName = "Index check: Parent marks for another number of documents, or cut short, are reported")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ParentMarks_AreChecked(bool compound, bool cutShort)
    {
        string path = Path.Combine(fixture.Path, $"parents-{compound}-{cutShort}");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            for (int block = 0; block < 50; block++)
                writer.AddDocumentBlock([new LeanDocument(), new LeanDocument()]);
            writer.Commit();
        }
        OldIndexFormat.RemoveFileRecords(path);
        Assert.Empty(Check(path, new IndexCheckOptions { Deep = true }));

        string marks = Path.Combine(path, "seg_0.pbs");
        // The right number of words, for a segment with one document fewer.
        new ParentBitSet(99).WriteTo(marks);
        if (cutShort)
        {
            // As versions before 3.0 wrote it, without a checksum.
            using var bytes = new BinaryWriter(File.Create(marks));
            bytes.Write(100);
            bytes.Write(2);
            bytes.Write(0L);
        }
        if (compound)
        {
            var info = SegmentInfo.ReadFrom(Path.Combine(path, "seg_0.seg"));
            Assert.True(SegmentFileSet.Pack(path, info.SegmentId));
            info.IsCompoundFile = true;
            info.WriteTo(Path.Combine(path, "seg_0.seg"));
        }

        var issue = Assert.Single(Check(path, new IndexCheckOptions { Deep = true }));

        Assert.Equal((IndexCheckIssueCodes.CodecSemanticValidationFailure, IndexCheckSeverity.Error, "seg_0", compound ? "seg_0.cfs" : "seg_0.pbs"),
            (issue.Code, issue.Severity, issue.SegmentId, issue.FileName));
        Assert.Contains(cutShort ? "does not match its declared dimensions" : "99 documents, expected 100", issue.Message);
    }

    [Fact(DisplayName = "Index check: Damage and missing files are reported in every segment")]
    public void EverySegment_IsChecked()
    {
        const int segments = 3;
        string template = Path.Combine(fixture.Path, "segments");
        using (var directory = new MMapDirectory(template))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance }))
        {
            for (int segment = 0; segment < segments; segment++)
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", $"shared word{segment}"));
                writer.AddDocument(document);
                writer.Commit();
            }
        }
        OldIndexFormat.RemoveFileRecords(template);
        Assert.Empty(Check(template, new IndexCheckOptions { Deep = true }));

        for (int segment = 0; segment < segments; segment++)
        {
            string name = $"seg_{segment}";
            string damaged = Damage(template, name + ".pos", compound: false);
            Assert.All(Check(damaged, new IndexCheckOptions { Deep = true }), issue => Assert.Equal(name, issue.SegmentId));
            Assert.NotEmpty(Check(damaged, new IndexCheckOptions { Deep = true }));

            string incomplete = Damage(template, name + ".pos", compound: false);
            File.Delete(Path.Combine(incomplete, name + ".pos"));
            Assert.Equal((name, name + ".pos"), Assert.Single(Check(incomplete, new IndexCheckOptions()).Select(static issue => (issue.SegmentId, issue.FileName))));
        }
    }

    [Fact(DisplayName = "Index check: A missing or damaged HNSW file of an older index is reported")]
    public void OlderGraph_IsChecked()
    {
        string template = Path.Combine(fixture.Path, "hnsw");
        using (var directory = new MMapDirectory(template))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { BuildHnswOnFlush = false }))
        {
            for (int i = 1; i <= 3; i++)
            {
                var document = new LeanDocument();
                document.Add(new VectorField("vector", new ReadOnlyMemory<float>([i, 1, 2])));
                writer.AddDocument(document);
            }
            writer.Commit();
        }
        Fixtures.HistoricalHnswGraphFixtures.AttachToFloat32Index(template)[0].WriteTo(Path.Combine(template, "seg_0.seg"));
        string graph = Path.GetFileName(Assert.Single(Directory.GetFiles(template, "*.hnsw")));
        Assert.Empty(Check(template, new IndexCheckOptions { Deep = true }));

        // The dimension and the normalised flag stay as they were, so the quick check finds nothing wrong.
        string damaged = Damage(template, graph, compound: false, static body => [.. body[..5], .. Enumerable.Repeat((byte)0xFF, body.Length - 5)]);
        Assert.Empty(Check(damaged, new IndexCheckOptions()));
        foreach (var options in new[] { new IndexCheckOptions { VerifyHnsw = true }, new IndexCheckOptions { Deep = true } })
            Assert.Equal((IndexCheckIssueCodes.HnswReadFailure, graph), Assert.Single(Check(damaged, options).Select(static issue => (issue.Code, issue.FileName))));

        File.Delete(Path.Combine(damaged, graph));
        Assert.Equal(
            [(IndexCheckIssueCodes.RequiredFileMissing, graph), (IndexCheckIssueCodes.HnswFileMissing, graph)],
            Check(damaged, new IndexCheckOptions()).Select(static issue => (issue.Code, issue.FileName)));
    }

    [Theory(DisplayName = "Index check: Every file cut short under a valid checksum is reported")]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryShortenedFile_IsReported(bool compound)
    {
        string template = Path.Combine(fixture.Path, $"every-{compound}");
        Build(template);
        using (var directory = new MMapDirectory(template))
            Assert.Empty(IndexValidator.Check(directory, new IndexCheckOptions { Deep = true }).DetailedIssues.Where(static issue => issue.Severity == IndexCheckSeverity.Error));

        string[] files = [.. Directory.GetFiles(template, "seg_0*").Select(Path.GetFileName).OfType<string>()
            .Where(static file => Path.GetExtension(file) is not (".seg" or ".json")).Order(StringComparer.Ordinal)];
        Assert.Equal(24, files.Length);
        var unreported = files.Where(file => Check(Damage(template, file, compound), new IndexCheckOptions { Deep = true }).Count == 0);

        Assert.Empty(unreported);
    }

    [Theory(DisplayName = "Index check: Random contents under a valid checksum never break the check")]
    [InlineData(false)]
    [InlineData(true)]
    public void RandomContents_NeverBreakTheCheck(bool compound)
    {
        const int changesPerFile = 12;
        string template = Path.Combine(fixture.Path, $"random-{compound}");
        Build(template);
        string[] files = [.. Directory.GetFiles(template, "seg_0*").Select(Path.GetFileName).OfType<string>()
            .Where(static file => Path.GetExtension(file) is not (".seg" or ".json")).Order(StringComparer.Ordinal)];

        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Parallel.For(0, files.Length * changesPerFile, new ParallelOptions { MaxDegreeOfParallelism = 4 }, test =>
        {
            string file = files[test / changesPerFile];
            var random = new Random(test); // NOSONAR: S2245, a seeded generator makes a failure repeatable; nothing here is security-sensitive.
            string path = Damage(template, file, compound, body =>
            {
                // Values that make lengths, counts and addresses too large, negative or slightly wrong.
                byte[] interesting = [0, 1, 0x7F, 0x80, 0xFF, (byte)random.Next(256)];
                int start = random.Next(body.Length);
                for (int i = start; i < Math.Min(body.Length, start + random.Next(1, 5)); i++)
                    body[i] = interesting[random.Next(interesting.Length)];
                return body;
            });

            var check = Task.Run(() => Check(path, new IndexCheckOptions { Deep = true }));
            try
            {
                if (!check.Wait(TimeSpan.FromSeconds(20)))
                    failures.Enqueue($"{file} seed {test}: did not finish");
            }
            catch (AggregateException exception)
            {
                failures.Enqueue($"{file} seed {test}: {exception.InnerException!.GetType().Name}: {exception.InnerException.Message}{exception.InnerException.StackTrace!.Split('\n')[0]}");
            }
        });
        Assert.True(failures.IsEmpty, $"{failures.Count} failures:{Environment.NewLine}{string.Join(Environment.NewLine, failures.Order())}");
    }

    [Theory(DisplayName = "Index check: A readable file that belongs to a larger segment is reported")]
    [InlineData(".nrm", IndexCheckIssueCodes.NormsReadFailure)]
    [InlineData(".num", IndexCheckIssueCodes.NumericIndexReadFailure)]
    [InlineData(".numl", IndexCheckIssueCodes.NumericIndexReadFailure)]
    [InlineData(".bkd", IndexCheckIssueCodes.NumericIndexReadFailure)]
    [InlineData(".bkdl", IndexCheckIssueCodes.NumericIndexReadFailure)]
    [InlineData(".pbkd", IndexCheckIssueCodes.SpatialIndexReadFailure)]
    [InlineData(".dvg", IndexCheckIssueCodes.SpatialIndexReadFailure)]
    public void FileOfALargerSegment_IsReported(string extension, string code)
    {
        string path = Path.Combine(fixture.Path, "smaller" + extension);
        string larger = Path.Combine(fixture.Path, "larger" + extension);
        Build(path);
        Build(larger, Documents + 1);
        File.Copy(Path.Combine(larger, "seg_0" + extension), Path.Combine(path, "seg_0" + extension), overwrite: true);

        Assert.Equal(code, Assert.Single(Check(path, new IndexCheckOptions { Deep = true })).Code);
    }

    [Theory(DisplayName = "Index check: Numeric values out of order are reported")]
    [InlineData(".bkd")]
    [InlineData(".bkdl")]
    public void ValuesOutOfOrder_AreReported(string extension)
    {
        string template = Path.Combine(fixture.Path, "order" + extension);
        Build(template);
        string path = Damage(template, "seg_0" + extension, compound: false, static body =>
        {
            // Swap the last two entries: an 8-byte value and a 4-byte document number each.
            byte[] last = body[^12..];
            body.AsSpan(body.Length - 24, 12).CopyTo(body.AsSpan(body.Length - 12));
            last.CopyTo(body, body.Length - 24);
            return body;
        });

        var issue = Assert.Single(Check(path, new IndexCheckOptions { Deep = true }));
        Assert.Equal((IndexCheckIssueCodes.NumericIndexReadFailure, "seg_0" + extension), (issue.Code, issue.FileName));
        Assert.Contains("out of order", issue.Message, StringComparison.Ordinal);
    }

    [Theory(DisplayName = "Index check: A wrong dividing value of a number tree is reported")]
    [InlineData(".bkd", -1d)]
    [InlineData(".bkd", 1e6)]
    [InlineData(".bkdl", -1d)]
    [InlineData(".bkdl", 1e6)]
    public void WrongDividingValue_IsReported(string extension, double wrong)
    {
        const int documents = 2_000; // More than one leaf holds.
        string template = Path.Combine(fixture.Path, $"divide{extension}{wrong}");
        using (var directory = new MMapDirectory(template))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            for (int id = 0; id < documents; id++)
            {
                var document = new LeanDocument();
                document.Add(extension == ".bkd" ? new NumericField("price", id) : new Int64Field("price", id));
                writer.AddDocument(document);
            }
            writer.Commit();
        }
        OldIndexFormat.RemoveFileRecords(template);
        Assert.Empty(Check(template, new IndexCheckOptions { Deep = true }));

        string path = Damage(template, "seg_0" + extension, compound: false, body =>
        {
            // The root of the only field: its marker, then the middle value.
            long middle = extension == ".bkd" ? BitConverter.DoubleToInt64Bits(documents / 2) : documents / 2;
            int at = body.AsSpan().IndexOf((byte[])[0, .. BitConverter.GetBytes(middle)]) + 1;
            Assert.True(at > 0);
            BitConverter.GetBytes(extension == ".bkd" ? BitConverter.DoubleToInt64Bits(wrong) : (long)wrong).CopyTo(body, at);
            return body;
        });

        var issue = Assert.Single(Check(path, new IndexCheckOptions { Deep = true }));
        Assert.Equal((IndexCheckIssueCodes.NumericIndexReadFailure, "seg_0" + extension), (issue.Code, issue.FileName));
    }

    [Fact(DisplayName = "Index check: A centre that the check accepts as rounding does not fail a search at a pole")]
    public void CentreJustPastThePole_CanBeSearched()
    {
        string template = Path.Combine(fixture.Path, "pole");
        using (var directory = new MMapDirectory(template))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", "1"));
            document.Add(new LatLonShapeField("area", new GeoPoint(90, 0)));
            writer.AddDocument(document);
            writer.Commit();
        }
        OldIndexFormat.RemoveFileRecords(template);
        int changed = 0;
        string path = Damage(template, "seg_0.dvg", compound: false, body =>
        {
            // The sum of the latitudes: every double that is nearly ninety.
            for (int at = 0; at <= body.Length - sizeof(double); at++)
            {
                if (BitConverter.ToDouble(body, at) is not (> 89.999999 and < 90.000001))
                    continue;
                BitConverter.GetBytes(90.0000001).CopyTo(body, at);
                changed++;
            }
            return body;
        });
        Assert.InRange(changed, 1, 4);

        Assert.Empty(Check(path, new IndexCheckOptions { Deep = true }));
        using var damaged = new MMapDirectory(path);
        using var searcher = new IndexSearcher(damaged);
        var (_, results) = searcher.SearchWithAggregations(new MatchAllDocsQuery(), 1, [new GeoCentroidAggregationRequest("centre", "area")], TestContext.Current.CancellationToken);
        Assert.Equal(90, Assert.IsType<GeoCentroidAggregationResult>(Assert.Single(results)).Centroid!.Value.Latitude);
    }

    [Fact(DisplayName = "Index check: A norms file that counts fewer fields than it holds is reported")]
    public void MissingNormsField_IsReported()
    {
        string template = Path.Combine(fixture.Path, "norms-count");
        Build(template);
        string path = Damage(template, "seg_0.nrm", compound: false, static body =>
        {
            Assert.InRange(body[0], 1, 0x7F); // The number of fields, in seven-bit groups.
            body[0]--;
            return body;
        });

        var issue = Assert.Single(Check(path, new IndexCheckOptions { Deep = true }));
        Assert.Equal((IndexCheckIssueCodes.NormsReadFailure, "seg_0.nrm"), (issue.Code, issue.FileName));
    }

    [Fact(DisplayName = "Index check: A term dictionary that counts no terms but holds some is reported")]
    public void DictionaryCountingNoTerms_IsReported()
    {
        string template = Path.Combine(fixture.Path, "terms-none");
        Build(template);
        string path = Damage(template, "seg_0.dic", compound: false, static body =>
        {
            int count = 4;
            while (body[count++] >= 0x80) { }
            Assert.InRange(body[count], 1, 0x7F);
            body[count] = 0;
            return body;
        });

        Assert.Contains(Check(path, new IndexCheckOptions { VerifyPostings = true }), static issue => issue.FileName == "seg_0.dic");
    }

    [Fact(DisplayName = "Index check: A term dictionary with fewer terms than it records is reported")]
    public void MissingTerm_IsReported()
    {
        string template = Path.Combine(fixture.Path, "terms");
        Build(template);
        string path = Damage(template, "seg_0.dic", compound: false, static body =>
        {
            // Marker, root address, then the number of terms, both in seven-bit groups.
            int count = 4;
            while (body[count++] >= 0x80) { }
            Assert.InRange(body[count], 1, 0x7E);
            body[count]++;
            return body;
        });

        var issue = Assert.Single(Check(path, new IndexCheckOptions { VerifyPostings = true }));
        Assert.Equal((IndexCheckIssueCodes.PostingsReadFailure, "seg_0.dic"), (issue.Code, issue.FileName));
    }

    [Fact(DisplayName = "Index check: A stored shape that differs from its record is reported")]
    public void ChangedShape_IsReported()
    {
        string template = Path.Combine(fixture.Path, "shape");
        Build(template);
        string path = Damage(template, "seg_0.dvg", compound: false, static body =>
        {
            body[body.Length / 3] ^= 0x10; // Inside a shape's record, so the file still opens.
            return body;
        });

        var issue = Assert.Single(Check(path, new IndexCheckOptions { Deep = true }));
        Assert.Equal((IndexCheckIssueCodes.SpatialIndexReadFailure, "seg_0.dvg"), (issue.Code, issue.FileName));
        Assert.Empty(Check(path, new IndexCheckOptions { VerifyDocValues = true }));
    }

    private static bool IsDeepOnly(Action<IndexCheckOptions> verify)
    {
        var options = new IndexCheckOptions();
        verify(options);
        return options.Deep;
    }

    private static List<IndexCheckIssue> Check(string path, IndexCheckOptions options)
    {
        using var directory = new MMapDirectory(path);
        return [.. IndexValidator.Check(directory, options).DetailedIssues.Where(static issue => issue.Severity == IndexCheckSeverity.Error)];
    }

    /// <summary>Copies an index with one file's contents cut in half, or changed as given, then packs it if asked.</summary>
    private string Damage(string template, string fileName, bool compound, Func<byte[], byte[]>? change = null)
    {
        string path = Directory.CreateDirectory(Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"))).FullName;
        foreach (string file in Directory.GetFiles(template))
            File.Copy(file, Path.Combine(path, Path.GetFileName(file)));
        Rewrite(Path.Combine(path, fileName), change ?? (static body => body[..(body.Length / 2)]));
        if (compound)
            Pack(path);
        return path;
    }

    private static void Rewrite(string path, Func<byte[], byte[]> change)
    {
        byte[] body; string format; int version; CodecFrameFlags flags;
        using (var input = new IndexInput(path))
        using (var frame = CodecFileReader.Open(input))
        {
            body = input.BorrowSpan((int)(frame.BodyEnd - input.Position)).ToArray();
            (format, version, flags) = (frame.Metadata.FormatId, frame.Metadata.FormatVersion, frame.Metadata.Flags);
        }
        File.Delete(path);
        CodecFileWriter.WriteAtomically(path, format, version, durable: false, output => output.WriteBytes(change(body)), flags);
    }

    private static void Pack(string path)
    {
        string metadata = Path.Combine(path, "seg_0.seg");
        var info = SegmentInfo.ReadFrom(metadata);
        Assert.True(SegmentFileSet.Pack(path, "seg_0"));
        info.IsCompoundFile = true;
        info.WriteTo(metadata);
    }

    private static void Build(string path, int documents = Documents)
    {
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, StoreTermVectors = true, BuildHnswOnFlush = true }))
        {
            for (int id = 0; id < documents; id++)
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
                document.Add(new LatLonShapeField("area", new GeoRectangle(id, id, id + 1, id + 1)));
                writer.AddDocument(document);
            }
            writer.DeleteDocuments(new TermQuery("id", "3"));
            writer.Commit();
        }
        OldIndexFormat.RemoveFileRecords(path);
    }
}
