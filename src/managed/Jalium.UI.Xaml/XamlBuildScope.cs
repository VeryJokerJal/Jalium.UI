using System.Reflection;

namespace Jalium.UI.Markup;

/// <summary>
/// Shared scope operations for compiled and streamed XAML. These operations use
/// explicit objects and name dictionaries; they do not inspect CLR members.
/// Keep them outside XamlReader's reflective loading contract.
/// </summary>
internal static class XamlBuildScope
{
    internal static XamlParserContext Create(object? component, Uri? baseUri, Assembly? sourceAssembly)
    {
        var context = new XamlParserContext
        {
            BaseUri = baseUri,
            SourceAssembly = sourceAssembly,
            CodeBehindInstance = component,
        };
        AddInheritedAmbientResources(context);
        return context;
    }

    internal static void AddInheritedAmbientResources(XamlParserContext context)
    {
        if (TemplateAmbientResourceContext.Current is not { } ambient) return;
        for (var index = ambient.Count - 1; index >= 0; index--)
            context.PushParent(ambient[index]);
    }

    internal static void RegisterNames(object root, Dictionary<string, object> namedElements)
    {
        if (root is not DependencyObject dependencyObject || namedElements.Count == 0)
            return;

        if (root is FrameworkElement elementRoot) HotReloadRuntime.RecordNames(elementRoot, namedElements);
        var nameScope = NameScope.GetNameScope(dependencyObject);
        if (nameScope is null)
        {
            nameScope = new NameScope();
            NameScope.SetNameScope(dependencyObject, nameScope);
        }

        foreach (var (name, element) in namedElements)
        {
            var existing = nameScope.FindName(name);
            if (ReferenceEquals(existing, element)) continue;
            if (existing is not null) nameScope.UnregisterName(name);
            nameScope.RegisterName(name, element);
        }
    }
}
