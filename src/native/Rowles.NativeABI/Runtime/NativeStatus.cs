#nullable enable

namespace Rowles.NativeABI.Runtime;

internal enum NativeStatus
{
    Ok = 0, InvalidArgument = 1, InvalidHandle = 2, NotFound = 3, Io = 4, Corrupt = 5,
    Cancelled = 8, Closed = 9, Timeout = 10, Unsupported = 11, InvalidState = 12, OutOfMemory = 13, Forked = 14, Internal = 99
    // 100 and up belong to the library: see NativeStatusMap.
}
