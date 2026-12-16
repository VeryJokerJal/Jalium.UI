using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Jalium.UI.Controls;
using Jalium.UI.Navigation;

namespace Jalium.UI.Tests;

public sealed class XamlUriAotContractTests
{
    [Theory]
    [InlineData(typeof(Application), nameof(Application.StartupUri))]
    [InlineData(typeof(Frame), nameof(Frame.Source))]
    [InlineData(typeof(NavigationWindow), nameof(NavigationWindow.Source))]
    [InlineData(typeof(NavigationService), nameof(NavigationService.Source))]
    [InlineData(typeof(JournalEntry), nameof(JournalEntry.Source))]
    public void UriInputsDeclareTheRuntimeMetadataRequirement(Type owner, string propertyName)
    {
        var property = owner.GetProperty(propertyName)!;
        var contract = property.SetMethod!.GetCustomAttribute<RequiresUnreferencedCodeAttribute>();
        Assert.NotNull(contract);
        Assert.Contains("RegisterType", contract.Message, StringComparison.Ordinal);
        Assert.Null(property.GetMethod!.GetCustomAttribute<RequiresUnreferencedCodeAttribute>());
    }

    [Theory]
    [InlineData(typeof(Frame))]
    [InlineData(typeof(NavigationWindow))]
    [InlineData(typeof(NavigationService))]
    public void UriNavigationDeclaresItsContractWhileObjectNavigationStaysTyped(Type owner)
    {
        var methods = owner.GetMethods().Where(static method => method.Name == "Navigate").ToArray();
        var uriMethods = methods.Where(static method => method.GetParameters()[0].ParameterType == typeof(Uri)).ToArray();
        var objectMethods = methods.Where(static method => method.GetParameters()[0].ParameterType == typeof(object)).ToArray();
        Assert.NotEmpty(uriMethods);
        Assert.NotEmpty(objectMethods);
        Assert.All(uriMethods, static method => Assert.NotNull(method.GetCustomAttribute<RequiresUnreferencedCodeAttribute>()));
        Assert.All(objectMethods, static method => Assert.Null(method.GetCustomAttribute<RequiresUnreferencedCodeAttribute>()));
    }

    [Fact]
    public void ComponentLoadingDeclaresItsFallbackWithoutMarkingTheApplicationLoop()
    {
        var methods = typeof(Application).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance);
        Assert.All(methods.Where(static method => method.Name == nameof(Application.LoadComponent)),
            static method => Assert.NotNull(method.GetCustomAttribute<RequiresUnreferencedCodeAttribute>()));
        Assert.All(methods.Where(static method => method.Name == nameof(Application.Run)),
            static method => Assert.Null(method.GetCustomAttribute<RequiresUnreferencedCodeAttribute>()));
    }

    [Theory]
    [InlineData("StartupObjectLoader", "GeneratedStartupObjectLoader")]
    [InlineData("ComponentLoader", "GeneratedComponentLoader")]
    [InlineData("ComponentObjectLoader", "GeneratedComponentObjectLoader")]
    public void RawCallbacksCannotBypassTheContractAndGeneratedCallbacksAreSeparate(string raw, string generated)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var rawGetter = typeof(Application).GetProperty(raw, flags)!.GetMethod!;
        var generatedGetter = typeof(Application).GetProperty(generated, flags)!.GetMethod!;
        Assert.NotNull(rawGetter.GetCustomAttribute<RequiresUnreferencedCodeAttribute>());
        Assert.Null(generatedGetter.GetCustomAttribute<RequiresUnreferencedCodeAttribute>());
    }
}
