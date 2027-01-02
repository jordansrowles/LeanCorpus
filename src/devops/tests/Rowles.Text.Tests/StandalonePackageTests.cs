using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;
using Rowles.LeanCorpus.Tests.Metadata;
using Xunit;

namespace Rowles.Text.Tests;

[Category(TestCategory.Unit)]
[Area(TestArea.Analysers)]
[Area(TestArea.Tokenisers)]
public sealed class StandalonePackageTests
{
    [Fact]
    public void Removal_annotation_is_internal_and_has_no_analyser_runtime_dependency()
    {
        var assembly = typeof(StandardAnalyser).Assembly;
        var annotation = assembly.GetType("Rowles.LeanCorpus.Annotations.RemoveInAttribute", throwOnError: true)!;
        Assert.False(annotation.IsVisible);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference =>
            reference.Name == "Rowles.LeanCorpus.Analysers" || reference.Name!.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal));
        Assert.All(assembly.GetReferencedAssemblies(), static reference => Assert.StartsWith("System", reference.Name, StringComparison.Ordinal));
        var deadlines = assembly.GetTypes()
            .SelectMany(type => type.GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly).Cast<System.Reflection.MemberInfo>().Append(type))
            .SelectMany(member => member.GetCustomAttributesData().Where(attribute =>
                attribute.AttributeType == annotation)).ToArray();
        Assert.Equal(3, deadlines.Length);
        Assert.All(deadlines, attribute => Assert.Equal("3.0.0", attribute.ConstructorArguments[0].Value));
    }

    [Fact]
    public void StandardAnalyser_UsesStandaloneAssembly()
    {
        var analyser = new StandardAnalyser();
        var sink = new MaterialisingSink();

        analyser.Analyse("The QUICK fox", sink);

        Assert.Equal(["quick", "fox"], sink.Tokens);
    }

    [Fact]
    public void Standalone_assembly_has_no_LeanCorpus_reference()
    {
        Assert.DoesNotContain(
            typeof(StandardAnalyser).Assembly.GetReferencedAssemblies(),
            static assembly => assembly.Name == "Rowles.LeanCorpus");
    }

    [Fact]
    public void JapaneseTokeniser_ReadsStandaloneCodec()
    {
        string dictionaryPath = Path.Combine(AppContext.BaseDirectory, "lexicons", "japanese.jlc");
        using var dictionary = new JapaneseDictionary(dictionaryPath);
        var tokeniser = new JapaneseTokeniser(dictionary);
        var sink = new MaterialisingSink();

        tokeniser.Tokenise("私は学生です", sink);

        Assert.Equal(["私", "は", "学生", "です"], sink.Tokens);
    }

    private sealed class MaterialisingSink : ISpanTokenSink
    {
        public List<string> Tokens { get; } = [];

        public void Add(
            ReadOnlySpan<char> text,
            int startOffset,
            int endOffset,
            string type = Token.DefaultType,
            int positionIncrement = 1,
            byte[]? payload = null)
        {
            Tokens.Add(text.ToString());
        }
    }
}
