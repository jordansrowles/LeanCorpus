using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>Provides logical segment files stored directly in an index directory.</summary>
internal sealed class LooseSegmentFileSource : ISegmentFileSource
{
    private readonly MMapDirectory _directory;
    private readonly string _segmentId;
    private readonly DirectoryListing? _listing;
    private IReadOnlyList<string>? _fileNames;

    internal LooseSegmentFileSource(MMapDirectory directory, string segmentId, DirectoryListing? listing = null)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentId);

        _directory = directory;
        _segmentId = segmentId;
        _listing = listing;
    }

    // Listing the folder takes longer the more segments it has, and most callers know the names they want.
    public IReadOnlyList<string> EnumerateFiles() => _fileNames ??= Array.AsReadOnly((_listing is null
            ? SegmentFileSet.Enumerate(_directory.DirectoryPath, _segmentId, includeTemporary: false)
            : SegmentFileSet.FromFileNames(_segmentId, _listing.StartingWith(_segmentId), includeTemporary: false))
        .FileNames
        .ToArray());

    public bool FileExists(string fileName) => _directory.FileExists(fileName);

    public long GetFileLength(string fileName)
        => FileOpenRetry.GetFileLength(Path.Combine(_directory.DirectoryPath, fileName));

    public IndexInput OpenInput(string fileName) => _directory.OpenInput(fileName);

    public void Dispose()
    {
    }
}
