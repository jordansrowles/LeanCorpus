# Stored field compression

Stored fields are written in compressed blocks under `.fdt`.

## Choose a policy

```csharp
var config = new IndexWriterConfig
{
    CompressionPolicy = FieldCompressionPolicy.Deflate, // default
    StoredFieldBlockSize = 16,
};
```

| Policy | Package | Notes |
|---|---|---|
| `None` | Core | No compression. Fastest write, largest disk |
| `Deflate` (default) | Core | BCL `DeflateStream` at the Optimal level. Smallest built-in output, slowest writes |
| `Brotli` | Core | BCL `BrotliStream` at the Fastest level. Faster writes than `Deflate`, slower reads |
| `Lz4` | `LeanCorpus.Compression.LZ4` | Very fast, modest ratio |
| `Snappy` | `LeanCorpus.Compression.Snappy` | Similar speed to LZ4 |
| `Zstandard` | `LeanCorpus.Compression.Zstandard` | Better ratio than LZ4, still fast |

The policy is recorded in the segment header; reads tolerate mixed segments. Merges and `AddIndexes`
write the merged segment with the writer's current policy and block size.

From 5.0 the default `Deflate` codec compresses at `CompressionLevel.Optimal` instead of `Fastest`.
Deflate output decodes the same at every level, so segments written by earlier versions need no
migration; they are recompressed at the new level when they are merged.

## Optional codecs

Use LeanCorpus 4.1.0 with optional compression packages 2.0.0. Each optional
package requires Core `>= 4.0.0` and `< 5.0.0`.

```bash
dotnet add package LeanCorpus --version 4.1.0
# Install the codec you need:
dotnet add package LeanCorpus.Compression.LZ4 --version 2.0.0
dotnet add package LeanCorpus.Compression.Snappy --version 2.0.0
dotnet add package LeanCorpus.Compression.Zstandard --version 2.0.0
```

Register before opening an index:

```csharp
Lz4Compression.Register();
SnappyCompression.Register();
ZstandardCompression.Register();
```

In standard .NET the module initialiser registers automatically. In Native AOT, call `Register()` explicitly at startup.

## Block size

`StoredFieldBlockSize` (default `16`) is the maximum number of documents in a compression block. The writer also targets 1 MiB of raw stored-field data and flushes before the next document would exceed that target. A single larger document gets its own block, up to the 256 MiB raw/decompressed hard limit. Current stored-fields v5 has a separate 320 MiB encoded limit, allowing a legal raw block to expand during compression without a raw-to-encoded ratio restriction. Historical v1-v4 files retain their 256 MiB encoded limit. These are absolute byte ceilings; output above the encoded ceiling is rejected before it is written or read.

The stored-fields format remains v5 with unchanged body layouts. Existing 3.1.1 stored-fields v3 files still migrate to v5 through the coordinated `.fdt`/`.fdx` rewrite; this limit correction introduces no additional migration.

Each segment's stored-fields reader keeps up to 16 recently decompressed blocks and 16 MiB per reader; blocks larger than 2 MiB are not cached, and a reader allocates no cache until it first reads stored fields. Blocks leave the cache in the order they entered it. Concurrent reads of the same uncached block share one decompression.

Retrieval cost scales with the raw bytes in the selected block. Current readers understand the byte-bounded v4 and v5 layouts and continue to read stored-fields versions 1 through 4. Builds predating v4 reject v4 segments, and v4 readers reject v5 segments rather than mis-mapping documents.

## Trade-offs

Measured on real stored-field blocks from three generated datasets (net10.0 and net11.0):

| Policy | Size ratio | Compress MB/s | Decompress MB/s |
|---|---:|---:|---:|
| `Deflate` (Optimal) | 3.80 | 76 | 506 |
| `Zstandard` | 3.65 | 141 | 498 |
| `Brotli` | 3.30 | 195 | 298 |
| `Snappy` | 2.58 | 475 | 1048 |
| `Lz4` | 2.36 | 420 | 1918 |
| `None` | 1.00 | | |

- Write speed: `None` > `Lz4` ≈ `Snappy` > `Brotli` > `Zstandard` > `Deflate`
- Disk size: `Deflate` < `Zstandard` < `Brotli` < `Snappy` < `Lz4` < `None`
- Read speed: `None` > `Lz4` > `Snappy` > `Deflate` ≈ `Zstandard` > `Brotli`
- Retrieval cost scales with block bytes and the document-count maximum

## See also

- <xref:Rowles.LeanCorpus.Codecs.StoredFields.FieldCompressionPolicy>
