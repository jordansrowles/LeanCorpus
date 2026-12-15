namespace Rowles.LeanCorpus.Store;

internal interface IFileOperationObserver
{
    void Before(FileOperation operation, string path);
    void Completed(FileOperation operation, string path, string? source = null);
    void ReportFailure(Exception exception);
    IEnumerable<string> Enumerate(string path, IEnumerable<string> entries);
    Stream Wrap(string path, FileStream stream);
}
