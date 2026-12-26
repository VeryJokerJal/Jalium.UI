using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Jalium.UI.Markup;

/// <summary>
/// Wires the runtime implementation behind <see cref="XamlBuilder"/> (which lives in
/// <c>Jalium.UI.Core</c> as a delegate trampoline) onto the actual <c>XamlReader</c>
/// internals. The delegate registration runs in a <c>[ModuleInitializer]</c> so the
/// links exist before any <c>InitializeComponent</c> on a SG-generated codebehind has
/// a chance to run.
/// </summary>
internal static class XamlBuilderInitializer
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "Jalium.UI.Xaml is the canonical XAML implementation; its ModuleInitializer is the documented integration point.")]
    public static void Register()
    {
        XamlBuilder.BeginComponentImpl = static (component, baseUri, sourceAssembly) =>
        {
            sourceAssembly ??= component.GetType().Assembly;
            var inner = XamlBuildScope.Create(component, baseUri, sourceAssembly);
            return new XamlBuildContext(inner);
        };

        XamlBuilder.CreateTemplateContextImpl = static context =>
        {
            var source = CtxOf(context);
            return new XamlBuildContext(new XamlParserContext
            {
                BaseUri = source.BaseUri,
                SourceAssembly = source.SourceAssembly,
                CodeBehindInstance = source.CodeBehindInstance,
                ParentResourceDictionary = source.ParentResourceDictionary,
                DesignerOptions = source.DesignerOptions,
                IsRestrictive = source.IsRestrictive,
            });
        };

        XamlBuilder.BeginTemplateImpl = static context =>
        {
            var parent = CtxOf(context);
            var inner = XamlBuildScope.Create(parent.CodeBehindInstance, parent.BaseUri, parent.SourceAssembly);
            inner.DesignerOptions = parent.DesignerOptions;
            inner.IsRestrictive = parent.IsRestrictive;
            inner.ParentResourceDictionary = parent.ParentResourceDictionary;
            return new XamlBuildContext(inner);
        };

        XamlBuilder.PushParentImpl = static (parent, ctx) =>
        {
            CtxOf(ctx).PushParent(parent);
        };

        XamlBuilder.PopParentImpl = static ctx =>
        {
            CtxOf(ctx).PopParent();
        };

        XamlBuilder.SetPropertyImpl = SetProperty;
        XamlBuilder.SetAttachedPropertyImpl = SetAttachedProperty;
        XamlBuilder.AddChildImpl = AddChild;
        XamlBuilder.ApplyPropertyElementChildImpl = ApplyPropertyElementChild;
        XamlBuilder.ApplyXDirectiveImpl = ApplyXDirective;

        XamlBuilder.EndComponentImpl = static (root, ctx, namedElementsOut) =>
        {
            var inner = CtxOf(ctx);
            XamlBuildScope.RegisterNames(root, inner.NamedElements);
            if (namedElementsOut != null)
            {
                foreach (var pair in inner.NamedElements)
                {
                    namedElementsOut[pair.Key] = pair.Value;
                }
            }

            var component = inner.CodeBehindInstance ?? root;
            HotReloadRuntime.RegisterComponent(component, inner.BaseUri, inner.SourceAssembly);
        };

        XamlBuilder.GetNamedImpl = static (name, ctx) =>
        {
            return CtxOf(ctx).NamedElements.TryGetValue(name, out var value) ? value : null;
        };

        XamlBuilder.SetContentTextImpl = SetContentText;
        XamlBuilder.SetStaticResourceImpl = SetStaticResource;
        XamlBuilder.SetDynamicResourceImpl = SetDynamicResource;
        XamlBuilder.SetTemplateBindingImpl = SetTemplateBinding;

        XamlBuilder.SetRazorBindingImpl = static (target, propertyName, expression, dependencies, ctx) =>
        {
            RazorBindingEngine.ApplySgLoweredExpression(target, propertyName, expression, dependencies, CtxOf(ctx));
        };

        XamlBuilder.SetContentRazorBindingImpl = static (target, expression, dependencies, ctx) =>
        {
            RazorBindingEngine.ApplySgLoweredContentExpression(target, expression, dependencies, CtxOf(ctx));
        };

        XamlBuilder.SetRazorIfVisibilityImpl = static (child, condition, dependencies, ctx) =>
        {
            RazorBindingEngine.ApplySgLoweredIfVisibility(child, condition, dependencies, CtxOf(ctx));
        };

        XamlBuilder.RegisterRazorSectionImpl = static (name, factory) =>
        {
            RazorExpressionRegistry.RegisterSectionFactory(name, factory);
        };

        XamlBuilder.SetCompiledBindingImpl = SetCompiledBinding;
        XamlBuilder.SetCompiledAttachedBindingImpl = SetCompiledAttachedBinding;
        XamlBuilder.SetCompiledDependencyPropertyBindingImpl = SetCompiledDependencyPropertyBinding;
    }

    // Keep each delegate boundary in a named method: both the compiler analyzer
    // and Native AOT then observe the same narrow, documented public contract.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Implements the RequiresUnreferencedCode contract on XamlBuilder.SetProperty and its callback getter. Generated callers preserve exact fallback members; dynamic callers must register runtime metadata.")]
    private static object SetProperty(object instance, string propertyName, object? value, XamlBuildContext ctx)
        // ResourceDictionary.Source can replace the instance; generated callers
        // must retain that returned reference.
        => XamlReader.BuilderSetProperty(instance, propertyName, value, CtxOf(ctx));

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Implements the RequiresUnreferencedCode contract on XamlBuilder.SetAttachedProperty and its callback getter. Generated callers preserve exact fallback members; dynamic callers must register runtime metadata.")]
    private static void SetAttachedProperty(object instance, string ownerTypeName, string propertyName, string value, XamlBuildContext ctx, string elementNamespaceUri)
        => XamlReader.BuilderSetAttachedProperty(instance, ownerTypeName, propertyName, value, CtxOf(ctx), elementNamespaceUri);

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Implements the RequiresUnreferencedCode contract on XamlBuilder.AddChild and its callback getter. Generated callers preserve exact fallback members; dynamic callers must register runtime metadata.")]
    private static void AddChild(object parent, object child, XamlBuildContext ctx, string? resourceKey)
        => XamlReader.BuilderAddChild(parent, child, CtxOf(ctx), resourceKey);

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Implements the RequiresUnreferencedCode contract on XamlBuilder.ApplyPropertyElementChild and its callback getter. Generated callers preserve exact fallback members; dynamic callers must register runtime metadata.")]
    private static void ApplyPropertyElementChild(object parent, string propertyName, object? child, XamlBuildContext ctx, string? resourceKey)
        => XamlReader.BuilderApplyPropertyElementChild(parent, propertyName, child, CtxOf(ctx), resourceKey);

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Implements the RequiresUnreferencedCode contract on XamlBuilder.ApplyXDirective and its callback getter. Generated callers preserve exact fallback members; dynamic callers must register runtime metadata.")]
    private static void ApplyXDirective(object instance, string directive, string value, XamlBuildContext ctx)
        => XamlReader.BuilderApplyXDirective(instance, directive, value, CtxOf(ctx));

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Implements the RequiresUnreferencedCode contract on XamlBuilder.SetContentText and its callback getter. Generated callers preserve exact fallback members; dynamic callers must register runtime metadata.")]
    private static object SetContentText(object instance, string text, XamlBuildContext ctx)
        // Type converters may produce a new boxed value for shorthand content.
        => XamlReader.BuilderSetContentText(instance, text, CtxOf(ctx));

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Implements the RequiresUnreferencedCode contract on XamlBuilder.SetStaticResource and its callback getter. Generated callers preserve exact fallback members; dynamic callers must register runtime metadata.")]
    private static void SetStaticResource(object target, string propertyName, string key, XamlBuildContext ctx)
        => XamlReader.BuilderSetStaticResource(target, propertyName, key, CtxOf(ctx));

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Implements the RequiresUnreferencedCode contract on XamlBuilder.SetDynamicResource and its callback getter. Generated callers preserve exact fallback members; dynamic callers must register runtime metadata.")]
    private static void SetDynamicResource(object target, string propertyName, string key, XamlBuildContext ctx)
        => XamlReader.BuilderSetDynamicResource(target, propertyName, key, CtxOf(ctx));

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Implements the RequiresUnreferencedCode contract on XamlBuilder.SetTemplateBinding and its callback getter. Generated callers preserve exact fallback members; dynamic callers must register runtime metadata.")]
    private static void SetTemplateBinding(object target, string propertyName, string sourcePropertyName, XamlBuildContext ctx)
        => XamlReader.BuilderSetTemplateBinding(target, propertyName, sourcePropertyName, CtxOf(ctx));

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Implements the RequiresUnreferencedCode contract on XamlBuilder.SetCompiledBinding and its callback getter. Generated callers preserve exact fallback members; dynamic callers must register runtime metadata.")]
    private static void SetCompiledBinding(object target, string propertyName, string? positionalPath, string[] names, string[] values, XamlBuildContext ctx)
        => XamlReader.BuilderApplyCompiledBinding(target, propertyName, positionalPath, names, values, CtxOf(ctx));

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Implements the RequiresUnreferencedCode contract on XamlBuilder.SetCompiledAttachedBinding and its callback getter. Generated callers preserve exact fallback members; dynamic callers must register runtime metadata.")]
    private static void SetCompiledAttachedBinding(object target, string ownerTypeName, string propertyName, string? positionalPath, string[] names, string[] values, XamlBuildContext ctx, string elementNamespaceUri)
        => XamlReader.BuilderApplyCompiledAttachedBinding(target, ownerTypeName, propertyName, positionalPath, names, values, CtxOf(ctx), elementNamespaceUri);

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Implements the RequiresUnreferencedCode contract on XamlBuilder.SetCompiledDependencyPropertyBinding and its callback getter. Generated callers preserve exact fallback members; dynamic callers must register runtime metadata.")]
    private static void SetCompiledDependencyPropertyBinding(object target, DependencyProperty property, string? positionalPath, string[] names, string[] values, XamlBuildContext ctx)
        => XamlReader.BuilderApplyCompiledDependencyPropertyBinding(target, property, positionalPath, names, values, CtxOf(ctx));

    /// <summary>
    /// Cast the opaque <see cref="XamlBuildContext.Inner"/> back into the internal parser
    /// context. The contract is enforced by <see cref="XamlBuilder.BeginComponent"/> only
    /// returning contexts created via <see cref="XamlBuildScope.Create"/>.
    /// </summary>
    private static XamlParserContext CtxOf(XamlBuildContext ctx)
    {
        if (ctx.Inner is XamlParserContext inner)
        {
            inner.CompiledMarkupNamespaces = ctx.NamespaceMappings;
            return inner;
        }
        throw new InvalidOperationException("XamlBuildContext was not produced by Jalium.UI.Xaml.");
    }
}
