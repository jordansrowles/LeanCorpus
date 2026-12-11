using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rowles.DataForge;
using Rowles.DataForge.Workloads;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Benchmarks.Compression;

/// <summary>One generated document as stored-field name and value pairs.</summary>
internal sealed record StoredDocument(string Id, (string Name, string Value)[] Fields);

/// <summary>A fixed DataForge document set used identically by every policy in a comparison.</summary>
internal sealed record StoredFieldDataset(string Name, StoredDocument[] Documents, DataForgeDatasetIdentity Identity);

/// <summary>Size and correctness facts measured outside the timed region.</summary>
internal sealed record StoredFieldPreflight(
    string Dataset,
    string Codec,
    int Documents,
    int Segments,
    long StoredBytes,
    long RawStoredBytes,
    string SemanticSha256,
    DataForgeDatasetIdentity Identity);

/// <summary>
/// Builds stored-field indexes and real stored-field blocks from DataForge profiles for the
/// stored-field compression benchmarks (B1 to B4).
/// </summary>
internal static class StoredFieldWorkload
{
    /// <summary>Documents per dataset. Fixed so every policy and run sees the same set.</summary>
    internal const int DocumentCount = 10_000;

    internal const ulong Seed = 42;

    internal static readonly string[] DatasetNames = ["multilingual", "search", "hybrid"];

    private static readonly ConcurrentDictionary<string, StoredFieldDataset> Datasets = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte[][]> Blocks = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, StoredFieldPreflight> Preflights = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    #region Datasets

    internal static StoredFieldDataset GetDataset(string name)
        => Datasets.GetOrAdd(name, static key => CreateDataset(key));

    private static StoredFieldDataset CreateDataset(string name) => name switch
    {
        "multilingual" => Generate(new RowlesTextMultilingualProfile(), name,
            new Dictionary<string, string> { ["language"] = "en" },
            static record => new StoredDocument(record.Id,
                [("id", record.Id), ("language", record.Language), ("text", record.Text)])),
        "search" => Generate(new LeanCorpusSearchProfile(), name, new Dictionary<string, string>(),
            static record => new StoredDocument(record.Id,
            [
                ("id", record.Id), ("locale", record.Locale), ("archetype", record.Archetype),
                ("title", record.Title), ("body", record.Body), ("category", record.Category),
                ("region", record.Region), ("person", record.PersonName), ("company", record.Company),
                ("email", record.Email), ("url", record.Url), ("timestamp", record.TimestampUtc),
                ("price", record.PriceMinor.ToString(CultureInfo.InvariantCulture)),
                ("active", record.Active ? "true" : "false"),
                ("latitude", record.LatitudeE6.ToString(CultureInfo.InvariantCulture)),
                ("longitude", record.LongitudeE6.ToString(CultureInfo.InvariantCulture)),
            ])),
        "hybrid" => Generate(new LeanCorpusHybridProfile(), name, new Dictionary<string, string>(),
            static record => new StoredDocument(record.Id,
            [
                ("id", record.Id), ("title", record.Title), ("body", record.Body), ("topic", record.Topic),
                ("category", record.Category), ("access", record.AccessGroup),
            ])),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown stored-field dataset."),
    };

    private static StoredFieldDataset Generate<TRecord>(
        IDataForgeGeneratedProfile<TRecord> profile,
        string name,
        IReadOnlyDictionary<string, string> parameters,
        Func<TRecord, StoredDocument> map)
    {
        var options = new DataForgeGenerationOptions(Seed, DocumentCount, parameters);
        var records = profile.Generate(options).ToArray();
        using var writer = new CanonicalJsonWriter(Stream.Null);
        foreach (var record in records)
        {
            profile.CanonicalRecordWriter.Write(writer, record);
            writer.WriteLine();
        }

        var identity = new DataForgeDatasetIdentity(DataForgeSourceKind.Generated,
            DataForgeVersions.DataForgeVersion, profile.Descriptor.ProfileId, profile.Descriptor.ProfileVersion,
            DatasetId: null, DatasetVersion: null, options.Seed, records.Length, options.Parameters,
            profile.Dependencies, Convert.ToHexStringLower(writer.GetSha256()));
        return new StoredFieldDataset(name, records.Select(map).ToArray(), identity);
    }

    #endregion

    #region Indexes

    /// <summary>Builds an index of the dataset's stored fields with the codec and segment count given.</summary>
    internal static void BuildIndex(string path, StoredFieldDataset dataset, byte policyByte, int segments = 1)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        Directory.CreateDirectory(path);
        int perSegment = (dataset.Documents.Length + segments - 1) / segments;
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            CompressionPolicy = (FieldCompressionPolicy)policyByte,
            MergePolicy = NoMergePolicy.Instance,
            MaxBufferedDocs = perSegment,
            UseCompoundFile = false,
        });
        foreach (var document in dataset.Documents)
            writer.AddDocument(ToLeanDocument(document));
        writer.Commit();
    }

    internal static LeanDocument ToLeanDocument(StoredDocument document)
    {
        var lean = new LeanDocument();
        lean.Add(new StringField("key", document.Id, stored: false, boost: 1.0f, StringDocValues.None,
            FieldIndexOptions.DocsOnly));
        foreach (var (name, value) in document.Fields)
            lean.Add(new StoredField(name, value));
        return lean;
    }

    /// <summary>Total bytes of stored-field data and index files.</summary>
    internal static long StoredBytes(string path)
        => Directory.GetFiles(path, "*.fdt").Concat(Directory.GetFiles(path, "*.fdx"))
            .Sum(static file => new FileInfo(file).Length);

    /// <summary>
    /// Hashes every document's decoded stored values in doc ID order, independent of segment bytes,
    /// and checks the index with the validator.
    /// </summary>
    internal static string SemanticHash(string path)
    {
        using var directory = new MMapDirectory(path);
        var health = IndexValidator.Check(directory, new IndexCheckOptions { Deep = true });
        if (!health.IsHealthy)
            throw new InvalidDataException("Benchmark index failed validation: " +
                string.Join("; ", health.DetailedIssues.Select(static issue => issue.Message)));

        using var searcher = new IndexSearcher(directory);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int docId = 0; docId < searcher.Stats.TotalDocCount; docId++)
        {
            foreach (var (name, values) in searcher.GetStoredFields(docId).OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                foreach (var value in values)
                    hash.AppendData(Encoding.UTF8.GetBytes($"{docId}\u0001{name}\u0001{value}\u0002"));
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Builds once per process and caches the index size and semantic hash for one codec.</summary>
    internal static StoredFieldPreflight Preflight(string datasetName, string codec, int segments = 1)
    {
        string key = $"{datasetName}|{codec}|{segments}";
        return Preflights.GetOrAdd(key, _ =>
        {
            ExperimentalCodecs.RegisterAll();
            var dataset = GetDataset(datasetName);
            string path = TemporaryPath($"preflight-{datasetName}-{codec}-{segments}");
            try
            {
                BuildIndex(path, dataset, ExperimentalCodecs.PolicyByteFor(codec), segments);
                long raw = RawBlocks(datasetName).Sum(static block => (long)block.Length);
                return new StoredFieldPreflight(datasetName, codec, dataset.Documents.Length, segments,
                    StoredBytes(path), raw, SemanticHash(path), dataset.Identity);
            }
            finally
            {
                TryDelete(path);
            }
        });
    }

    /// <summary>Fails when a codec decodes different stored values from the uncompressed baseline.</summary>
    internal static StoredFieldPreflight VerifiedPreflight(string datasetName, string codec, int segments = 1)
    {
        var preflight = Preflight(datasetName, codec, segments);
        var baseline = Preflight(datasetName, "None", segments);
        if (preflight.SemanticSha256 != baseline.SemanticSha256)
            throw new InvalidDataException(
                $"Codec {codec} decoded different stored values for dataset {datasetName}.");
        if (Environment.GetEnvironmentVariable("LEANCORPUS_ARTIFACT_DIR") is { Length: > 0 } artifacts)
            WriteEvidence(artifacts, preflight);
        return preflight;
    }

    #endregion

    #region Blocks

    /// <summary>The raw blocks the stored-fields writer hands to its codec for the dataset.</summary>
    internal static byte[][] RawBlocks(string datasetName)
        => Blocks.GetOrAdd(datasetName, static name =>
        {
            ExperimentalCodecs.RegisterAll();
            string path = TemporaryPath("blocks-" + name);
            try
            {
                ExperimentalCodecs.RecordingCodec.Instance.Drain();
                BuildIndex(path, GetDataset(name), ExperimentalCodecs.Recording);
                var blocks = ExperimentalCodecs.RecordingCodec.Instance.Drain();
                if (blocks.Length == 0)
                    throw new InvalidOperationException($"No stored-field blocks were recorded for {name}.");
                return blocks;
            }
            finally
            {
                TryDelete(path);
            }
        });

    #endregion

    #region Files

    private static readonly Lazy<string> BenchmarkArea = new(CreateBenchmarkArea);

    /// <summary>
    /// A new path under the repository temporary root's owner-only <c>benchmarks</c> area
    /// (<c>LEANCORPUS_TEMP_ROOT</c>, otherwise <c>artifacts/tmp</c>), as the shared test storage uses.
    /// </summary>
    internal static string TemporaryPath(string name)
        => Path.Combine(BenchmarkArea.Value, "stored-fields", $"{name}-{Environment.ProcessId}-{Guid.NewGuid():N}");

    private static string CreateBenchmarkArea()
    {
        string root = Environment.GetEnvironmentVariable("LEANCORPUS_TEMP_ROOT") is { Length: > 0 } configured
            ? Path.GetFullPath(configured)
            : Path.Combine(FindRepositoryRoot(), "artifacts", "tmp");
        string area = Path.Combine(root, "benchmarks");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(area);
        else
            Directory.CreateDirectory(area, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return area;
    }

    private static string FindRepositoryRoot()
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (DirectoryInfo? directory = new(start); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, ".config", "devops", "test-suites.json")))
                    return directory.FullName;
            }
        }

        throw new InvalidOperationException(
            "The LeanCorpus repository root could not be found; set LEANCORPUS_TEMP_ROOT to an owner-only directory.");
    }

    internal static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void WriteEvidence(string artifactDirectory, StoredFieldPreflight preflight)
    {
        var directory = Path.Combine(artifactDirectory, "correctness");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory,
            $"stored-fields-{preflight.Dataset}-{preflight.Codec}-{preflight.Segments}.json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(preflight, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    #endregion
}
