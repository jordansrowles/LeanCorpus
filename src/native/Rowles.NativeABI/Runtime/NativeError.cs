#nullable enable
using System;
using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Runtime;

[NativeHandle("~error")]
internal sealed class NativeError(Exception exception)
{
    public Exception Exception => exception;
    public NativeStatus Status { get; } = NativeErrors.Classify(exception);
}
