using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using Jalium.UI.Controls;
using Jalium.UI.Data;
using Jalium.UI.Styling;

namespace Jalium.UI.Markup;

public static partial class HotReloadRuntime
{
    // The name scope also contains names registered at run time. Only change
    // names we received from the original reader or generated builder.
    private static readonly ConditionalWeakTable<FrameworkElement, Dictionary<string, object>> DeclaredNames = new();

    internal static void RecordNames(FrameworkElement root, Dictionary<string, object> names)
        => DeclaredNames.AddOrUpdate(root, names);

    private static bool CanReuseChild(object target, object incoming)
        => target.GetType() == incoming.GetType() &&
           (target is not FrameworkElement left || incoming is not FrameworkElement right ||
            string.Equals(left.Name, right.Name, StringComparison.Ordinal));

    private static void ValidateNames(FrameworkElement target, FrameworkElement source)
    {
        if (!DeclaredNames.TryGetValue(source, out var names)) return;
        DeclaredNames.TryGetValue(target, out var previous);
        var scope = NameScope.GetNameScope(target);
        foreach (var name in names.Keys)
            if (scope?.FindName(name) is { } existing && !ReferenceEquals(previous?.GetValueOrDefault(name), existing))
                throw new XamlParseException($"The name '{name}' is already registered by this view.");
    }

    [RequiresUnreferencedCode("Updates code-behind references to named elements after structural changes.")]
    private static void RemapNames(FrameworkElement root, FrameworkElement source, PatchCounters counters)
    {
        DeclaredNames.TryGetValue(root, out var previous);
        DeclaredNames.TryGetValue(source, out var incoming);
        if (previous == null && incoming == null) return;
        var next = new Dictionary<string, object>(StringComparer.Ordinal);
        if (incoming != null)
        {
            if (previous != null)
            {
                foreach (var (name, element) in incoming)
                {
                    if (counters.Matched.ContainsKey(element) || element is not FrameworkElement added ||
                        previous.GetValueOrDefault(name) is not FrameworkElement original || ReferenceEquals(original, root)
                        || !CanReuseChild(original, added)) continue;
                    TryMoveNamedChild(original, added, counters);
                }
            }
            foreach (var (name, element) in incoming)
                next[name] = counters.Matched.GetValueOrDefault(element, element);
        }

        var scope = NameScope.GetNameScope(root);
        if (previous != null)
        {
            foreach (var (name, old) in previous)
            {
                if (ReferenceEquals(next.GetValueOrDefault(name), old)) continue;
                if (ReferenceEquals(scope?.FindName(name), old)) scope!.UnregisterName(name);
                UpdateMember(root, name, old, next.GetValueOrDefault(name));
            }
        }
        foreach (var (name, item) in next)
            if (previous?.ContainsKey(name) != true) UpdateMember(root, name, null, item);
        XamlBuildScope.RegisterNames(root, next);
        if (next.Count == 0) DeclaredNames.Remove(root);
        foreach (var target in counters.Matched.Values.OfType<DependencyObject>())
            foreach (var expression in target.GetBindingExpressionsInternal())
                if (expression is BindingExpression { ParentBinding.ElementName.Length: > 0 }) expression.UpdateTarget();
    }

    [RequiresUnreferencedCode("Updates a previously wired code-behind field or property.")]
    private static void UpdateMember(FrameworkElement root, string name, object? old, object? value)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = root.GetType();
        var field = type.GetField(name, flags) ?? type.GetField("_" + name, flags);
        if (field != null && !field.IsInitOnly && !field.FieldType.IsValueType &&
            ReferenceEquals(field.GetValue(root), old) && (old != null || field.FieldType.IsInstanceOfType(value)))
        {
            field.SetValue(root, field.FieldType.IsInstanceOfType(value) ? value : null);
            return;
        }
        var property = type.GetProperty(name, flags);
        if (property is { CanRead: true, CanWrite: true } && !property.PropertyType.IsValueType &&
            property.GetIndexParameters().Length == 0 && ReferenceEquals(property.GetValue(root), old) &&
            (old != null || property.PropertyType.IsInstanceOfType(value)))
            property.SetValue(root, property.PropertyType.IsInstanceOfType(value) ? value : null);
    }

    [RequiresUnreferencedCode("Moves a named child into its new container and applies the subtree patch.")]
    private static void TryMoveNamedChild(FrameworkElement original, FrameworkElement added, PatchCounters counters)
    {
        // Reparenting occurs after sibling matching, so a removed old container
        // cannot clear the moved child later in the same pass.
        var parent = added.Parent ?? added.VisualParent as FrameworkElement;
        if (parent == null) return;
        for (var node = parent as FrameworkElement; node != null; node = (node.Parent ?? node.VisualParent) as FrameworkElement)
            if (ReferenceEquals(node, original)) return;
        if (FindSlot(parent, added) is not { } replace) return;
        var earlier = original.Parent ?? original.VisualParent as FrameworkElement;
        if (earlier != null)
        {
            if (FindSlot(earlier, original) is not { } remove) return;
            remove(null);
        }
        ApplyElementPatch(original, added, counters);
        replace(original);

        static Action<FrameworkElement?>? FindSlot(object owner, FrameworkElement child)
        {
            if (owner is Panel panel && panel.Children.Contains(child))
                return element =>
                {
                    int index = panel.Children.IndexOf(child);
                    panel.Children.RemoveAt(index);
                    if (element != null) panel.Children.Insert(index, element);
                };
            if (owner is Border border && ReferenceEquals(border.Child, child)) return element => border.Child = element;
            if (owner is Decorator decorator && ReferenceEquals(decorator.Child, child)) return element => decorator.Child = element;
            if (owner is ContentControl content && ReferenceEquals(content.Content, child)) return element => content.Content = element;
            return null;
        }
    }

    private static bool IsSameLiteral(DependencyObject target, DependencyObject source, string property)
    {
        foreach (var attr in CssXmlIdentity.GetAuthoredAttributes(source))
        {
            if (attr.Name.LocalName != property || attr.OwnerType != null ||
                attr.Value.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal)) continue;
            foreach (var old in CssXmlIdentity.GetAuthoredAttributes(target))
                if (old == attr) return true;
        }
        return false;
    }

    private static void UpdateAttributeMetadata(FrameworkElement target, FrameworkElement source)
    {
        var name = CssXmlIdentity.Name(source);
        var incoming = CssXmlIdentity.GetAuthoredAttributes(source);
        if (CssXmlIdentity.Name(target) == name && incoming.AsSpan().SequenceEqual(
            CssXmlIdentity.GetAuthoredAttributes(target).AsSpan())) return;
        CssXmlIdentity.Set(target, name.NamespaceUri, name.LocalName, resetAttributes: true);
        foreach (var attr in incoming)
            CssXmlIdentity.RecordAttribute(target, attr.Name.NamespaceUri, attr.Name.LocalName, attr.Value, attr.OwnerType);
    }

    private static HashSet<DependencyProperty> AuthoredProperties(DependencyObject target)
    {
        var properties = new HashSet<DependencyProperty>();
        foreach (var attr in CssXmlIdentity.GetAuthoredAttributes(target))
        {
            string name = attr.Name.LocalName;
            if (attr.OwnerType != null) name = name[(name.LastIndexOf('.') + 1)..];
            if (DependencyProperty.FromName(attr.OwnerType ?? target.GetType(), name) is { } property)
                properties.Add(property);
        }
        return properties;
    }
}
