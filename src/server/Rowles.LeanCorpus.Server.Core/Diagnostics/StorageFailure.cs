using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics;

/// <summary>Describes a storage exception to callers without its message, which can contain paths.</summary>
internal static class StorageFailure
{
    // The low word of the HRESULT: ERROR_HANDLE_DISK_FULL and ERROR_DISK_FULL on Windows, ENOSPC and EDQUOT elsewhere.
    private static bool IsFull(IOException exception) => (exception.HResult & 0xFFFF) is var error
        && (OperatingSystem.IsWindows() ? error is 39 or 112 : error is 28 or 122 or 69);

    internal static bool Is(Exception exception) => exception is IOException or InvalidDataException or UnauthorizedAccessException;

    internal static ApiFailure From(Exception exception) => new(ApiFailureCodes.StorageError, exception switch
    {
        IOException full when IsFull(full) => "The server's storage is full.",
        UnauthorizedAccessException => "The server may not read or write its storage.",
        InvalidDataException => "The index storage holds data the server cannot read.",
        _ => "The local index storage operation failed.",
    } + " The server log has the details.");
}
