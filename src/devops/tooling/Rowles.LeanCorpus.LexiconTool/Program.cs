using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;

namespace Rowles.LeanCorpus.LexiconTool;

/// <summary>
/// Builds the language pack data from pinned upstream sources, and compiles MeCab-format
/// dictionaries such as UniDic into lattice codecs.
/// </summary>
internal static class Program
{
    private const string Usage = """
        Usage:
          leancorpus-lexicon build --repository <root> [--pack <id>]...
              Downloads each pinned source (verifying its SHA-256), then writes the pack data under
              artifacts/lexicons/packs/<pack id>/. Sources already downloaded and verified are reused.
          leancorpus-lexicon compile --source <directory> --output <file> --name <name> --version <version>
                                     [--encoding <name>] [--decompositions]
              Compiles a MeCab-format dictionary (*.csv, matrix.def, char.def, unk.def) into a version 2
              lattice codec and prints its identity. Use --encoding euc-jp for IPADIC and NAIST-jdic,
              and --decompositions for mecab-ko-dic.
        """;

    public static async Task<int> Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine(Usage);
                return args.Length == 0 ? 2 : 0;
            }

            var options = Options.Parse(args.Skip(1));
            return args[0] switch
            {
                "build" => await BuildAsync(options).ConfigureAwait(false),
                "compile" => Compile(options),
                _ => Fail($"Unknown command '{args[0]}'.\n{Usage}"),
            };
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException or IOException
            or HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return Fail(exception.Message);
        }
    }

    private static int Compile(Options options)
    {
        var compilerOptions = new MeCabCompilerOptions
        {
            Name = options.Required("--name"),
            Version = options.Required("--version"),
            Encoding = GetEncoding(options.Single("--encoding") ?? "utf-8"),
            Decompositions = options.Flag("--decompositions"),
        };

        string output = Path.GetFullPath(options.Required("--output"));
        string temporary = output + ".partial";
        var started = System.Diagnostics.Stopwatch.StartNew();
        string identity = MeCabDictionaryCompiler.Compile(Path.GetFullPath(options.Required("--source")), temporary, compilerOptions);
        File.Move(temporary, output, overwrite: true);
        Console.WriteLine($"{identity}\t{new FileInfo(output).Length} bytes\t{started.Elapsed.TotalSeconds:F1} s");
        return 0;
    }

    private static async Task<int> BuildAsync(Options options)
    {
        string root = Path.GetFullPath(options.Required("--repository"));
        var manifest = Manifest.Load(Path.Combine(root, "src", "core", "langs", "lexicons.json"));
        var selected = options.Many("--pack");
        var unknown = selected.Where(id => manifest.Packs.All(pack => pack.Id != id)).ToArray();
        if (unknown.Length > 0)
            throw new ArgumentException($"Unknown pack(s): {string.Join(", ", unknown)}.");

        string artifacts = Path.Combine(root, "artifacts", "lexicons");
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("leancorpus-lexicon-tool");

        foreach (var pack in manifest.Packs.Where(pack => selected.Count == 0 || selected.Contains(pack.Id)))
        {
            string packRoot = Path.Combine(artifacts, "packs", pack.Id);
            Directory.CreateDirectory(packRoot);
            foreach (var resource in pack.Resources)
            {
                var source = manifest.Sources.Single(source => source.Name == resource.Source);
                string download = await DownloadAsync(client, source, Path.Combine(artifacts, "downloads")).ConfigureAwait(false);
                string target = Path.Combine(packRoot, resource.FileName);
                string identity = source.Archive is null
                    ? CopyText(source, download, target)
                    : CompileArchive(source, download, Path.Combine(artifacts, "sources"), target);
                if (identity != resource.Identity)
                    throw new InvalidDataException($"{pack.Id} {resource.FileName} has identity {identity}, not the pinned {resource.Identity}.");
                string sha256 = Sha256(target);
                if (sha256 != resource.Sha256)
                {
                    throw new InvalidDataException(
                        $"{pack.Id} {resource.FileName} has SHA-256 {sha256}, not the pinned {resource.Sha256}. " +
                        "A compiler change must update the pinned identity and hash in lexicons.json and the pack.");
                }

                Console.WriteLine($"{pack.Id}\t{resource.Language}\t{identity}\t{new FileInfo(target).Length} bytes");
            }
        }

        return 0;
    }

    private static string CopyText(Source source, string download, string target)
    {
        string identity = $"{source.Name}/{source.Version}+sha256:{source.Sha256[..16]}";
        if (!File.Exists(target) || Sha256(target) != source.Sha256)
            File.Copy(download, target, overwrite: true);
        return identity;
    }

    private static string CompileArchive(Source source, string download, string sourcesRoot, string target)
    {
        string stamp = target + ".source";
        string expectedStamp = $"{source.Sha256}\n{source.Name}/{source.Version}\n";
        if (File.Exists(target) && File.Exists(stamp) && File.ReadAllText(stamp) == expectedStamp)
        {
            using var existing = new JapaneseDictionary(target);
            if (existing.Identity is { } recorded)
                return recorded;
        }

        string extractRoot = Path.Combine(sourcesRoot, source.Name);
        if (Directory.Exists(extractRoot))
            Directory.Delete(extractRoot, recursive: true);
        Directory.CreateDirectory(extractRoot);
        using (var file = File.OpenRead(download))
        using (var gzip = new GZipStream(file, CompressionMode.Decompress))
            TarFile.ExtractToDirectory(gzip, extractRoot, overwriteFiles: false);

        string directory = Path.Combine(extractRoot, source.Archive!);
        if (!Directory.Exists(directory))
            throw new InvalidDataException($"{source.Name}: the archive has no '{source.Archive}' directory.");

        var compilerOptions = new MeCabCompilerOptions
        {
            Name = source.Name,
            Version = source.Version,
            Encoding = GetEncoding(source.Encoding ?? "utf-8"),
            Decompositions = source.Decompositions,
        };

        string temporary = target + ".partial";
        string identity = MeCabDictionaryCompiler.Compile(directory, temporary, compilerOptions);
        File.Move(temporary, target, overwrite: true);
        File.WriteAllText(stamp, expectedStamp);
        return identity;
    }

    private static async Task<string> DownloadAsync(HttpClient client, Source source, string downloads)
    {
        Directory.CreateDirectory(downloads);
        string path = Path.Combine(downloads, $"{source.Name}-{source.Version}-{source.Sha256[..12]}{Path.GetExtension(new Uri(source.Url).AbsolutePath)}");
        if (File.Exists(path) && Sha256(path) == source.Sha256)
            return path;

        Console.WriteLine($"Downloading {source.Url}");
        string temporary = path + ".partial";
        using (var response = await client.GetAsync(source.Url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            await using var output = File.Create(temporary);
            await response.Content.CopyToAsync(output).ConfigureAwait(false);
        }

        string actual = Sha256(temporary);
        if (actual != source.Sha256)
        {
            File.Delete(temporary);
            throw new InvalidDataException($"{source.Url} has SHA-256 {actual}, not the pinned {source.Sha256}. Nothing was kept.");
        }

        File.Move(temporary, path, overwrite: true);
        return path;
    }

    private static Encoding GetEncoding(string name)
        => Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    private sealed class Options
    {
        private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);

        internal static Options Parse(IEnumerable<string> args)
        {
            var options = new Options();
            string? pending = null;
            foreach (string arg in args)
            {
                if (arg.StartsWith("--", StringComparison.Ordinal))
                {
                    if (pending is not null)
                        options.Add(pending, "true");
                    pending = arg;
                    continue;
                }

                if (pending is null)
                    throw new ArgumentException($"Unexpected argument '{arg}'.");
                options.Add(pending, arg);
                pending = null;
            }

            if (pending is not null)
                options.Add(pending, "true");
            return options;
        }

        internal string Required(string name)
            => Single(name) ?? throw new ArgumentException($"{name} is required.");

        internal string? Single(string name)
            => _values.TryGetValue(name, out var values) ? values[^1] : null;

        internal IReadOnlyList<string> Many(string name)
            => _values.TryGetValue(name, out var values) ? values : [];

        internal bool Flag(string name) => Single(name) == "true";

        private void Add(string name, string value)
        {
            if (!_values.TryGetValue(name, out var values))
                _values[name] = values = [];
            values.Add(value);
        }
    }

    private sealed record Manifest(IReadOnlyList<Source> Sources, IReadOnlyList<Pack> Packs)
    {
        internal static Manifest Load(string path)
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = document.RootElement;
            var sources = root.GetProperty("sources").EnumerateArray().Select(static element => new Source(
                element.GetProperty("name").GetString()!,
                element.GetProperty("version").GetString()!,
                element.GetProperty("url").GetString()!,
                element.GetProperty("sha256").GetString()!,
                element.TryGetProperty("archive", out var archive) ? archive.GetString() : null,
                element.TryGetProperty("encoding", out var encoding) ? encoding.GetString() : null,
                element.TryGetProperty("decompositions", out var decompositions) && decompositions.GetBoolean())).ToArray();
            var packs = root.GetProperty("packs").EnumerateArray().Select(static element => new Pack(
                element.GetProperty("id").GetString()!,
                element.GetProperty("resources").EnumerateArray().Select(static resource => new Resource(
                    resource.GetProperty("language").GetString()!,
                    resource.GetProperty("source").GetString()!,
                    resource.GetProperty("resource").GetString()!,
                    resource.GetProperty("identity").GetString()!,
                    resource.GetProperty("sha256").GetString()!)).ToArray())).ToArray();
            return new Manifest(sources, packs);
        }
    }

    private sealed record Source(string Name, string Version, string Url, string Sha256, string? Archive, string? Encoding, bool Decompositions);

    private sealed record Pack(string Id, IReadOnlyList<Resource> Resources);

    private sealed record Resource(string Language, string Source, string FileName, string Identity, string Sha256);
}
