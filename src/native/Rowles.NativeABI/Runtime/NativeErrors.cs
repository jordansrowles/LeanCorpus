#nullable enable
using System;
using System.IO;

namespace Rowles.NativeABI.Runtime;

internal static unsafe class NativeErrors
{
    public static int Capture(Exception exception, nint* error)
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
