using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Jalium.UI.Markup;

namespace Jalium.UI.Styling;

internal readonly record struct CssExpandedName(string NamespaceUri,string LocalName);
internal sealed record CssDesignerContext(bool EnableCss, Uri? BaseUri);

/// <summary>Records the markup identity used by CSS selectors on framework elements.</summary>
internal static class CssXmlIdentity
{
    internal readonly record struct Attribute(CssExpandedName Name, string Value, Type? OwnerType);

    internal sealed class Metadata(CssExpandedName name)
    {
        internal CssExpandedName Name = name;
        internal Assembly? SourceAssembly;
        private Attribute[]? _attributes;
        private int _attributeCount;

        internal ArraySegment<Attribute> Attributes => _attributes is null
            ? ArraySegment<Attribute>.Empty
            : new(_attributes, 0, _attributeCount);

        internal bool ClearAttributes()
        {
            if (_attributeCount == 0) return false;
            _attributes = null;
            _attributeCount = 0;
            return true;
        }

        internal bool RecordAttribute(Attribute attribute)
        {
            // Markup nodes typically have only a few attributes. Store their
            // names and values together and keep the authored order.
            if (_attributes is { } entries)
            {
                for (int i = 0; i < _attributeCount; i++)
                {
                    if (entries[i].Name != attribute.Name) continue;
                    if (entries[i] == attribute) return false;
                    entries[i] = attribute;
                    return true;
                }

                if (_attributeCount == entries.Length)
                    Array.Resize(ref _attributes, entries.Length * 2);
            }
            else
            {
                _attributes = new Attribute[4];
            }

            _attributes![_attributeCount++] = attribute;
            return true;
        }
    }
    private static readonly ConditionalWeakTable<Type,Metadata> s_defaults=new();
    private static readonly ConditionalWeakTable<object,CssDesignerContext> s_designerContexts=new();

    private static Metadata? ReadMetadata(DependencyObject target) => target switch
    {
        FrameworkElement element => Volatile.Read(ref element.CssMarkupMetadata),
        FrameworkContentElement content => Volatile.Read(ref content.CssMarkupMetadata),
        _ => null
    };

    private static Metadata GetOrCreateMetadata(DependencyObject target)
        => target is FrameworkElement element
            ? GetOrCreateMetadata(ref element.CssMarkupMetadata, target.GetType())
            : GetOrCreateMetadata(ref ((FrameworkContentElement)target).CssMarkupMetadata, target.GetType());

    private static Metadata GetOrCreateMetadata(ref Metadata? storage, Type type)
    {
        var metadata = Volatile.Read(ref storage);
        if (metadata is not null) return metadata;

        var created = new Metadata(Default(type));
        return Interlocked.CompareExchange(ref storage, created, null) ?? created;
    }

    internal static CssDesignerContext? DesignerContext(object instance)
        => s_designerContexts.TryGetValue(instance, out var context) ? context : null;

    internal static void RecordDesignerContext(object instance, bool enableCss, Uri? baseUri)
    {
        if (instance is not (DependencyObject or ResourceDictionary)) return;
        s_designerContexts.GetValue(instance, _ => new(enableCss, baseUri));
    }

    internal static CssExpandedName Name(DependencyObject target)
        => ReadMetadata(target)?.Name ?? Default(target.GetType());

    internal static Assembly? SourceAssembly(DependencyObject target)
        => ReadMetadata(target)?.SourceAssembly;

    internal static void RecordSourceAssembly(object instance, Assembly? sourceAssembly)
    {
        if (sourceAssembly is null || instance is not DependencyObject target ||
            target is not (FrameworkElement or FrameworkContentElement)) return;
        // Ambient parent stacks also contain already-created elements. Keep their
        // original declaration assembly when a library's resource context visits them.
        GetOrCreateMetadata(target).SourceAssembly ??= sourceAssembly;
    }

    private static CssExpandedName Default(Type type) => s_defaults.GetValue(type,static type=>new(new(
        type.Assembly==typeof(FrameworkElement).Assembly ? JalxamlNamespaces.Presentation
            : "clr-namespace:"+(type.Namespace??string.Empty)+";assembly="+type.Assembly.GetName().Name,
        type.Name))).Name;

    internal static void Set(object instance,string namespaceUri,string localName,bool resetAttributes=false)
    {
        if(instance is not DependencyObject target || target is not (FrameworkElement or FrameworkContentElement)) return;
        var name=new CssExpandedName(namespaceUri,localName);
        var metadata=GetOrCreateMetadata(target);
        var cleared=resetAttributes && metadata.ClearAttributes();
        if(metadata.Name==name && !cleared) return;
        metadata.Name=name;
        if(CssEngine.IsActive) CssEngine.InvalidateSelectorDependents(CssNode.Get(target));
    }

    internal static void RecordAttribute(object instance,string namespaceUri,string localName,string value,Type? ownerType=null)
    {
        if(instance is not DependencyObject target || target is not (FrameworkElement or FrameworkContentElement)) return;
        var metadata=GetOrCreateMetadata(target);
        if (!metadata.RecordAttribute(new(new(namespaceUri, localName), value, ownerType))) return;
        if(CssEngine.IsActive) CssEngine.InvalidateSelectorDependents(CssNode.Get(target));
    }

    internal static ArraySegment<Attribute> GetAuthoredAttributes(DependencyObject target)
        => ReadMetadata(target)?.Attributes ?? ArraySegment<Attribute>.Empty;

    internal static bool HasQualifiedAttribute(DependencyObject target, string localName)
    {
        bool found = false;
        foreach (var attribute in GetAuthoredAttributes(target))
        {
            if (attribute.Name.LocalName != localName) continue;
            if (attribute.Name.NamespaceUri.Length == 0) return false;
            found = true;
        }
        return found;
    }

    internal static (string? Value, string? Property) ReadAttribute(
        DependencyObject target, string localName, Attribute attribute)
    {
        var name = localName;
        var owner = attribute.OwnerType ?? target.GetType();
        if (localName.IndexOf('.') is var dot && dot >= 0)
        {
            name = localName[(dot + 1)..];
            if (attribute.OwnerType is null) owner = TypeResolver.ResolveTypeByName?.Invoke(localName[..dot]) ?? owner;
        }

        var property = CssDependencyPropertyLookup.Find(owner, name);
        if (property is null) return (attribute.Value, null);

        // A template declaration keeps its binding and value in the
        // parent-template layer. It is still an authored XML attribute;
        // CSS-origin values alone must not make an attribute appear.
        bool authored = target.HasLocalValue(property) ||
            target.TryGetLayerValue(property, DependencyObject.LayerValueSource.ParentTemplate, out _) ||
            target.TryGetLayerValue(property, DependencyObject.LayerValueSource.ParentTemplateTrigger, out _);
        var value = authored ? Convert.ToString(target.GetValue(property), CultureInfo.InvariantCulture) : null;
        return (value, property.Name);
    }

    internal static IEnumerable<(CssExpandedName Name, string? Value, string? Property)> Attributes(
        DependencyObject target, string? namespaceUri, string localName)
    {
        if (target is CssXmlElement xml)
        {
            foreach (var attribute in xml.Attributes(namespaceUri, localName))
                yield return (attribute.Name, attribute.Value, null);
            yield break;
        }

        foreach (var attribute in GetAuthoredAttributes(target))
        {
            var name = attribute.Name;
            if (name.LocalName != localName || namespaceUri is not null && name.NamespaceUri != namespaceUri) continue;
            var (value, property) = ReadAttribute(target, localName, attribute);
            yield return (name, value, property);
        }
    }
}
