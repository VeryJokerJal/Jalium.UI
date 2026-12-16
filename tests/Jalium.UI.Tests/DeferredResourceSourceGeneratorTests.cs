extern alias sg;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using sg::Jalium.UI.Xaml.SourceGenerator;

namespace Jalium.UI.Tests;

public sealed class DeferredResourceSourceGeneratorTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("invalid")]
    public void ApplicationDictionary_RemainsEagerUnlessExplicitlyEnabled(string? option)
    {
        var code = GenerateAndCompile(
            Dictionary(
                """
                <Style x:Key="ControlStyle" TargetType="Button" />
                <SolidColorBrush x:Key="AccentBrush" Color="#FF123456" />
                """),
            option);

        Assert.DoesNotContain("AddDeferredResource", code, StringComparison.Ordinal);
        Assert.DoesNotContain("AddDeferredLiteralSolidColorBrush", code, StringComparison.Ordinal);
        Assert.Contains("new global::Jalium.UI.Style()", code, StringComparison.Ordinal);
        Assert.Contains("new global::Jalium.UI.Media.SolidColorBrush()", code, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    public void ApplicationDictionary_OptInDefersSafeResourcesAndCompilesAcrossAssemblies(string option)
    {
        var code = GenerateAndCompile(
            Dictionary(
                """
                <Style x:Key="BaseStyle" TargetType="Button">
                    <Setter Property="Padding" Value="8" />
                </Style>
                <SolidColorBrush x:Key="AccentBrush" Color="#FF123456" />
                <Style TargetType="Button" BasedOn="{StaticResource BaseStyle}">
                    <Setter Property="Template">
                        <ControlTemplate TargetType="Button">
                            <Border x:Name="TemplateRoot" />
                        </ControlTemplate>
                    </Setter>
                </Style>
                <TextBlock x:Key="EagerText" Text="Ready" />
                """),
            option);

        Assert.Equal(2, Count(code, "XamlBuilder.AddDeferredResource("));
        Assert.Contains(
            "XamlBuilder.AddDeferredResource(__target, \"BaseStyle\",",
            code,
            StringComparison.Ordinal);
        Assert.Contains(
            "XamlBuilder.AddDeferredResource(__target, typeof(global::Jalium.UI.Controls.Button),",
            code,
            StringComparison.Ordinal);
        Assert.Contains(
            "XamlBuilder.AddDeferredLiteralSolidColorBrush(__target, \"AccentBrush\", 0xFF123456u);",
            code,
            StringComparison.Ordinal);
        Assert.DoesNotContain("__target.AddDeferredLiteralSolidColorBrush", code, StringComparison.Ordinal);
        Assert.DoesNotContain("new global::Jalium.UI.Media.SolidColorBrush()", code, StringComparison.Ordinal);
        Assert.Contains("SetVisualTree(() =>", code, StringComparison.Ordinal);
        Assert.Contains("new global::Jalium.UI.Controls.TextBlock()", code, StringComparison.Ordinal);
    }

    [Fact]
    public void OptIn_PreservesUnsafeEntriesAndDerivedDictionaryConstruction()
    {
        const string source = """
            namespace GeneratedResources
            {
                public sealed class UserResource { }
                public sealed class CustomDictionary : global::Jalium.UI.ResourceDictionary { }
            }
            """;
        var code = GenerateAndCompile(
            Dictionary(
                """
                <Style x:Key="SafeStyle" TargetType="Button" />
                <Style x:Key="NamedStyle" x:Name="NamedStyleObject" TargetType="Button" />
                <Style x:Key="SharedStyle" x:Shared="False" TargetType="Button" />
                <Style x:Key="{x:Type Border}" TargetType="Border" />
                <Style x:Key="Duplicate" TargetType="Button" />
                <Style x:Key="Duplicate" TargetType="Button" />
                <SolidColorBrush x:Key="NamedBrush" x:Name="NamedBrushObject" Color="#FF123456" />
                <local:UserResource x:Key="UserResource" />
                <local:CustomDictionary x:Key="DerivedDictionary">
                    <Style x:Key="NestedStyle" TargetType="Button" />
                </local:CustomDictionary>
                """),
            "true",
            source);

        Assert.Equal(1, Count(code, "XamlBuilder.AddDeferredResource("));
        Assert.Contains(
            "XamlBuilder.AddDeferredResource(__target, \"SafeStyle\",",
            code,
            StringComparison.Ordinal);
        Assert.DoesNotContain("AddDeferredLiteralSolidColorBrush", code, StringComparison.Ordinal);
        Assert.Contains("new global::Jalium.UI.Media.SolidColorBrush()", code, StringComparison.Ordinal);
        Assert.Contains("new global::GeneratedResources.UserResource()", code, StringComparison.Ordinal);
        Assert.Contains("new global::GeneratedResources.CustomDictionary()", code, StringComparison.Ordinal);
    }

    [Fact]
    public void OptIn_DoesNotChangeCodeBehindComponents()
    {
        const string jalxaml = """
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                                x:Class="GeneratedResources.ComponentResources">
                <Style x:Key="ControlStyle" TargetType="Button" />
                <SolidColorBrush x:Key="AccentBrush" Color="#FF123456" />
            </ResourceDictionary>
            """;
        const string source = """
            namespace GeneratedResources
            {
                public partial class ComponentResources : global::Jalium.UI.ResourceDictionary { }
            }
            """;

        var code = GenerateAndCompile(jalxaml, "true", source);

        Assert.Contains("void InitializeComponent()", code, StringComparison.Ordinal);
        Assert.Contains("XamlTypeRegistry.RegisterComponentInitializer<ComponentResources>", code, StringComparison.Ordinal);
        Assert.Contains("static component => component.InitializeComponent()", code, StringComparison.Ordinal);
        Assert.DoesNotContain("AddDeferredResource", code, StringComparison.Ordinal);
        Assert.DoesNotContain("AddDeferredLiteralSolidColorBrush", code, StringComparison.Ordinal);
        Assert.Contains("new global::Jalium.UI.Style()", code, StringComparison.Ordinal);
        Assert.Contains("new global::Jalium.UI.Media.SolidColorBrush()", code, StringComparison.Ordinal);
    }

    [Fact]
    public void FrameworkTheme_DeferralRemainsEnabledWhenApplicationOptionIsFalse()
    {
        var code = GenerateAndCompile(
            Dictionary("<Style x:Key=\"ControlStyle\" TargetType=\"Button\" />"),
            "false",
            frameworkThemePath: true);

        Assert.Contains("XamlBuilder.AddDeferredResource(", code, StringComparison.Ordinal);
    }

    [Fact]
    public void ArrayElementType_EmitsNativeAotFactoryRegistration()
    {
        const string source = """
            namespace GeneratedResources
            {
                public sealed class ArrayElement
                {
                }
            }
            """;
        var code = GenerateAndCompile(
            Dictionary(
                """
                <x:Array x:Key="Items" Type="local:ArrayElement">
                    <local:ArrayElement />
                </x:Array>
                """),
            "false",
            source);

        Assert.Contains(
            "AotTypeRegistry.Register<global::GeneratedResources.ArrayElement>();",
            code,
            StringComparison.Ordinal);
        Assert.Contains(
            "new global::Jalium.UI.Markup.ArrayExtension()",
            code,
            StringComparison.Ordinal);
        Assert.Contains(
            ".Type = typeof(global::GeneratedResources.ArrayElement);",
            code,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public void RuntimeFallbacks_PreserveOnlyTheirMembersAcrossDeferredTemplateScopes(string option)
    {
        const string source = """
            namespace GeneratedResources
            {
                public enum ProbeMode { First, Second }
                public class ProbeBase : global::Jalium.UI.Controls.StackPanel
                {
                    public string Label { get; set; } = string.Empty;
                    public ProbeMode Mode { get; set; }
                    public ProbeCollection Entries { get; } = new();
                }
                public sealed class ProbePanel : ProbeBase { }
                public sealed class ProbeCollection : global::System.Collections.Generic.HashSet<global::Jalium.UI.UIElement>
                {
                    public new bool Add(global::Jalium.UI.UIElement item) => base.Add(item);
                }
                public static class ProbeAttached
                {
                    public static void SetWeight(global::Jalium.UI.UIElement target, double value) { }
                }
            }
            """;
        var code = GenerateAndCompile(
            Dictionary(
                """
                <Style TargetType="Button">
                    <Setter Property="Template">
                        <ControlTemplate TargetType="Button">
                            <local:ProbePanel Label="{StaticResource Caption}" Mode="{StaticResource Mode}"
                                              local:ProbeAttached.Weight="{StaticResource Weight}">
                                <local:ProbePanel.Entries>
                                    <TextBlock Text="{Binding Label}" FontSize="20" />
                                </local:ProbePanel.Entries>
                            </local:ProbePanel>
                        </ControlTemplate>
                    </Setter>
                </Style>
                <ItemsPanelTemplate x:Key="Panel" PanelType="Grid" />
                """), option, source);

        Assert.Contains("DynamicDependency(\"Label\", typeof(global::GeneratedResources.ProbeBase))", code, StringComparison.Ordinal);
        Assert.Contains("DynamicDependency(\"Mode\", typeof(global::GeneratedResources.ProbeBase))", code, StringComparison.Ordinal);
        Assert.Contains("DynamicDependency(\"Entries\", typeof(global::GeneratedResources.ProbeBase))", code, StringComparison.Ordinal);
        Assert.Contains("DynamicDependency(\"Add\", typeof(global::GeneratedResources.ProbeCollection))", code, StringComparison.Ordinal);
        Assert.Contains("DynamicDependency(\"SetWeight\", typeof(global::GeneratedResources.ProbeAttached))", code, StringComparison.Ordinal);
        Assert.Contains("DynamicDependency(\"First\", typeof(global::GeneratedResources.ProbeMode))", code, StringComparison.Ordinal);
        Assert.Contains("DynamicDependency(\"Second\", typeof(global::GeneratedResources.ProbeMode))", code, StringComparison.Ordinal);
        Assert.Contains("DynamicDependency(\"Text\", typeof(global::Jalium.UI.Controls.TextBlock))", code, StringComparison.Ordinal);
        Assert.Contains(".PanelType = typeof(global::Jalium.UI.Controls.Grid);", code, StringComparison.Ordinal);
        Assert.DoesNotContain("DynamicDependency(\"PanelType\"", code, StringComparison.Ordinal);
        Assert.DoesNotContain("DynamicDependency(\"FontSize\"", code, StringComparison.Ordinal);
        Assert.DoesNotContain("DynamicallyAccessedMemberTypes.PublicMethods", code, StringComparison.Ordinal);
        if (option == "true") Assert.Contains("__CreateDeferredStyle", code, StringComparison.Ordinal);
    }

    [Fact]
    public void StaticMember_InaccessibleReferencedOwnerFallsBackWhilePublicOwnerRemainsDirect()
    {
        var probe = CSharpCompilation.Create(
            "StaticMemberAccessibilityProbe",
            references: GetMetadataReferences(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var hiddenOwner = Assert.IsAssignableFrom<INamedTypeSymbol>(
            probe.GetTypeByMetadataName("Jalium.UI.Input.EditingCommands"));
        Assert.NotSame(probe.Assembly, hiddenOwner.ContainingAssembly);
        Assert.Equal(Accessibility.Internal, hiddenOwner.DeclaredAccessibility);
        Assert.False(probe.IsSymbolAccessibleWithin(hiddenOwner, probe.Assembly));
        var publicMember = Assert.Single(hiddenOwner.GetMembers("ToggleBold").OfType<IPropertySymbol>());
        Assert.Equal(Accessibility.Public, publicMember.DeclaredAccessibility);

        // Both owners live in the referenced framework assembly. The generated
        // application assembly has no friend access to its internal Input owner.
        var jalxaml = $$"""
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                                xmlns:hidden="clr-namespace:Jalium.UI.Input;assembly={{hiddenOwner.ContainingAssembly.Name}}"
                                xmlns:documents="clr-namespace:Jalium.UI.Documents;assembly={{hiddenOwner.ContainingAssembly.Name}}">
                <Button x:Key="HiddenCommand" Command="{x:Static hidden:EditingCommands.ToggleBold}" />
                <Button x:Key="PublicCommand" Command="{x:Static documents:EditingCommands.ToggleBold}" />
            </ResourceDictionary>
            """;

        var code = GenerateAndCompile(jalxaml, "true");

        Assert.DoesNotContain("global::Jalium.UI.Input.EditingCommands.ToggleBold", code, StringComparison.Ordinal);
        var fallback = Assert.Single(
            CSharpSyntaxTree.ParseText(code).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>(),
            invocation => invocation.Expression.ToString() == "global::Jalium.UI.Markup.XamlBuilder.SetProperty");
        Assert.Equal("Command", Assert.IsType<LiteralExpressionSyntax>(fallback.ArgumentList.Arguments[1].Expression).Token.ValueText);
        Assert.Equal("{x:Static hidden:EditingCommands.ToggleBold}",
            Assert.IsType<LiteralExpressionSyntax>(fallback.ArgumentList.Arguments[2].Expression).Token.ValueText);
        Assert.Contains(".Command = global::Jalium.UI.Documents.EditingCommands.ToggleBold;", code, StringComparison.Ordinal);
        Assert.Contains(
            $"DynamicallyAccessedMemberTypes.PublicProperties | global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicFields, \"Jalium.UI.Input.EditingCommands\", \"{hiddenOwner.ContainingAssembly.Identity.Name}\")",
            code,
            StringComparison.Ordinal);
        Assert.Contains(
            "DynamicallyAccessedMemberTypes.PublicProperties | global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicFields, typeof(global::Jalium.UI.Documents.EditingCommands))",
            code,
            StringComparison.Ordinal);
        Assert.Contains(
            "AotTypeRegistry.Register(typeof(global::Jalium.UI.Documents.EditingCommands));",
            code,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "AotTypeRegistry.Register(typeof(global::Jalium.UI.Input.EditingCommands));",
            code,
            StringComparison.Ordinal);
    }

    [Fact]
    public void StaticMember_DeferredSetterPinsOwnerMetadata()
    {
        const string expression = "{x:Static documents:EditingCommands.ToggleBold}";
        var probe = CSharpCompilation.Create(
            "DeferredStaticMemberProbe",
            references: GetMetadataReferences(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var owner = Assert.IsAssignableFrom<INamedTypeSymbol>(
            probe.GetTypeByMetadataName("Jalium.UI.Documents.EditingCommands"));
        var code = GenerateAndCompile(
            $$"""
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                                xmlns:documents="clr-namespace:Jalium.UI.Documents;assembly={{owner.ContainingAssembly.Identity.Name}}">
                <Style x:Key="CommandStyle" TargetType="Button">
                    <Setter Property="Command" Value="{x:Static documents:EditingCommands.ToggleBold}" />
                </Style>
            </ResourceDictionary>
            """,
            "true");

        Assert.Contains(expression, code, StringComparison.Ordinal);
        Assert.Contains(
            "DynamicallyAccessedMemberTypes.PublicProperties | global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicFields, typeof(global::Jalium.UI.Documents.EditingCommands))",
            code,
            StringComparison.Ordinal);
        Assert.Contains(
            "AotTypeRegistry.Register(typeof(global::Jalium.UI.Documents.EditingCommands));",
            code,
            StringComparison.Ordinal);
    }

    private static string Dictionary(string body) => $$"""
        <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                            xmlns:local="clr-namespace:GeneratedResources">
            {{body}}
        </ResourceDictionary>
        """;

    private static string GenerateAndCompile(
        string jalxaml,
        string? option,
        string source = "namespace GeneratedResources { internal sealed class Marker { } }",
        bool frameworkThemePath = false)
    {
        var projectDirectory = Path.Combine(
            Path.GetTempPath(),
            frameworkThemePath ? "Jalium.UI.Controls" : "JaliumApplicationResources");
        var additionalText = new InMemoryAdditionalText(
            Path.Combine(projectDirectory, "Themes", "ApplicationResources.jalxaml"),
            jalxaml);
        var globalOptions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["build_property.MSBuildProjectDirectory"] = projectDirectory,
            ["build_property.RootNamespace"] = "GeneratedResources",
        };
        if (option != null)
        {
            globalOptions["build_property.JalxamlDeferResourceConstruction"] = option;
        }

        var compilation = CSharpCompilation.Create(
            assemblyName: $"GeneratedResources_{Guid.NewGuid():N}",
            syntaxTrees: [CSharpSyntaxTree.ParseText(source)],
            references: GetMetadataReferences(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        IIncrementalGenerator generator = new JalxamlSourceGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [generator.AsSourceGenerator()],
            additionalTexts: [additionalText],
            optionsProvider: new TestAnalyzerConfigOptionsProvider(globalOptions));
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var outputCompilation,
            out var generatorDiagnostics);

        Assert.DoesNotContain(
            generatorDiagnostics,
            static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        // Compile against the real framework assemblies, not stubs in the generated
        // assembly. This catches accidentally emitting calls to internal runtime APIs.
        using var stream = new MemoryStream();
        var emitResult = outputCompilation.Emit(stream);
        Assert.True(
            emitResult.Success,
            string.Join(
                Environment.NewLine,
                emitResult.Diagnostics.Where(
                    static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));

        return driver.GetRunResult().Results
            .SelectMany(static result => result.GeneratedSources)
            .Single(static result => result.HintName != "__JaliumGeneratedAotMetadata.g.cs")
            .SourceText
            .ToString();
    }

    private static IEnumerable<MetadataReference> GetMetadataReferences()
    {
        var trustedPlatformAssemblies =
            (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
            ?? throw new InvalidOperationException("The runtime did not expose trusted platform assemblies.");
        var jaliumAssemblies = new[]
        {
            typeof(ResourceDictionary).Assembly.Location,
            typeof(Controls.Button).Assembly.Location,
            typeof(Markup.XamlBuildContext).Assembly.Location,
            typeof(Markup.XamlPrebuiltDictionaryRegistry).Assembly.Location,
            typeof(Markup.XamlTypeRegistry).Assembly.Location,
        };

        return trustedPlatformAssemblies
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(jaliumAssemblies)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(static path => MetadataReference.CreateFromFile(path));
    }

    private sealed class InMemoryAdditionalText(string path, string content) : AdditionalText
    {
        private readonly SourceText _text = SourceText.From(content);
        public override string Path { get; } = path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => _text;
    }

    private sealed class DictionaryAnalyzerConfigOptions(
        IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    }

    private sealed class TestAnalyzerConfigOptionsProvider(
        IReadOnlyDictionary<string, string> globalOptions) : AnalyzerConfigOptionsProvider
    {
        private static readonly AnalyzerConfigOptions Empty = new DictionaryAnalyzerConfigOptions(
            new Dictionary<string, string>(StringComparer.Ordinal));

        public override AnalyzerConfigOptions GlobalOptions { get; } = new DictionaryAnalyzerConfigOptions(globalOptions);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => Empty;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => Empty;
    }

    private static int Count(string value, string needle) =>
        value.Split(needle, StringSplitOptions.None).Length - 1;
}
