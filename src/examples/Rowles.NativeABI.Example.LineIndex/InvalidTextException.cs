using Rowles.NativeABI.Attributes;
using Rowles.NativeABI.Example.LineIndex;

[assembly: NativeStatusMap(typeof(InvalidTextException), 100, "invalid_text")]

namespace Rowles.NativeABI.Example.LineIndex;

/// <summary>A line is not valid UTF-8.</summary>
public sealed class InvalidTextException(int line, Exception inner) : Exception($"Line {line} is not valid UTF-8.", inner);
