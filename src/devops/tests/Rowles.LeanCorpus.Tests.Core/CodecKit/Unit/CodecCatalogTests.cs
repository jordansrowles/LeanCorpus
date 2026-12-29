using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit;

namespace Rowles.LeanCorpus.Tests.Core.Codecs.CodecKit;
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class CodecCatalogTests
{
    [Fact(DisplayName = "Writer validation identifies a missing codec catalogue")]
    public void Validate_NullCatalogueNamesCodecCatalog()
    {
        var config = new IndexWriterConfig { CodecCatalog = null! };
        Assert.Throws<ArgumentException>("CodecCatalog", config.Validate);
    }

    [Fact(DisplayName = "Writer validation identifies an unregistered compression policy")]
    public void Validate_UnregisteredPolicyNamesCompressionPolicy()
    {
        var config = new IndexWriterConfig { CompressionPolicy = (FieldCompressionPolicy)255 };
        Assert.Throws<ArgumentException>("CompressionPolicy", config.Validate);
    }

    [Fact(DisplayName = "Catalogue snapshots are immutable after build")]
    public void Build_CreatesImmutableSnapshot()
    {
        var versions = new[] { Version(1, writable: true) };
        var files = new[]
        {
            File("example.format.data", "example.format", ".one", 1, versions),
        };
        var family = new CodecFamilyDescriptor("example.format", "Example", files);
        var builder = new CodecCatalogBuilder().Add(family);
        var catalogue = builder.Build();

        versions[0] = Version(2, writable: true);
        files[0] = File("example.format.changed", "example.format", ".two", 1, [Version(1, writable: true)]);
        builder.Add(new CodecFamilyDescriptor(
            "example.later",
            "Later",
            [File("example.later.data", "example.later", ".later", 1, [Version(1, writable: true)])]));

        var registered = catalogue.GetFile("example.format.data");
        Assert.Single(catalogue.Families);
        Assert.Single(catalogue.Files);
        Assert.Equal(1, registered.SupportedVersions[0].Version);
        Assert.Throws<NotSupportedException>(() =>
            ((IList<CodecFamilyDescriptor>)catalogue.Families).Add(family));
        Assert.Throws<NotSupportedException>(() =>
            ((IList<CodecFileDescriptor>)catalogue.Files).Add(registered));
        Assert.Throws<NotSupportedException>(() =>
            ((IList<CodecVersionDescriptor>)registered.SupportedVersions).Add(Version(2)));
    }

    [Fact(DisplayName = "Build rejects duplicate family IDs")]
    public void Build_DuplicateFamilyId_Throws()
    {
        var builder = new CodecCatalogBuilder()
            .Add(Family("example.family", "example.family.one", ".one"))
            .Add(Family("example.family", "example.family.two", ".two"));

        var exception = Assert.Throws<InvalidOperationException>(() => builder.Build());

        Assert.Contains("Duplicate codec family ID", exception.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Build rejects duplicate format IDs")]
    public void Build_DuplicateFormatId_Throws()
    {
        var builder = new CodecCatalogBuilder()
            .Add(Family("example.one", "example.shared", ".one"))
            .Add(Family("example.two", "example.shared", ".two"));

        var exception = Assert.Throws<InvalidOperationException>(() => builder.Build());

        Assert.Contains("Duplicate codec format ID", exception.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Build rejects duplicate physical file claims")]
    public void Build_DuplicatePhysicalClaim_Throws()
    {
        var builder = new CodecCatalogBuilder()
            .Add(Family("example.one", "example.one.data", ".same"))
            .Add(Family("example.two", "example.two.data", ".SAME"));

        var exception = Assert.Throws<InvalidOperationException>(() => builder.Build());

        Assert.Contains("claim the same physical file role", exception.Message, StringComparison.Ordinal);
    }

    public static TheoryData<CodecFileMatcher, CodecFileMatcher, bool> MatcherPairs => new()
    {
        { CodecFileMatcher.Extension(".data"), CodecFileMatcher.Exact("fixed.data"), true },
        { CodecFileMatcher.Extension(".data"), CodecFileMatcher.Exact("fixed.other"), false },
        { CodecFileMatcher.Extension(".data"), CodecFileMatcher.Extension(".more.data"), true },
        { CodecFileMatcher.Extension(".data"), CodecFileMatcher.PrefixAndSuffix("one_", ".data"), true },
        { CodecFileMatcher.Extension(".data"), CodecFileMatcher.Numbered("one_", ".data"), true },
        { CodecFileMatcher.Extension(".data"), CodecFileMatcher.Numbered("one_", ".json"), false },
        { CodecFileMatcher.Exact("one_12.json"), CodecFileMatcher.Numbered("one_", ".json"), true },
        { CodecFileMatcher.Exact("one_x.json"), CodecFileMatcher.Numbered("one_", ".json"), false },
        { CodecFileMatcher.Exact("one_x.json"), CodecFileMatcher.PrefixAndSuffix("one_", ".json"), true },
        { CodecFileMatcher.Numbered("one_", ".json"), CodecFileMatcher.PrefixAndSuffix("one_", ".json"), true },
        { CodecFileMatcher.Numbered("one_", ".json"), CodecFileMatcher.PrefixAndSuffix("two_", ".json"), false },
        { CodecFileMatcher.Extension(".tmp"), CodecFileMatcher.ExtensionWithTrailingSuffix(".dic", ".tmp"), true },
        { CodecFileMatcher.Extension(".dic"), CodecFileMatcher.ExtensionWithTrailingSuffix(".dic", ".tmp"), false },
    };

    [Theory(DisplayName = "Build rejects overlapping physical file claims")]
    [MemberData(nameof(MatcherPairs), DisableDiscoveryEnumeration = true)]
    public void Build_OverlappingPhysicalClaim_Throws(CodecFileMatcher first, CodecFileMatcher second, bool overlap)
    {
        AssertBuild(first, second);
        AssertBuild(second, first);

        void AssertBuild(CodecFileMatcher one, CodecFileMatcher two)
        {
            var builder = new CodecCatalogBuilder().Add(Claim("example.one", one)).Add(Claim("example.two", two));
            if (!overlap)
            {
                Assert.Equal(2, builder.Build().Files.Count);
                return;
            }

            var exception = Assert.Throws<InvalidOperationException>(() => builder.Build());
            Assert.Contains("overlapping physical file claims", exception.Message, StringComparison.Ordinal);
        }

        static CodecFamilyDescriptor Claim(string familyId, CodecFileMatcher matcher) => new(familyId, "Example",
        [
            new CodecFileDescriptor(
                familyId + ".data",
                familyId,
                "Example data",
                matcher,
                1,
                [Version(1, writable: true)],
                CodecAccessKind.Materialised,
                CodecFramingPolicy.Canonical,
                CodecChecksumPolicy.XxHash64,
                CodecMigrationBehaviour.Reframe,
                [CodecFileMatcher.Exact(familyId + ".unfinished")]),
        ]);
    }

    [Theory(DisplayName = "Build rejects versions that are not strictly increasing")]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    public void Build_UnorderedVersions_Throws(int first, int second)
    {
        var file = File(
            "example.format.data",
            "example.format",
            ".data",
            2,
            [Version(first, writable: true), Version(second)]);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new CodecCatalogBuilder()
                .Add(new CodecFamilyDescriptor("example.format", "Example", [file]))
                .Build());

        Assert.Contains("strictly increasing", exception.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Build rejects a current version absent from supported versions")]
    public void Build_CurrentVersionNotRegistered_Throws()
    {
        var file = File(
            "example.format.data",
            "example.format",
            ".data",
            2,
            [Version(1, writable: true)]);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new CodecCatalogBuilder()
                .Add(new CodecFamilyDescriptor("example.format", "Example", [file]))
                .Build());

        Assert.Contains("is not registered", exception.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Build requires the current version to be writable")]
    public void Build_CurrentVersionNotWritable_Throws()
    {
        var file = File(
            "example.format.data",
            "example.format",
            ".data",
            2,
            [Version(1, writable: true), Version(2)]);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new CodecCatalogBuilder()
                .Add(new CodecFamilyDescriptor("example.format", "Example", [file]))
                .Build());

        Assert.Contains("current version must be readable and writable", exception.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Build requires current version to be newest writable version")]
    public void Build_CurrentVersionNotNewestWritable_Throws()
    {
        var file = File(
            "example.format.data",
            "example.format",
            ".data",
            1,
            [Version(1, writable: true), Version(2, writable: true)]);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new CodecCatalogBuilder()
                .Add(new CodecFamilyDescriptor("example.format", "Example", [file]))
                .Build());

        Assert.Contains("newest writable version", exception.Message, StringComparison.Ordinal);
    }

    [Theory(DisplayName = "Build rejects invalid identifiers")]
    [InlineData("unnamespaced")]
    [InlineData("Example.format")]
    [InlineData("example..format")]
    [InlineData("example.format_name")]
    [InlineData("example.-format")]
    public void Build_InvalidIdentifier_Throws(string identifier)
    {
        AssertRejected("FamilyId", new CodecFamilyDescriptor(
            identifier,
            "Example",
            [File("example.format.data", identifier, ".data", 1, [Version(1, writable: true)])]));
        AssertRejected("FormatId", new CodecFamilyDescriptor(
            "example.format",
            "Example",
            [File(identifier, "example.format", ".data", 1, [Version(1, writable: true)])]));

        static void AssertRejected(string part, CodecFamilyDescriptor family)
            => Assert.Equal(part, Assert.Throws<ArgumentException>(() => new CodecCatalogBuilder().Add(family).Build()).ParamName);
    }

    [Fact(DisplayName = "Build accepts a 64-byte format identifier")]
    public void Build_SixtyFourByteIdentifier_Succeeds()
    {
        var formatId = "a." + new string('b', 62);
        var family = new CodecFamilyDescriptor(
            "example.family",
            "Example",
            [File(formatId, "example.family", ".data", 1, [Version(1, writable: true)])]);

        var catalogue = new CodecCatalogBuilder().Add(family).Build();

        Assert.Equal(64, formatId.Length);
        Assert.Same(catalogue.Files[0], catalogue.GetFile(formatId));
    }

    [Fact(DisplayName = "Build rejects a 65-byte format identifier")]
    public void Build_SixtyFiveByteIdentifier_Throws()
    {
        var formatId = "a." + new string('b', 63);
        var family = new CodecFamilyDescriptor(
            "example.family",
            "Example",
            [File(formatId, "example.family", ".data", 1, [Version(1, writable: true)])]);

        var exception = Assert.Throws<ArgumentException>(() =>
            new CodecCatalogBuilder().Add(family).Build());

        Assert.Equal(65, formatId.Length);
        Assert.Contains("at most 64 ASCII bytes", exception.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Default catalogue represents every known persistent format")]
    public void Default_ContainsEveryKnownBuiltIn()
    {
        var expected = new (string FileName, int? Version)[]
        {
            ("seg_1.dic", 1),
            ("seg_1.pos", 4),
            ("seg_1.nrm", 3),
            ("seg_1.fln", 2),
            ("seg_1.fdt", 5),
            ("seg_1.fdx", 5),
            ("seg_1.tvd", 3),
            ("seg_1.tvx", 3),
            ("seg_1.dvn", 2),
            ("seg_1.dvs", 3),
            ("seg_1.dss", 2),
            ("seg_1.dsn", 2),
            ("seg_1.dvb", 2),
            ("seg_1.dvnl", 2),
            ("seg_1.dsnl", 2),
            ("seg_1.dvg", 1),
            ("seg_1.bkd", 1),
            ("seg_1.bkdl", 1),
            ("seg_1.pbkd", 1),
            ("seg_1.num", 1),
            ("seg_1.numl", 1),
            ("seg_1_v_title.vec", 2),
            ("seg_1_v_title.vq", 3),
            ("seg_1_v_title.hnsw", 1),
            ("seg_1_v_title.vgr", 1),
            ("seg_1_gen_2.del", 1),
            ("seg_1.pbs", 1),
            ("seg_1.seg", null),
            ("seg_1.stats.json", null),
            ("seg_1.cfs", null),
            ("segments_42", null),
            ("stats_42.json", null),
            ("migration_state.json", null),
        };

        foreach (var (fileName, version) in expected)
        {
            Assert.True(CodecCatalog.Default.TryMatchFile(fileName, out var descriptor), fileName);
            Assert.NotNull(descriptor);
            Assert.Equal(version, descriptor.CurrentFormatVersion);
        }

        Assert.Equal(expected.Length, CodecCatalog.Default.Files.Count);
    }

    [Fact(DisplayName = "Every current built-in version is registered and newest writable")]
    public void Default_CurrentVersionsAreRegisteredAndNewestWritable()
    {
        var versioned = CodecCatalog.Default.Files.Where(static file => file.CurrentFormatVersion.HasValue).ToArray();
        Assert.Equal(27, versioned.Length);
        foreach (var file in versioned)
        {
            var current = Assert.Single(
                file.SupportedVersions,
                version => version.Version == file.CurrentFormatVersion);

            Assert.True(current.IsReadable, file.FormatId);
            Assert.True(current.IsWritable, file.FormatId);
            Assert.Equal(CodecFramingPolicy.Canonical, file.CurrentFraming);
            Assert.Equal(CodecChecksumPolicy.XxHash64, file.ChecksumPolicy);
            Assert.NotEqual(CodecAccessKind.External, file.AccessKind);
            if (file.FormatId is not ("leancorpus.numeric-structures.packed-bkd" or "leancorpus.doc-values.shape" or "leancorpus.vectors.graph"))
                Assert.NotEqual(CodecMigrationBehaviour.None, file.MigrationBehaviour);
            Assert.Equal(file.MigrationBehaviour, current.MigrationBehaviour);
            Assert.NotEmpty(file.TemporaryFileMatchers);
            Assert.DoesNotContain(
                file.SupportedVersions,
                version => version.Version > current.Version && version.IsWritable);
        }
    }

    [Fact(DisplayName = "Every built-in declares its storage policy")]
    public void Default_StoragePoliciesAreComplete()
    {
        var expected = new (string, CodecAccessKind, CodecFramingPolicy, CodecChecksumPolicy, CodecMigrationBehaviour)[]
        {
            ("term-dictionary.data", CodecAccessKind.Materialised, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("postings.data", CodecAccessKind.Streaming, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Rewrite),
            ("norms.data", CodecAccessKind.Materialised, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("field-lengths.data", CodecAccessKind.Materialised, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("stored-fields.data", CodecAccessKind.Streaming, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.CoordinatedRewrite),
            ("stored-fields.index", CodecAccessKind.RandomAccess, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.CoordinatedRewrite),
            ("term-vectors.data", CodecAccessKind.Streaming, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.CoordinatedRewrite),
            ("term-vectors.index", CodecAccessKind.RandomAccess, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.CoordinatedRewrite),
            ("doc-values.numeric", CodecAccessKind.Streaming, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("doc-values.sorted", CodecAccessKind.Streaming, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("doc-values.sorted-set", CodecAccessKind.Streaming, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("doc-values.sorted-numeric", CodecAccessKind.Streaming, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("doc-values.binary", CodecAccessKind.Streaming, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("doc-values.int64", CodecAccessKind.Streaming, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("doc-values.int64-sorted-numeric", CodecAccessKind.Streaming, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("doc-values.shape", CodecAccessKind.RandomAccess, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.None),
            ("numeric-structures.bkd", CodecAccessKind.RandomAccess, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("numeric-structures.int64-bkd", CodecAccessKind.RandomAccess, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("numeric-structures.packed-bkd", CodecAccessKind.RandomAccess, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.None),
            ("numeric-structures.numeric-index", CodecAccessKind.RandomAccess, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("numeric-structures.int64-numeric-index", CodecAccessKind.RandomAccess, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("vectors.float32", CodecAccessKind.RandomAccess, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("vectors.quantised", CodecAccessKind.RandomAccess, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("vectors.hnsw", CodecAccessKind.RandomAccess, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("vectors.graph", CodecAccessKind.RandomAccess, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.None),
            ("deletes.live-docs", CodecAccessKind.Materialised, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Rewrite),
            ("deletes.parent-bitset", CodecAccessKind.Materialised, CodecFramingPolicy.Canonical, CodecChecksumPolicy.XxHash64, CodecMigrationBehaviour.Reframe),
            ("segment-store.metadata", CodecAccessKind.External, CodecFramingPolicy.External, CodecChecksumPolicy.None, CodecMigrationBehaviour.None),
            ("segment-store.statistics", CodecAccessKind.External, CodecFramingPolicy.External, CodecChecksumPolicy.None, CodecMigrationBehaviour.None),
            ("segment-store.compound", CodecAccessKind.External, CodecFramingPolicy.Container, CodecChecksumPolicy.None, CodecMigrationBehaviour.None),
            ("segment-store.commit", CodecAccessKind.External, CodecFramingPolicy.External, CodecChecksumPolicy.None, CodecMigrationBehaviour.None),
            ("segment-store.commit-statistics", CodecAccessKind.External, CodecFramingPolicy.External, CodecChecksumPolicy.None, CodecMigrationBehaviour.None),
            ("segment-store.migration-state", CodecAccessKind.External, CodecFramingPolicy.External, CodecChecksumPolicy.None, CodecMigrationBehaviour.None),
        };

        Assert.Equal(expected, CodecCatalog.Default.Files.Select(static file =>
            (file.FormatId["leancorpus.".Length..], file.AccessKind, file.CurrentFraming, file.ChecksumPolicy, file.MigrationBehaviour)));
        Assert.All(CodecCatalog.Default.Files, static file => Assert.NotEmpty(file.TemporaryFileMatchers));

        // Formats that have been written without the common frame say how those files are read and brought up to date.
        Assert.All(
            CodecCatalog.Default.Files.Where(static file => file.CurrentFormatVersion.HasValue
                && file.FormatId is not ("leancorpus.numeric-structures.packed-bkd" or "leancorpus.doc-values.shape" or "leancorpus.vectors.graph")),
            static file => Assert.All(file.SupportedVersions, static version =>
            {
                Assert.NotEqual(CodecLegacyFraming.None, version.LegacyFraming);
                Assert.NotEqual(CodecMigrationBehaviour.None, version.MigrationBehaviour);
            }));
    }

    [Fact(DisplayName = "Shape DocValues descriptor declares its exact v1 storage contract")]
    public void Default_ShapeDocValuesDescriptorIsExact()
    {
        var file = CodecCatalog.Default.GetFile("leancorpus.doc-values.shape");

        Assert.Equal("leancorpus.doc-values", file.FamilyId);
        Assert.Equal("Shape DocValues", file.DisplayName);
        Assert.Equal(CodecConstants.ShapeDocValuesVersion, file.CurrentFormatVersion);
        Assert.True(file.FileMatcher.IsMatch("seg_1.dvg"));
        Assert.All(CodecCatalog.Default.Files, other => Assert.Equal(ReferenceEquals(other, file), other.FileMatcher.IsMatch("seg_1.dvg")));
        Assert.False(file.FileMatcher.IsMatch("seg_1.dvg.tmp"));
        Assert.False(file.FileMatcher.IsMatch("seg_1.dvgx"));
        Assert.Equal(CodecAccessKind.RandomAccess, file.AccessKind);
        Assert.Equal(CodecFramingPolicy.Canonical, file.CurrentFraming);
        Assert.Equal(CodecChecksumPolicy.XxHash64, file.ChecksumPolicy);
        Assert.Equal(CodecMigrationBehaviour.None, file.MigrationBehaviour);
        Assert.Single(file.SupportedVersions);

        var version = Assert.Single(file.SupportedVersions);
        Assert.Equal(1, version.Version);
        Assert.True(version.IsReadable);
        Assert.True(version.IsWritable);
        Assert.Equal(CodecLegacyFraming.None, version.LegacyFraming);
        Assert.Equal(CodecMigrationBehaviour.None, version.MigrationBehaviour);
        Assert.Single(file.TemporaryFileMatchers);
        Assert.True(file.TemporaryFileMatchers[0].IsMatch("seg_1.dvg.tmp"));
    }

    [Fact(DisplayName = "Vector graph descriptor is a rebuildable random-access role")]
    public void Default_VectorGraphDescriptorIsExact()
    {
        var file = CodecCatalog.Default.GetFile("leancorpus.vectors.graph");

        Assert.Equal("leancorpus.vectors", file.FamilyId);
        Assert.Equal("Vector graph", file.DisplayName);
        Assert.Equal(CodecConstants.VectorGraphVersion, file.CurrentFormatVersion);
        Assert.True(file.FileMatcher.IsMatch("seg_1_v_embedding.vgr"));
        Assert.Equal(CodecAccessKind.RandomAccess, file.AccessKind);
        Assert.Equal(CodecFramingPolicy.Canonical, file.CurrentFraming);
        Assert.Equal(CodecChecksumPolicy.XxHash64, file.ChecksumPolicy);
        Assert.Equal(CodecMigrationBehaviour.None, file.MigrationBehaviour);

        var version = Assert.Single(file.SupportedVersions);
        Assert.Equal(1, version.Version);
        Assert.True(version.IsReadable);
        Assert.True(version.IsWritable);
        Assert.Equal(CodecLegacyFraming.None, version.LegacyFraming);
        Assert.Equal(CodecMigrationBehaviour.None, version.MigrationBehaviour);
        Assert.True(Assert.Single(file.TemporaryFileMatchers).IsMatch("seg_1_v_embedding.vgr.tmp"));
    }

    [Theory(DisplayName = "Headerless legacy sidecars declare their framing explicitly")]
    [InlineData("leancorpus.numeric-structures.numeric-index")]
    [InlineData("leancorpus.numeric-structures.int64-numeric-index")]
    [InlineData("leancorpus.deletes.parent-bitset")]
    public void Default_HeaderlessLegacySidecars_DeclareHeaderlessFraming(string formatId)
    {
        var descriptor = CodecCatalog.Default.GetFile(formatId);

        var version = Assert.Single(descriptor.SupportedVersions);
        Assert.True((version.LegacyFraming & CodecLegacyFraming.Headerless) != 0);
        Assert.False((version.LegacyFraming & CodecLegacyFraming.CustomHeader) != 0);
    }

    [Fact(DisplayName = "File matchers handle paths and numbered names precisely")]
    public void FileMatchers_MatchLogicalNames()
    {
        Assert.True(CodecFileMatcher.Extension("vec").IsMatch(@"C:\index\seg_v_title.vec"));
        Assert.True(CodecFileMatcher.Numbered("segments_").IsMatch("/index/segments_12"));
        Assert.True(CodecFileMatcher.Numbered("stats_", ".json").IsMatch("stats_12.json"));
        Assert.False(CodecFileMatcher.Numbered("segments_").IsMatch("segments_latest"));
        Assert.False(CodecFileMatcher.Numbered("stats_", ".json").IsMatch("stats_.json"));
        Assert.False(CodecFileMatcher.Numbered("stats_", ".json").IsMatch("stats_12.txt"));
        Assert.False(CodecFileMatcher.Numbered("stats_", ".json").IsMatch("stats_12"));
        Assert.False(CodecFileMatcher.Numbered("stats_", ".json").IsMatch("other_12.json"));
        Assert.True(CodecFileMatcher.ExtensionWithTrailingSuffix(".dic", ".tmp").IsMatch("seg_1.dic.tmp"));
        Assert.True(CodecFileMatcher.ExtensionWithTrailingSuffix(".dic", ".tmp").IsMatch("seg_1.dic.body.tmp"));
        Assert.True(CodecFileMatcher.ExtensionWithTrailingSuffix(".dic", ".tmp").IsMatch("seg_1.dic.0123456789abcdef.tmp"));
        Assert.False(CodecFileMatcher.ExtensionWithTrailingSuffix(".dic", ".tmp").IsMatch("seg_1.pos.tmp"));
    }

    [Theory(DisplayName = "Default catalogue resolves recognised temporary files")]
    [InlineData("seg_1.dic.tmp", "leancorpus.term-dictionary.data")]
    [InlineData("seg_1.dic.body.tmp", "leancorpus.term-dictionary.data")]
    [InlineData("seg_1.dic.0123456789abcdef.tmp", "leancorpus.term-dictionary.data")]
    [InlineData("segments_42.tmp", "leancorpus.segment-store.commit")]
    [InlineData("migration_state.json.tmp", "leancorpus.segment-store.migration-state")]
    public void Default_TemporaryFilesResolveToOwner(string fileName, string expectedFormatId)
    {
        Assert.True(CodecCatalog.Default.TryMatchTemporaryFile(fileName, out var descriptor));
        Assert.NotNull(descriptor);
        Assert.Equal(expectedFormatId, descriptor.FormatId);
    }

    private static CodecFamilyDescriptor Family(string familyId, string formatId, string extension)
        => new(
            familyId,
            "Example",
            [File(formatId, familyId, extension, 1, [Version(1, writable: true)])]);

    private static CodecFileDescriptor File(
        string formatId,
        string familyId,
        string extension,
        int currentVersion,
        IEnumerable<CodecVersionDescriptor> versions)
        => new(
            formatId,
            familyId,
            "Example data",
            CodecFileMatcher.Extension(extension),
            currentVersion,
            versions,
            CodecAccessKind.Materialised,
            CodecFramingPolicy.Canonical,
            CodecChecksumPolicy.XxHash64,
            CodecMigrationBehaviour.Reframe,
            [CodecFileMatcher.Extension(extension + ".tmp")]);

    private static CodecVersionDescriptor Version(int version, bool writable = false)
        => new(
            version,
            $"v{version}",
            isReadable: true,
            isWritable: writable,
            CodecLegacyFraming.CodecKitEnvelope,
            CodecMigrationBehaviour.Reframe);
}
