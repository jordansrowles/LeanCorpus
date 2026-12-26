#nullable enable
using System;
using System.Threading;
using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Runtime;

[NativeHandle("~cancel")]
internal sealed class NativeCancel : IDisposable
{
    public CancellationTokenSource Source { get; } = new();
    public void Dispose() => Source.Dispose();
}
