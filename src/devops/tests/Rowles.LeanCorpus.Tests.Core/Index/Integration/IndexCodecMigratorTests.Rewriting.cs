using System.Text;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Codecs.TermDictionary;

namespace Rowles.LeanCorpus.Tests.Core.Index.Migration;

/// <summary>
/// Files that are decoded and written again. Formats that have only ever had one version are copied instead, so
/// these tests use a catalogue that asks for the rewrite, as the first new version of such a format will.
/// </summary>
public sealed partial class IndexCodecMigratorTests
{
    private const string TermDictionaryId = "leancorpus.term-dictionary.data";
    private const string PointsId = "leancorpus.numeric-structures.bkd";
    private const string Int64PointsId = "leancorpus.numeric-structures.int64-bkd";
    private const string NumericIndexId = "leancorpus.numeric-structures.numeric-index";
    private const string Int64NumericIndexId = "leancorpus.numeric-structures.int64-numeric-index";
    private const string ParentsId = "leancorpus.deletes.parent-bitset";

    #region Every value is kept

    [Theory(DisplayName = "Migrate: Decoding a file and writing it again keeps everything in it")]
    [InlineData(TermDictionaryId, "*.dic")]
    [InlineData(PointsId, "*.bkd")]
    [InlineData(Int64PointsId, "*.bkdl")]
    [InlineData(NumericIndexId, "*.num")]
    [InlineData(Int64NumericIndexId, "*.numl")]
    [InlineData(ParentsId, "*.pbs")]
    public void Migrate_ForcedRewrite_KeepsEveryValue(string formatId, string pattern)
    {
        string path = CreateIndexOfBlocks(Path.Combine(_fixture.Path, "migrate_forced_" + pattern[2..]));
        string content = DescribeFile(GetLatestSegmentFile(path, pattern), pattern);
        string results = DescribeSearches(path);
        MakeOld(path, pattern);
        var options = RewriteOptions(formatId);
        var action = Assert.Single(IndexCodecMigrator.Plan(new MMapDirectory(path), options).Actions);
        Assert.Equal((formatId, IndexCodecMigrationActionKind.Rewrite), (action.FormatId, action.Kind));

        var result = IndexCodecMigrator.Migrate(new MMapDirectory(path), options);

        Assert.True(result.Succeeded, Describe(result));
        string rewritten = GetLatestSegmentFile(path, pattern);
        Assert.Equal(content, DescribeFile(rewritten, pattern));
        using (var input = new IndexInput(rewritten))
        using (var frame = CodecFileReader.Open(input, CodecCatalog.Default))
            Assert.Equal(formatId, frame.Metadata.FormatId);
        Assert.Equal(results, DescribeSearches(path));
        Assert.True(IndexValidator.Check(new MMapDirectory(path), new IndexCheckOptions { Deep = true }).IsHealthy);
    }

    [Fact(DisplayName = "Migrate: Rewriting postings keeps positions and payloads")]
    public void Migrate_RewritePostings_KeepsPayloads()
    {
        string path = Path.Combine(_fixture.Path, "migrate_payloads");
        Directory.CreateDirectory(path);
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DefaultAnalyser = new PayloadAnalyser(), StorePayloads = true }))
        {
            for (int i = 0; i < 300; i++)
            {
                var document = new LeanDocument();
                // A payload on some places only, on none, and one longer than a byte can count.
                document.Add(new TextField("body", $"every|{i} every {(i % 3 == 0 ? "third" : "other")}|{new string('x', i)} plain"));
                writer.AddDocument(document);
            }
            writer.Commit();
        }
        string expected = DescribePositions(path);
        Assert.Contains("every 299: 0=299 1= ", expected);
        WritePostingsOfVersion4(path);
        Assert.Equal(expected, DescribePositions(path));

        var result = IndexCodecMigrator.Migrate(new MMapDirectory(path), new IndexCodecMigrationOptions { DryRun = false });

        Assert.True(result.Succeeded, Describe(result));
        Assert.Equal(IndexCodecMigrationActionKind.Rewrite, Assert.Single(result.ExecutedActions).Kind);
        Assert.Equal(expected, DescribePositions(path));
    }

    [Theory(DisplayName = "Migrate: A segment without text keeps its empty norms file")]
    [InlineData(0)]
    [InlineData(2)]
    public void Migrate_NormsWithoutFields_KeepsTheFile(byte olderVersion)
    {
        string path = Path.Combine(_fixture.Path, "migrate_empty_norms_" + olderVersion);
        Directory.CreateDirectory(path);
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            for (int i = 0; i < 3; i++)
            {
                var document = new LeanDocument();
                document.Add(new NumericField("price", 10 + i));
                writer.AddDocument(document);
            }
            writer.Commit();
        }
        Assert.Empty(NormsReader.Read(Assert.Single(Directory.GetFiles(path, "*.nrm"))).Norms);
        DowngradeVersionByte(path, "*.nrm", olderVersion);

        var result = IndexCodecMigrator.Migrate(new MMapDirectory(path), new IndexCodecMigrationOptions { DryRun = false });

        Assert.True(result.Succeeded, Describe(result));
        Assert.Equal(CodecConstants.NormsVersion, ReadVersionByte(path, "*.nrm"));
        Assert.True(IndexValidator.Check(new MMapDirectory(path), new IndexCheckOptions { Deep = true }).IsHealthy);
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(2, searcher.Search(new RangeQuery("price", 11, 12), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    #endregion

    #region Failures

    [Fact(DisplayName = "Migrate: A file from a newer version is reported, not called a success")]
    public void Migrate_FileFromNewerVersion_IsNotASuccess()
    {
        string path = CreateCurrentVersionIndex("migrate_newer_file");
        OldIndexFormat.RemoveFileRecords(path);
        OldIndexFormat.SetFormatVersion(Assert.Single(Directory.GetFiles(path, "*.fln")), 99);
        var before = ReadAllFiles(path);

        var result = IndexCodecMigrator.Migrate(new MMapDirectory(path), new IndexCodecMigrationOptions { DryRun = false });

        Assert.False(result.Succeeded);
        Assert.Contains(result.Issues, static issue => issue.Code == IndexCheckIssueCodes.UnsupportedFutureCodecVersion);
        Assert.Empty(result.ExecutedActions);
        Assert.Equal(before, ReadAllFiles(path));
    }

    [Theory(DisplayName = "Migrate: A rewrite that fails removes its unfinished file, changes nothing and can be repeated")]
    [InlineData(TermDictionaryId, "*.dic")]
    [InlineData(PointsId, "*.bkd")]
    [InlineData(Int64PointsId, "*.bkdl")]
    [InlineData(NumericIndexId, "*.num")]
    [InlineData(Int64NumericIndexId, "*.numl")]
    [InlineData(ParentsId, "*.pbs")]
    [InlineData(null, "*.pos")]
    [InlineData(null, "*.fdt")]
    [InlineData(null, "*.fdx")]
    [InlineData(null, "*.tvd")]
    [InlineData(null, "*.tvx")]
    [InlineData(null, "*.fln")]
    [InlineData(null, "*.nrm")]
    [InlineData(null, "*.dvn")]
    public void Migrate_FailedRewrite_LeavesNoTemporaryFile(string? forcedFormatId, string pattern)
    {
        string root = Path.Combine(_fixture.Path, $"migrate_failed_{pattern[2..]}");
        string path = CreateIndexOfBlocks(Path.Combine(root, "index"));
        string results = DescribeSearches(path);
        MakeOld(path, pattern);
        var before = ReadAllFiles(path);
        var options = RewriteOptions(forcedFormatId, Path.Combine(root, "staging"));

        using (var failure = new FailingMove(root, pattern[1..]))
        {
            var failed = IndexCodecMigrator.Migrate(new MMapDirectory(path), options);

            Assert.False(failed.Succeeded);
            Assert.Contains(failed.Issues, static issue => issue.Message.Contains(FailingMove.Message, StringComparison.Ordinal));
            // One file that was about to be renamed, and it was deleted again.
            Assert.Equal(1, failure.Count);
            Assert.NotEmpty(failure.DeletedTemporaryFiles);
        }

        Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal(IndexMigrationState.Failed, IndexMigrationRecovery.GetState(path).State);
        var after = ReadAllFiles(path);
        Assert.All(before, file => Assert.Equal(file.Value, after[file.Key]));

        IndexMigrationRecovery.Abandon(path);
        var repeated = IndexCodecMigrator.Migrate(new MMapDirectory(path), RewriteOptions(forcedFormatId, Path.Combine(root, "again")));
        Assert.True(repeated.Succeeded, Describe(repeated));
        Assert.Equal(results, DescribeSearches(path));
    }

    [Theory(DisplayName = "Migrate: A damaged file is reported and nothing is changed")]
    [InlineData(TermDictionaryId, "*.dic")]
    [InlineData(PointsId, "*.bkd")]
    [InlineData(Int64PointsId, "*.bkdl")]
    [InlineData(NumericIndexId, "*.num")]
    [InlineData(Int64NumericIndexId, "*.numl")]
    [InlineData(ParentsId, "*.pbs")]
    public void Migrate_DamagedSource_ChangesNothing(string formatId, string pattern)
    {
        string path = CreateIndexOfBlocks(Path.Combine(_fixture.Path, "migrate_damaged_" + pattern[2..]));
        MakeOld(path, pattern);
        string damaged = Assert.Single(Directory.GetFiles(path, pattern));
        byte[] bytes = File.ReadAllBytes(damaged);
        File.WriteAllBytes(damaged, bytes[..(bytes.Length / 2)]);
        var before = ReadAllFiles(path);

        var options = RewriteOptions(formatId);
        options.ValidateBeforeMigration = true;

        var result = IndexCodecMigrator.Migrate(new MMapDirectory(path), options);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Issues, static issue => issue.Severity == IndexCheckSeverity.Error);
        Assert.Equal(before, ReadAllFiles(path));
    }

    [Fact(DisplayName = "Migrate: A folder without an index has nothing to migrate")]
    public void Migrate_EmptyFolder_Succeeds()
    {
        string path = Path.Combine(_fixture.Path, "migrate_empty_folder");
        Directory.CreateDirectory(path);

        var result = IndexCodecMigrator.Migrate(new MMapDirectory(path), new IndexCodecMigrationOptions { DryRun = false });

        Assert.True(result.Succeeded);
        Assert.Empty(result.ExecutedActions);
    }

    [Fact(DisplayName = "Migrate: Segment files without a commit are not migrated")]
    public void Migrate_WithoutACommit_IsRefused()
    {
        string path = CreateCurrentVersionIndex("migrate_no_commit");
        DowngradeVersionByte(path, "*.fln", 1);
        File.Delete(Assert.Single(IndexFileInspector.FindCommitFiles(path)).FilePath);
        var before = ReadAllFiles(path);

        var result = IndexCodecMigrator.Migrate(new MMapDirectory(path), new IndexCodecMigrationOptions { DryRun = false });

        Assert.False(result.Succeeded);
        Assert.Contains(result.Issues, static issue => issue.Code == IndexCheckIssueCodes.NoCommitFile);
        Assert.Empty(result.ExecutedActions);
        Assert.Equal(before, ReadAllFiles(path));
    }

    [Fact(DisplayName = "Migrate: A migrated index that fails its check is not published")]
    public void Migrate_CheckAfterwardsFails_IsNotPublished()
    {
        string path = CreateCurrentVersionIndex("migrate_check_fails");
        DowngradeVersionByte(path, "*.fln", 1);
        // Damage in a file that the migration only copies.
        string stored = Assert.Single(Directory.GetFiles(path, "*.fdt"));
        byte[] bytes = File.ReadAllBytes(stored);
        bytes[^20] ^= 0xFF;
        File.WriteAllBytes(stored, bytes);
        var before = ReadAllFiles(path);

        var result = IndexCodecMigrator.Migrate(
            new MMapDirectory(path),
            new IndexCodecMigrationOptions { DryRun = false, ValidateBeforeMigration = false, ValidateAfterMigration = true });

        Assert.False(result.Succeeded);
        Assert.False(result.ValidationResult!.IsHealthy);
        Assert.Equal(result.ValidationResult.DetailedIssues, result.Issues);
        Assert.Single(result.ExecutedActions);
        Assert.Equal(IndexMigrationState.Failed, IndexMigrationRecovery.GetState(path).State);
        Assert.Single(IndexFileInspector.FindCommitFiles(path));
        var after = ReadAllFiles(path);
        Assert.All(before, file => Assert.Equal(file.Value, after[file.Key]));
    }

    #endregion

    #region Helpers

    private static string Describe(IndexCodecMigrationResult result)
        => string.Join("; ", result.Issues.Select(static issue => $"{issue.Code}: {issue.Message}"));

    /// <summary>Migration options whose catalogue decodes files of one format, instead of copying their bytes.</summary>
    private static IndexCodecMigrationOptions RewriteOptions(string? formatId, string? stagingDirectory = null)
    {
        var catalog = new CodecCatalogBuilder();
        foreach (var codec in CompressionCodecRegistry.CaptureForCatalog())
            catalog.AddCompressionCodec(codec);
        foreach (var family in CodecCatalog.Default.Families)
        {
            catalog.Add(family.Files.All(file => file.FormatId != formatId)
                ? family
                : new CodecFamilyDescriptor(family.FamilyId, family.DisplayName,
                    [.. family.Files.Select(file => file.FormatId == formatId ? RewritesItsCurrentVersion(file) : file)]));
        }

        return new IndexCodecMigrationOptions
        {
            DryRun = false,
            ValidateBeforeMigration = false,
            StagingDirectory = stagingDirectory,
            Catalog = formatId is null ? CodecCatalog.Default : catalog.Build(),
        };
    }

    private static CodecFileDescriptor RewritesItsCurrentVersion(CodecFileDescriptor file) => new(
        file.FormatId,
        file.FamilyId,
        file.DisplayName,
        file.FileMatcher,
        file.CurrentFormatVersion,
        file.SupportedVersions.Select(static version => new CodecVersionDescriptor(
            version.Version, version.DiagnosticLabel, version.IsReadable, version.IsWritable, version.LegacyFraming,
            migrationBehaviour: CodecMigrationBehaviour.Rewrite)),
        file.AccessKind,
        file.CurrentFraming,
        file.ChecksumPolicy,
        CodecMigrationBehaviour.Rewrite,
        file.TemporaryFileMatchers);

    /// <summary>Changes the files so that they need migrating.</summary>
    private static void MakeOld(string path, string pattern)
    {
        switch (pattern)
        {
            case "*.num" or "*.numl" or "*.pbs":
                RemoveFrame(Assert.Single(Directory.GetFiles(path, pattern)));
                break;
            case "*.fdt" or "*.fdx":
                DowngradeStoredFieldsToV4(path);
                break;
            case "*.tvd" or "*.tvx":
                DowngradeTermVectorsToV2(path);
                break;
            case "*.nrm":
                DowngradeVersionByte(path, pattern, 2);
                break;
            case "*.dvn":
                DowngradeVersionByte(path, pattern, 1);
                break;
            case "*.pos":
                WritePostingsOfVersion4(path);
                break;
            default:
                DowngradeVersionByte(path, pattern, 0);
                break;
        }
    }

    /// <summary>
    /// Writes the postings of the only segment as 4.x did: documents, positions with a count for each document, and
    /// then the record that the dictionary points to.
    /// </summary>
    private static void WritePostingsOfVersion4(string path)
    {
        OldIndexFormat.RemoveFileRecords(path);
        string postingsPath = Assert.Single(Directory.GetFiles(path, "*.pos")), dictionaryPath = Path.ChangeExtension(postingsPath, ".dic");
        var norms = NormsReader.Read(Path.ChangeExtension(postingsPath, ".nrm")).Norms;
        var offsets = new Dictionary<string, long>(StringComparer.Ordinal);
        using (var dictionary = TermDictionaryReader.Open(dictionaryPath))
        using (var input = new IndexInput(postingsPath))
        using (var file = new IndexOutput(postingsPath + ".old"))
        using (var frame = CodecFileWriter.Begin(file, CodecCatalog.Default.GetFile("leancorpus.postings.data")))
        {
            var output = frame.Output;
            using var blocks = new BlockPostingsWriter(output, PostingsFileHeader.V4);
            foreach (var (term, offset) in dictionary.EnumerateAllTerms())
            {
                var options = PostingsTermMetadata.Read(input, offset);
                norms.TryGetValue(term[..term.IndexOf('\0')], out byte[]? lengths);
                var positions = new List<(int Position, byte[] Payload)[]>();
                long start = output.Position;
                blocks.StartTerm();
                using (var postings = PostingsEnum.CreateWithPositions(input, offset))
                {
                    while (postings.MoveNext())
                    {
                        blocks.AddPosting(postings.DocId, postings.Freq, lengths?[postings.DocId] ?? 0);
                        int[] places = postings.GetCurrentPositions().ToArray();
                        var row = new (int, byte[])[places.Length];
                        for (int i = 0; i < row.Length; i++)
                            row[i] = (places[i], postings.GetPayload(i).ToArray());
                        positions.Add(row);
                    }
                }

                var metadata = blocks.FinishTerm();
                foreach (var row in options.HasPositions ? positions : [])
                {
                    output.WriteVarInt(row.Length);
                    int previous = 0;
                    foreach (var (position, payload) in row)
                    {
                        output.WriteVarInt(position - previous);
                        previous = position;
                        if (!options.HasPayloads)
                            continue;
                        output.WriteVarInt(payload.Length);
                        output.WriteBytes(payload);
                    }
                }

                offsets.Add(term, output.Position);
                output.WriteInt64(start);
                output.WriteInt32(metadata.DocFreq);
                output.WriteInt64(metadata.SkipOffset);
                output.WriteBoolean(options.HasFreqs);
                output.WriteBoolean(options.HasPositions);
                output.WriteBoolean(options.HasPayloads);
            }
            frame.Complete();
        }

        File.Move(postingsPath + ".old", postingsPath, overwrite: true);
        Assert.True(PatchCanonicalFormatVersion(postingsPath, PostingsFileHeader.V4));
        TermDictionaryWriter.Write(dictionaryPath, [.. offsets.Keys], offsets);
    }

    /// <summary>One segment of parents with children, where the numbers include the hardest ones to keep.</summary>
    private static string CreateIndexOfBlocks(string path)
    {
        double[] hard = [0, -0.0, double.MinValue, double.MaxValue, double.Epsilon, double.PositiveInfinity, double.NegativeInfinity, 0.1];
        long[] hardIntegers = [0, long.MinValue, long.MaxValue, -1, (1L << 53) + 1];
        var random = new Random(20261230); // NOSONAR: S2245, repeatable test data.
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, StoreTermVectors = true });
        // Enough numbers for trees of several levels.
        for (int block = 0; block < 700; block++)
        {
            var documents = new List<LeanDocument>();
            for (int child = 0; child <= random.Next(4); child++)
            {
                var document = new LeanDocument();
                document.Add(new StringField("colour", child % 2 == 0 ? "red" : "blue"));
                document.Add(new TextField("body", $"review {block % 10} by Żółć 日本 😀 word{block}"));
                if (random.Next(5) > 0)
                {
                    document.Add(new NumericField("price", block < hard.Length ? hard[block] : Math.Round(random.NextDouble() * 100, 1)));
                    document.Add(new Int64Field("count", block < hardIntegers.Length ? hardIntegers[block] : random.Next(50)));
                }
                if (random.Next(5) == 0)
                {
                    document.Add(new NumericField("price", random.Next(100)));
                    document.Add(new Int64Field("count", random.Next(100)));
                }
                documents.Add(document);
            }

            var parent = new LeanDocument();
            parent.Add(new StringField("shop", $"Leeds {block}"));
            parent.Add(new NumericField("rating", block % 5));
            documents.Add(parent);
            writer.AddDocumentBlock(documents);
        }

        writer.Commit();
        return path;
    }

    /// <summary>All that a file holds, read with the reader of its own format.</summary>
    private static string DescribeFile(string filePath, string pattern)
    {
        var text = new StringBuilder();
        switch (pattern)
        {
            case "*.dic":
                using (var reader = TermDictionaryReader.Open(filePath))
                {
                    foreach (var (term, offset) in reader.EnumerateAllTerms())
                        text.Append(term).Append(' ').Append(offset).Append('\n');
                }
                break;
            case "*.bkd":
                using (var reader = BKDReader.Open(filePath))
                {
                    foreach (string field in reader.FieldNames.Order(StringComparer.Ordinal))
                    {
                        var points = new List<(int, long)>();
                        reader.VisitAll(field, (doc, value) => points.Add((doc, BitConverter.DoubleToInt64Bits(value))));
                        text.Append(field).Append(' ').AppendJoin(' ', points.Order()).Append('\n');
                    }
                }
                break;
            case "*.bkdl":
                using (var reader = Int64BKDReader.Open(filePath))
                {
                    foreach (string field in reader.FieldNames.Order(StringComparer.Ordinal))
                    {
                        var points = new List<(int, long)>();
                        reader.VisitAll(field, (doc, value) => points.Add((doc, value)));
                        text.Append(field).Append(' ').AppendJoin(' ', points.Order()).Append('\n');
                    }
                }
                break;
            case "*.num":
                using (var input = new IndexInput(filePath))
                {
                    foreach (var (field, values) in NumericIndexCodec.ReadDouble(input).OrderBy(static field => field.Key, StringComparer.Ordinal))
                        text.Append(field).Append(' ').AppendJoin(' ', values.Order(Comparer<KeyValuePair<int, double>>.Create(static (left, right) => left.Key.CompareTo(right.Key)))
                            .Select(static value => (value.Key, BitConverter.DoubleToInt64Bits(value.Value)))).Append('\n');
                }
                break;
            case "*.numl":
                using (var input = new IndexInput(filePath))
                {
                    foreach (var (field, values) in NumericIndexCodec.ReadInt64(input).OrderBy(static field => field.Key, StringComparer.Ordinal))
                        text.Append(field).Append(' ').AppendJoin(' ', values.OrderBy(static value => value.Key)).Append('\n');
                }
                break;
            default:
                var parents = ParentBitSet.ReadFrom(filePath);
                for (int doc = parents.NextParent(0); doc >= 0; doc = parents.NextParent(doc + 1))
                    text.Append(doc).Append(' ');
                break;
        }

        Assert.True(text.Length > 1000, "The file held too little to compare.");
        return text.ToString();
    }

    private static string DescribeSearches(string path)
    {
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Query[] queries =
        [
            new TermQuery("body", "word123"), new TermQuery("body", "日本"), new PrefixQuery("shop", "Leeds 1"),
            new BlockJoinQuery(new TermQuery("colour", "blue")), new RangeQuery("price", double.MinValue, 50),
            new RangeQuery("price", 0.1, 0.1), new RangeQuery("rating", 2, 3), new Int64RangeQuery("count", long.MinValue, 7),
            new Int64RangeQuery("count", (1L << 53) + 1, long.MaxValue),
        ];
        var text = new StringBuilder();
        foreach (var query in queries)
        {
            var hits = searcher.Search(query, 10_000, TestContext.Current.CancellationToken);
            Assert.NotEmpty(hits.ScoreDocs);
            text.Append(query).Append(": ").AppendJoin(' ', hits.ScoreDocs.Select(static hit => $"{hit.DocId}={BitConverter.SingleToInt32Bits(hit.Score)}")).Append('\n');
        }
        return text.ToString();
    }

    private static string DescribePositions(string path)
    {
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var reader = Assert.Single(searcher.GetSegmentReaders());
        var text = new StringBuilder();
        foreach (string word in new[] { "every", "third", "other", "plain" })
        {
            // Not a using variable, because the cursor is a struct and has to be passed by reference.
            var postings = reader.GetPostingsEnumWithPositions("body\0" + word);
            try
            {
                while (postings.MoveNext())
                {
                    int[] positions = postings.GetCurrentPositions().ToArray();
                    Assert.Equal(postings.Freq, positions.Length);
                    text.Append(word).Append(' ').Append(postings.DocId).Append(':');
                    for (int i = 0; i < positions.Length; i++)
                        text.Append(' ').Append(positions[i]).Append('=').Append(Encoding.ASCII.GetString(postings.GetPayload(i)));
                    text.Append(" \n");
                }
            }
            finally
            {
                postings.Dispose();
            }
        }
        return text.ToString();
    }

    /// <summary>Splits on spaces, and stores what follows a bar as the payload of that place.</summary>
    private sealed class PayloadAnalyser : IThreadLocalAnalyser
    {
        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink)
        {
            int offset = 0;
            foreach (string token in input.ToString().Split(' '))
            {
                string[] parts = token.Split('|');
                sink.Add(parts[0].AsSpan(), offset, offset + token.Length, positionIncrement: 1,
                    payload: parts.Length > 1 ? Encoding.ASCII.GetBytes(parts[1]) : null);
                offset += token.Length + 1;
            }
        }

        public IAnalyser CreateThreadLocalAnalyser() => new PayloadAnalyser();
    }

    /// <summary>Fails the first attempt to give a file with this ending its final name.</summary>
    private sealed class FailingMove : IFileOperationObserver, IDisposable
    {
        internal const string Message = "The file could not be renamed.";
        private readonly string _ending;
        private readonly IDisposable _registration;

        internal FailingMove(string root, string ending)
        {
            _ending = ending;
            _registration = FileOperationInterception.Register(root, this);
        }

        internal int Count { get; private set; }

        internal List<string> DeletedTemporaryFiles { get; } = [];

        public void Before(FileOperation operation, string path)
        {
            if (operation != FileOperation.Move || Count > 0 || !path.EndsWith(_ending, StringComparison.Ordinal))
                return;
            Count++;
            throw new InvalidDataException(Message);
        }

        public void Completed(FileOperation operation, string path, string? source = null)
        {
            if (operation == FileOperation.Delete && path.Contains(_ending, StringComparison.Ordinal) && path.EndsWith(".tmp", StringComparison.Ordinal))
                DeletedTemporaryFiles.Add(path);
        }

        public void ReportFailure(Exception exception) => Assert.Fail(exception.Message);

        public IEnumerable<string> Enumerate(string path, IEnumerable<string> entries) => entries;

        public Stream Wrap(string path, FileStream stream) => stream;

        public void Dispose() => _registration.Dispose();
    }

    #endregion
}
