using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Rowles.NativeABI.Tests;

internal sealed class Baseline(string content) : AdditionalText
{
    public override string Path => "native-abi.lock";
    public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(content, Encoding.UTF8);
}
