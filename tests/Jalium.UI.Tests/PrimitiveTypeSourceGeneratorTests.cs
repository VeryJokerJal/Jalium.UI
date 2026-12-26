extern alias sg;

using System.Reflection;
using System.Runtime.CompilerServices;
using Jalium.UI.Markup;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using sg::Jalium.UI.Xaml.SourceGenerator;

namespace Jalium.UI.Tests;

public class PrimitiveTypeSourceGeneratorTests
{
    [Theory]
    [InlineData("http://schemas.microsoft.com/winfx/2006/xaml", false)]
    [InlineData("http://schemas.microsoft.com/winfx/2006/xaml", true)]
    [InlineData("clr-namespace:System", false)]
    [InlineData("clr-namespace:System", true)]
    [InlineData("urn:jalium-tests:system-values", false)]
    [InlineData("urn:jalium-tests:system-values", true)]
    public void PrimitiveResources_CompileWithClrTypesAndStringContent(string primitiveNamespace, bool hasCodeBehind)
    {
        var rootNamespace = $"GeneratedPrimitives_{Guid.NewGuid():N}";
        var prefix = primitiveNamespace == "http://schemas.microsoft.com/winfx/2006/xaml" ? "x" : "sys";
        var namespaceDeclaration = prefix == "x" ? "" : $"xmlns:sys=\"{primitiveNamespace}\"";
        var classDeclaration = hasCodeBehind ? $"x:Class=\"{rootNamespace}.PrimitiveResources\"" : "";
        var jalxaml = $$"""
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                                {{namespaceDeclaration}} {{classDeclaration}}>
                <{{prefix}}:String x:Key="Text">Hello &amp; world</{{prefix}}:String>
                <{{prefix}}:String x:Key="EmptyText" />
                <{{prefix}}:String x:Key="Padded">  你好 &quot;UI&quot;  </{{prefix}}:String>
                <{{prefix}}:String x:Key="{}EscapedKey">  {0}  </{{prefix}}:String>
                <{{prefix}}:Boolean x:Key="Flag">true</{{prefix}}:Boolean>
                <{{prefix}}:Char x:Key="Character">Q</{{prefix}}:Char>
                <{{prefix}}:Byte x:Key="ByteValue">12</{{prefix}}:Byte>
                <{{prefix}}:Int16 x:Key="ShortValue">-123</{{prefix}}:Int16>
                <{{prefix}}:Int32 x:Key="Count">42</{{prefix}}:Int32>
                <{{prefix}}:Int64 x:Key="LongValue">9876543210</{{prefix}}:Int64>
                <{{prefix}}:Single x:Key="FloatValue">1.25</{{prefix}}:Single>
                <{{prefix}}:Double x:Key="DoubleValue">2.5</{{prefix}}:Double>
                <{{prefix}}:Decimal x:Key="DecimalValue">3.75</{{prefix}}:Decimal>
                <{{prefix}}:Object x:Key="ObjectValue" />
            </ResourceDictionary>
            """;
        var mapping = primitiveNamespace == "urn:jalium-tests:system-values"
            ? $"[assembly: global::Jalium.UI.Markup.XmlnsDefinition(\"{primitiveNamespace}\", \"System\", AssemblyName = \"{typeof(string).Assembly.GetName().Name}\")]"
            : "";
        var source = hasCodeBehind
            ? $$"""
                {{mapping}}
                namespace {{rootNamespace}}
                {
                    public partial class PrimitiveResources : global::Jalium.UI.ResourceDictionary
                    {
                        public PrimitiveResources() => InitializeComponent();
                    }
                }
                """
            : $$"""
                {{mapping}}
                namespace {{rootNamespace}} { internal sealed class Marker { } }
                """;

        var assembly = GenerateAndCompile(jalxaml, source, rootNamespace);
        RuntimeHelpers.RunModuleConstructor(typeof(XamlReader).Module.ModuleHandle);
        RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);

        var resourceName = $"{rootNamespace}.PrimitiveResources.jalxaml";
        ResourceDictionary resources;
        if (hasCodeBehind)
        {
            Assert.True(XamlPrebuiltDictionaryRegistry.TryGetFactory(resourceName, out var factory));
            resources = factory!();
            Assert.Equal($"{rootNamespace}.PrimitiveResources", resources.GetType().FullName);
        }
        else
        {
            Assert.True(XamlPrebuiltDictionaryRegistry.TryGet(resourceName, out var builder));
            resources = new ResourceDictionary();
            var context = XamlBuilder.BeginComponent(resources, sourceAssembly: assembly);
            builder!(resources, context);
            XamlBuilder.EndComponent(resources, context);
        }

        Assert.Equal("Hello & world", Assert.IsType<string>(resources["Text"]));
        Assert.Equal(string.Empty, Assert.IsType<string>(resources["EmptyText"]));
        Assert.Equal("你好 \"UI\"", Assert.IsType<string>(resources["Padded"]));
        Assert.Equal("{0}", Assert.IsType<string>(resources["EscapedKey"]));

        // Canonical names must construct and cast the actual CLR types. Numeric and
        // Boolean text conversion belongs to the runtime content pipeline; it is not
        // changed by this generator fix. Keep non-default text in the compilation input.
        Assert.IsType<bool>(resources["Flag"]);
        Assert.IsType<char>(resources["Character"]);
        Assert.IsType<byte>(resources["ByteValue"]);
        Assert.IsType<short>(resources["ShortValue"]);
        Assert.IsType<int>(resources["Count"]);
        Assert.IsType<long>(resources["LongValue"]);
        Assert.IsType<float>(resources["FloatValue"]);
        Assert.IsType<double>(resources["DoubleValue"]);
        Assert.IsType<decimal>(resources["DecimalValue"]);
        Assert.IsType<object>(resources["ObjectValue"]);
    }

    private static Assembly GenerateAndCompile(string jalxaml, string source, string rootNamespace)
    {
        var projectDirectory = Path.Combine(Path.GetTempPath(), rootNamespace);
        var additionalText = new InMemoryAdditionalText(
            Path.Combine(projectDirectory, "PrimitiveResources.jalxaml"), jalxaml);
        var options = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["build_property.MSBuildProjectDirectory"] = projectDirectory,
            ["build_property.RootNamespace"] = rootNamespace,
        };
        var compilation = CSharpCompilation.Create(
            assemblyName: rootNamespace,
            syntaxTrees: [CSharpSyntaxTree.ParseText(source)],
            references: GetMetadataReferences(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        IIncrementalGenerator generator = new JalxamlSourceGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [generator.AsSourceGenerator()],
            additionalTexts: [additionalText],
            optionsProvider: new TestAnalyzerConfigOptionsProvider(options));
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation, out var outputCompilation, out var generatorDiagnostics);

        Assert.DoesNotContain(generatorDiagnostics, static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var generated = string.Join("\n", driver.GetRunResult().Results
            .SelectMany(static result => result.GeneratedSources)
            .Select(static result => result.SourceText.ToString()));
        Assert.DoesNotContain("XamlReader.LoadComponentFromString", generated, StringComparison.Ordinal);
        Assert.Contains("[\"Text\"] = \"Hello & world\";", generated, StringComparison.Ordinal);

        // Use the real framework contracts and run the emitted factories/builders, so
        // compilation alone cannot mask a wrong construction type or string seed.
        using var stream = new MemoryStream();
        var emitResult = outputCompilation.Emit(stream);
        Assert.True(emitResult.Success, string.Join(Environment.NewLine,
            emitResult.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(stream.ToArray());
    }

    private static IEnumerable<MetadataReference> GetMetadataReferences()
    {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
            ?? throw new InvalidOperationException("The runtime did not expose trusted platform assemblies.");
        return trustedPlatformAssemblies.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(new[]
            {
                typeof(ResourceDictionary).Assembly.Location,
                typeof(Controls.Button).Assembly.Location,
                typeof(XamlBuilder).Assembly.Location,
                typeof(XamlReader).Assembly.Location,
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(static path => MetadataReference.CreateFromFile(path));
    }

    private sealed class InMemoryAdditionalText(string path, string content) : AdditionalText
    {
        private readonly SourceText _text = SourceText.From(content);
        public override string Path { get; } = path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => _text;
    }

    private sealed class DictionaryAnalyzerConfigOptions(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    }

    private sealed class TestAnalyzerConfigOptionsProvider(IReadOnlyDictionary<string, string> options) : AnalyzerConfigOptionsProvider
    {
        private static readonly AnalyzerConfigOptions Empty = new DictionaryAnalyzerConfigOptions(
            new Dictionary<string, string>(StringComparer.Ordinal));
        public override AnalyzerConfigOptions GlobalOptions { get; } = new DictionaryAnalyzerConfigOptions(options);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => Empty;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => Empty;
    }
}
