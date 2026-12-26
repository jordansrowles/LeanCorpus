#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;

namespace Rowles.NativeABI.Runtime;

internal static class NativeErrors
{
    [SuppressMessage("Security", "S6640:Unsafe code blocks should not be used",
        Justification = "The C caller passes the address for its error handle. It is written only when it is not null.")]
    public static unsafe int Capture(Exception exception, nint* error)
    {
        try
        {
            if (error != null)
            {
                *error = 0;
                *error = NativeHandles.Add(new NativeError(exception), true);
            }
        }
        catch (Exception) { /* The status still reports the failure when the details cannot be stored. */ }
        return (int)Classify(exception);
    }

    public static NativeStatus Classify(Exception exception) => exception switch
    {
        NativeHandleException => NativeStatus.InvalidHandle,
        _ when NativeHooks.Classify(exception) is var mapped and not 0 => (NativeStatus)mapped,
        OperationCanceledException => NativeStatus.Cancelled,
        ObjectDisposedException => NativeStatus.Closed,
        TimeoutException => NativeStatus.Timeout,
        OutOfMemoryException => NativeStatus.OutOfMemory,
        NotSupportedException => NativeStatus.Unsupported,
        ArgumentException or OverflowException or System.Text.Json.JsonException => NativeStatus.InvalidArgument,
        FileNotFoundException or DirectoryNotFoundException => NativeStatus.NotFound,
        InvalidDataException => NativeStatus.Corrupt,
        IOException or UnauthorizedAccessException => NativeStatus.Io,
        InvalidOperationException => NativeStatus.InvalidState,
        _ => NativeStatus.Internal
    };
}
