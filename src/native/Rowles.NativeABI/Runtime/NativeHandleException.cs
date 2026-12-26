#nullable enable
using System;

namespace Rowles.NativeABI.Runtime;

internal sealed class NativeHandleException(string message) : Exception(message);
