using System.Runtime.CompilerServices;
using Rowles.LeanCorpus.Benchmarks.Compression;
using Rowles.LeanCorpus.Compression.LZ4;
using Rowles.LeanCorpus.Compression.Snappy;
using Rowles.LeanCorpus.Compression.Zstandard;

namespace Rowles.DataForge.Tests.Infrastructure;

/// <summary>Registers extension codecs before DataForge tests open an index.</summary>
internal static class DataForgeTestBootstrap
{
    [ModuleInitializer]
    internal static void Initialise()
    {
        Lz4Compression.Register();
        SnappyCompression.Register();
        ZstandardCompression.Register();
        // The stored-field benchmark codecs must also be registered before any test opens an index.
        ExperimentalCodecs.RegisterAll();
    }
}
