namespace Rowles.LeanCorpus.Tests.Core.Fixtures;

/// <summary>Records what is done to the files of one directory, without changing any of it.</summary>
internal sealed class FileOperationLog : IFileOperationObserver, IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<(FileOperation Operation, string Name)> _started = [];
    private readonly List<(FileOperation Operation, string Name)> _completed = [];
    private readonly IDisposable _registration;

    public FileOperationLog(string directory) => _registration = FileOperationInterception.Register(directory, this);

    /// <summary>The names of the files that this was started on, in order.</summary>
    public string[] Started(FileOperation operation) => Names(_started, operation);

    /// <summary>The names of the files that this was finished on, in order.</summary>
    public string[] Completed(FileOperation operation) => Names(_completed, operation);

    /// <summary>Whether nothing was started on any file.</summary>
    public bool IsEmpty
    {
        get
        {
            lock (_gate)
                return _started.Count == 0;
        }
    }

    public void Before(FileOperation operation, string path) => Add(_started, operation, path);

    public void Completed(FileOperation operation, string path, string? source = null) => Add(_completed, operation, path);

    public void ReportFailure(Exception exception)
    {
    }

    public IEnumerable<string> Enumerate(string path, IEnumerable<string> entries) => entries;

    public Stream Wrap(string path, FileStream stream) => stream;

    public void Dispose() => _registration.Dispose();

    private void Add(List<(FileOperation, string)> list, FileOperation operation, string path)
    {
        lock (_gate)
            list.Add((operation, Path.GetFileName(path)));
    }

    private string[] Names(List<(FileOperation Operation, string Name)> list, FileOperation operation)
    {
        lock (_gate)
            return [.. list.Where(entry => entry.Operation == operation).Select(static entry => entry.Name)];
    }
}
