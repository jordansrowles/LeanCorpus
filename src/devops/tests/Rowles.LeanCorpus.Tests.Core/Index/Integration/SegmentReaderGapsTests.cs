using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Gap-coverage tests for <see cref="SegmentReader"/> obtained from a real index.
/// Covers: IsLive, HasDeletions, GetNorm, GetFieldLength, TryGetFieldLengths,
/// GetDocIds, GetDocFreq, HasTermVectors, GetTermVectors, GetParentBitSet.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class SegmentReaderGapsTests: IDisposable
{
    private readonly string _dir;

    public SegmentReaderGapsTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "ll_sr_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    private (MMapDirectory Dir, IndexSearcher Searcher) BuildAndOpen(
        Action<IndexWriter> populate)
    {
        var mmap = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(mmap, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            populate(writer);
            writer.Commit();
        }
        return (mmap, new IndexSearcher(mmap));
    }

    // IsLive / HasDeletions (no deletions)

    [Fact(DisplayName = "SegmentReader: IsLive Returns True When No Deletions")]
    public void IsLive_NoDeletions_ReturnsTrue()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.True(reader.IsLive(0));
            Assert.False(reader.HasDeletions);
        }
    }

    // GetNorm

    [Fact(DisplayName = "SegmentReader: GetNorm Returns NonZero For Indexed Field")]
    public void GetNorm_IndexedField_ReturnsNonZero()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "the quick brown fox"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            float norm = reader.GetNorm(0, "body");
            Assert.True(norm > 0f);
            Assert.True(norm <= 1f);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetNorm Returns Zero For Missing Field")]
    public void GetNorm_MissingField_ReturnsZero()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.Equal(0f, reader.GetNorm(0, "title"));
        }
    }

    [Fact(DisplayName = "SegmentReader: GetNorm Returns NonZero For Indexed Field")]
    public void GetNorm_ReturnsNonZeroForIndexedField()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            float norm = reader.GetNorm(0, "body");
            Assert.True(norm > 0f);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetNorm Out-Of-Range DocId Returns Zero")]
    public void GetNorm_OutOfRange_ReturnsZero()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.Equal(0f, reader.GetNorm(9999, "body"));
        }
    }

    // GetFieldLength / TryGetFieldLengths

    [Fact(DisplayName = "SegmentReader: GetFieldLength Returns Positive For Indexed Field")]
    public void GetFieldLength_IndexedField_ReturnsPositive()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "one two three four five"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            int len = reader.GetFieldLength(0, "body");
            Assert.True(len >= 1);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetFieldLength Missing Field Returns One")]
    public void GetFieldLength_MissingField_ReturnsOne()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.Equal(1, reader.GetFieldLength(0, "missing"));
        }
    }

    [Fact(DisplayName = "SegmentReader: GetFieldLength Out-Of-Range DocId Returns One")]
    public void GetFieldLength_OutOfRange_ReturnsOne()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.Equal(1, reader.GetFieldLength(9999, "body"));
        }
    }

    [Fact(DisplayName = "SegmentReader: TryGetFieldLengths Returns True For Indexed Field")]
    public void TryGetFieldLengths_IndexedField_ReturnsTrue()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.True(reader.TryGetFieldLengths("body", out var lengths));
            Assert.NotNull(lengths);
            Assert.True(lengths.Length > 0);
        }
    }

    [Fact(DisplayName = "SegmentReader: TryGetFieldLengths Returns False For Missing Field")]
    public void TryGetFieldLengths_MissingField_ReturnsFalse()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.False(reader.TryGetFieldLengths("missing", out _));
        }
    }

    // GetDocIds / GetDocFreq

    [Fact(DisplayName = "SegmentReader: GetDocIds Returns DocIds For Present Term")]
    public void GetDocIds_PresentTerm_ReturnsDocIds()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "apple banana cherry"));
            w.AddDocument(doc);
            foreach (string text in new[] { "apple", "banana banana", "cherry" })
            {
                var other = new LeanDocument();
                other.Add(new TextField("body", text));
                w.AddDocument(other);
            }
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            var ids = reader.GetDocIds("body", "banana");
            Assert.Equal([0, 2], ids);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetDocIds Returns Empty For Missing Term")]
    public void GetDocIds_MissingTerm_ReturnsEmpty()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "apple banana"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            var ids = reader.GetDocIds("body", "xyz_not_there");
            Assert.Empty(ids);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetDocFreq Returns Positive For Present Term")]
    public void GetDocFreq_PresentTerm_ReturnsPositive()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "delta echo foxtrot"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            int freq = reader.GetDocFreq("body", "delta");
            Assert.True(freq > 0);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetDocFreq Returns Zero For Missing Term")]
    public void GetDocFreq_MissingTerm_ReturnsZero()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "alpha beta"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.Equal(0, reader.GetDocFreq("body", "zzz_missing"));
        }
    }

    [Fact(DisplayName = "SegmentReader: GetDocFreq Uses Term Offset Cache On Repeat Lookup")]
    public void GetDocFreq_RepeatedLookup_UsesTermOffsetCache()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "cacheable term"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            long hitsBefore = reader.TermOffsetCacheHits;

            Assert.Equal(1, reader.GetDocFreq("body", "cacheable"));
            Assert.Equal(1, reader.TermOffsetCacheCount);
            Assert.Equal(1, reader.GetDocFreq("body", "cacheable"));

            Assert.True(reader.TermOffsetCacheHits > hitsBefore);
            Assert.Equal(1, reader.TermOffsetCacheCount);
        }
    }

    [Fact(DisplayName = "SegmentReader: HasDeletions True When Delete File Exists")]
    public void HasDeletions_DeleteFileExists_ReturnsTrueAndMarksDocNotLive()
    {
        var mmap = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(mmap, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            var victim = new LeanDocument();
            victim.Add(new StringField("id", "victim"));
            victim.Add(new TextField("body", "delete me"));
            writer.AddDocument(victim);

            var survivor = new LeanDocument();
            survivor.Add(new StringField("id", "survivor"));
            survivor.Add(new TextField("body", "keep me"));
            writer.AddDocument(survivor);

            writer.Commit();
            writer.DeleteDocuments(new TermQuery("id", "victim"));
            writer.Commit();
        }

        using (mmap)
        using (var searcher = new IndexSearcher(mmap))
        {
            var reader = searcher.GetSegmentReaders()[0];

            Assert.True(reader.HasDeletions);
            Assert.False(reader.IsLive(0));
            Assert.True(reader.IsLive(1));
        }
    }

    // MaxDoc

    [Fact(DisplayName = "SegmentReader: MaxDoc Equals Documents Written")]
    public void MaxDoc_EqualsDocumentsWritten()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            for (int i = 0; i < 5; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"doc {i}"));
                w.AddDocument(doc);
            }
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.Equal(5, reader.MaxDoc);
        }
    }

    // HasTermVectors / GetTermVectors

    [Fact(DisplayName = "SegmentReader: HasTermVectors Returns False When Not Stored")]
    public void HasTermVectors_NotStored_ReturnsFalse()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "some text"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.False(reader.HasTermVectors);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetTermVectors Returns Null When Not Stored")]
    public void GetTermVectors_NotStored_ReturnsNull()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "some text"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.Null(reader.GetTermVectors(0));
        }
    }

    // GetParentBitSet

    [Fact(DisplayName = "SegmentReader: GetParentBitSet Returns Null When No Parent File")]
    public void GetParentBitSet_NoPbsFile_ReturnsNull()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "just a doc"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.Null(reader.GetParentBitSet());
        }
    }

    // Info

    [Fact(DisplayName = "SegmentReader: Info Returns The Correct Immutable Descriptor")]
    public void Info_ReturnsCorrectImmutableDescriptor()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "test document"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            string file = Assert.Single(Directory.GetFiles(dir.DirectoryPath, "*.seg"));
            Assert.Equal(Path.GetFileNameWithoutExtension(file), reader.Info.SegmentId);
            Assert.Equal(["body"], reader.Info.FieldNames);
            Assert.Equal(1, reader.Info.DocCount);
        }
    }

    [Fact(DisplayName = "SegmentReader: Info Uses An Immutable Descriptor")]
    public void Info_UsesImmutableDescriptorAndDetachesFromInputMetadata()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "test document"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            var inputInfo = Rowles.LeanCorpus.Index.Segment.SegmentInfo.ReadFrom(
                Path.Combine(_dir, reader.Info.SegmentId + ".seg"));
            using var directReader = new Rowles.LeanCorpus.Index.Segment.SegmentReader(dir, inputInfo);
            bool originalCompoundState = directReader.Info.IsCompoundFile;
            inputInfo.IsCompoundFile = !originalCompoundState;

            Assert.Equal("SegmentDescriptor", directReader.Info.GetType().Name);
            Assert.Equal(originalCompoundState, directReader.Info.IsCompoundFile);
            Assert.All(directReader.Info.GetType().GetProperties(), property => Assert.Null(property.SetMethod));

            var fieldNames = Assert.IsAssignableFrom<IList<string>>(directReader.Info.FieldNames);
            Assert.Throws<NotSupportedException>(() => fieldNames[0] = "mutated");
        }
    }

    // GetFieldLength via field-specific overload

    [Fact(DisplayName = "SegmentReader: GetFieldLength Returns Positive For Indexed Field")]
    public void GetFieldLength_ReturnsPositiveForIndexedField()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.True(reader.GetFieldLength(0, "body") >= 1);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetFieldLength Out Of Range DocId Returns One")]
    public void GetFieldLength_OutOfRangeDocId_ReturnsOne()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.Equal(1, reader.GetFieldLength(999, "body"));
        }
    }

    // GetDocIds(string qualifiedTerm) — internal overload

    [Fact(DisplayName = "SegmentReader: GetDocIds Qualified Term Returns DocIds")]
    public void GetDocIds_QualifiedTerm_ReturnsDocIds()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            var ids = reader.GetDocIds("body\x00hello");
            Assert.Equal([0], ids);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetDocIds Qualified Term Missing Returns Empty")]
    public void GetDocIds_QualifiedTerm_Missing_ReturnsEmpty()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            var ids = reader.GetDocIds("body\x00nosuchterm");
            Assert.Empty(ids);
        }
    }

    // GetDocFreq(string qualifiedTerm) — internal overload

    [Fact(DisplayName = "SegmentReader: GetDocFreq Qualified Term Returns Positive")]
    public void GetDocFreq_QualifiedTerm_ReturnsPositive()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.True(reader.GetDocFreq("body\x00hello") > 0);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetDocFreq Qualified Term Missing Returns Zero")]
    public void GetDocFreq_QualifiedTerm_Missing_ReturnsZero()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.Equal(0, reader.GetDocFreq("body\x00nosuchterm"));
        }
    }

    // GetStoredFields — null _storedReader path

    [Fact(DisplayName = "SegmentReader: GetStoredFields No Stored Fields File Returns Empty")]
    public void GetStoredFields_NoStoredFieldsFile_ReturnsEmpty()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world", stored: false));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.Empty(reader.GetStoredFields(0));
        }
    }

    // GetNumericRange — deleted docs + BKD fallback

    [Fact(DisplayName = "SegmentReader: GetNumericRange With Deleted Docs Filters By LiveDocs")]
    public void GetNumericRange_WithDeletedDocs_FiltersByLiveDocs()
    {
        var mmap = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(mmap, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            var keep = new LeanDocument();
            keep.Add(new StringField("id", "keep"));
            keep.Add(new NumericField("score", 10.0));
            writer.AddDocument(keep);

            var del = new LeanDocument();
            del.Add(new StringField("id", "del"));
            del.Add(new NumericField("score", 20.0));
            writer.AddDocument(del);

            writer.Commit();
            writer.DeleteDocuments(new TermQuery("id", "del"));
            writer.Commit();
        }

        using (mmap)
        using (var searcher = new IndexSearcher(mmap))
        {
            var reader = searcher.GetSegmentReaders()[0];
            var hits = reader.GetNumericRange("score", 0.0, 100.0);
            Assert.All(hits, h => Assert.True(reader.IsLive(h.DocId)));
            Assert.Equal([(0, 10.0)], hits);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetNumericRange Linear Fallback With No Bkd File Returns Results")]
    public void GetNumericRange_LinearFallback_WithNoBkdFile_ReturnsResults()
    {
        var mmap = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(mmap, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            var doc = new LeanDocument();
            doc.Add(new NumericField("price", 42.0));
            writer.AddDocument(doc);
            writer.Commit();
        }

        foreach (var f in Directory.GetFiles(_dir, "*.bkd"))
            File.Delete(f);

        using (mmap)
        using (var searcher = new IndexSearcher(mmap))
        {
            var reader = searcher.GetSegmentReaders()[0];
            var hits = reader.GetNumericRange("price", 0.0, 100.0);
            Assert.Single(hits);
            Assert.Equal(42.0, hits[0].Value);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetNumericRange DocValues Fallback With No Bkd Or Num Returns Results")]
    public void GetNumericRange_DocValuesFallback_WithNoBkdOrNum_ReturnsResults()
    {
        var mmap = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(mmap, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            var doc = new LeanDocument();
            doc.Add(new NumericField("price", 42.0));
            writer.AddDocument(doc);
            writer.Commit();
        }

        Foundation.OldIndexFormat.RemoveFileRecords(_dir);
        foreach (var f in Directory.GetFiles(_dir, "*.bkd"))
            File.Delete(f);
        foreach (var f in Directory.GetFiles(_dir, "*.num"))
            File.Delete(f);

        using (mmap)
        using (var searcher = new IndexSearcher(mmap))
        {
            var reader = searcher.GetSegmentReaders()[0];
            var hits = reader.GetNumericRange("price", 0.0, 100.0);
            Assert.Single(hits);
            Assert.Equal(42.0, hits[0].Value);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetNumericRange Linear Fallback No Field In Index Returns Empty")]
    public void GetNumericRange_LinearFallback_NoFieldInIndex_ReturnsEmpty()
    {
        var mmap = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(mmap, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            var doc = new LeanDocument();
            doc.Add(new NumericField("price", 42.0));
            writer.AddDocument(doc);
            writer.Commit();
        }

        foreach (var f in Directory.GetFiles(_dir, "*.bkd"))
            File.Delete(f);

        using (mmap)
        using (var searcher = new IndexSearcher(mmap))
        {
            var reader = searcher.GetSegmentReaders()[0];
            var hits = reader.GetNumericRange("nosuchfield", 0.0, 100.0);
            Assert.Empty(hits);
        }
    }
}
