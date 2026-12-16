using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Jalium.UI.Controls.Themes;
using Jalium.UI.Markup;

namespace Jalium.UI.Tests;

public sealed class XamlBuilderAotContractTests
{
    [Theory]
    [InlineData(nameof(XamlBuilder.SetProperty), nameof(XamlBuilder.SetPropertyImpl))]
    [InlineData(nameof(XamlBuilder.SetAttachedProperty), nameof(XamlBuilder.SetAttachedPropertyImpl))]
    [InlineData(nameof(XamlBuilder.AddChild), nameof(XamlBuilder.AddChildImpl))]
    [InlineData(nameof(XamlBuilder.ApplyPropertyElementChild), nameof(XamlBuilder.ApplyPropertyElementChildImpl))]
    [InlineData(nameof(XamlBuilder.ApplyXDirective), nameof(XamlBuilder.ApplyXDirectiveImpl))]
    [InlineData(nameof(XamlBuilder.SetContentText), nameof(XamlBuilder.SetContentTextImpl))]
    [InlineData(nameof(XamlBuilder.SetStaticResource), nameof(XamlBuilder.SetStaticResourceImpl))]
    [InlineData(nameof(XamlBuilder.SetDynamicResource), nameof(XamlBuilder.SetDynamicResourceImpl))]
    [InlineData(nameof(XamlBuilder.SetTemplateBinding), nameof(XamlBuilder.SetTemplateBindingImpl))]
    [InlineData(nameof(XamlBuilder.SetCompiledBinding), nameof(XamlBuilder.SetCompiledBindingImpl))]
    [InlineData(nameof(XamlBuilder.SetCompiledAttachedBinding), nameof(XamlBuilder.SetCompiledAttachedBindingImpl))]
    [InlineData(nameof(XamlBuilder.SetCompiledDependencyPropertyBinding), nameof(XamlBuilder.SetCompiledDependencyPropertyBindingImpl))]
    [InlineData(nameof(XamlBuilder.SetRazorBinding), nameof(XamlBuilder.SetRazorBindingImpl))]
    [InlineData(nameof(XamlBuilder.SetContentRazorBinding), nameof(XamlBuilder.SetContentRazorBindingImpl))]
    [InlineData(nameof(XamlBuilder.SetRazorIfVisibility), nameof(XamlBuilder.SetRazorIfVisibilityImpl))]
    public void DynamicCallbackAccess_CannotBypassThePublicMetadataContract(string method, string callback)
    {
        AssertRegistrationContract(typeof(XamlBuilder).GetMethod(method)!);
        var property = typeof(XamlBuilder).GetProperty(callback)!;
        AssertRegistrationContract(property.GetMethod!);
        // Installing a callback does not execute its runtime member accesses.
        Assert.Null(property.SetMethod!.GetCustomAttribute<RequiresUnreferencedCodeAttribute>());
    }

    [Theory]
    [InlineData(nameof(XamlBuilder.BeginComponent))]
    [InlineData(nameof(XamlBuilder.BeginTemplate))]
    [InlineData(nameof(XamlBuilder.CreateTemplateContext))]
    [InlineData(nameof(XamlBuilder.EndComponent))]
    [InlineData(nameof(XamlBuilder.GetNamed))]
    [InlineData(nameof(XamlBuilder.SetGridRow))]
    [InlineData(nameof(XamlBuilder.AddDeferredResource))]
    public void ScopeAndTypedOperations_DoNotDemandUnrelatedReflectionMetadata(string method)
        => Assert.Null(typeof(XamlBuilder).GetMethod(method)!.GetCustomAttribute<RequiresUnreferencedCodeAttribute>());

    [Fact]
    public void RawResourceLoaderGetters_ExposeTheirDynamicContract()
    {
        Assert.NotNull(typeof(ThemeManager).GetProperty(nameof(ThemeManager.XamlLoader))!
            .GetMethod!.GetCustomAttribute<RequiresUnreferencedCodeAttribute>());
        AssertRegistrationContract(typeof(ResourceDictionary).GetProperty(nameof(ResourceDictionary.SourceLoader))!.GetMethod!);
        // Source is URI bookkeeping; parsing is performed by the annotated loader.
        Assert.Null(typeof(ResourceDictionary).GetProperty(nameof(ResourceDictionary.Source))!
            .SetMethod!.GetCustomAttribute<RequiresUnreferencedCodeAttribute>());
    }

    private static void AssertRegistrationContract(MethodInfo method)
    {
        var contract = Assert.IsType<RequiresUnreferencedCodeAttribute>(
            method.GetCustomAttribute<RequiresUnreferencedCodeAttribute>());
        Assert.Contains("RegisterType", contract.Message, StringComparison.Ordinal);
    }
}
