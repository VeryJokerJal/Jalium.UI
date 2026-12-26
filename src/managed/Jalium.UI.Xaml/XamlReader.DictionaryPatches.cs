using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Xml;

namespace Jalium.UI.Markup;

public partial class XamlReader
{
    [ThreadStatic] private static HashSet<Uri>? t_loadingDictionaryPatches;

    [RequiresUnreferencedCode("Loads a saved resource dictionary against the original component assembly.")]
    internal static ResourceDictionary ParseDictionaryPatch(Uri source, Assembly? assembly, object? owner, string content)
    {
        var active = t_loadingDictionaryPatches ??= [];
        if (!active.Add(source)) throw new XamlParseException($"Recursive resource source '{source}'.");
        try
        {
            using var reader = JalxamlParser.CreateReader(content);
            // Validate before instantiating a root. LoadInternal starts by calling Read,
            // so inspect a separate reader rather than consuming its first element.
            using (var check = XmlReader.Create(new StringReader(content), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit }))
            {
                if (check.MoveToContent() != XmlNodeType.Element || check.LocalName != nameof(ResourceDictionary))
                    throw new XamlParseException("The saved document must have a ResourceDictionary root.");
                if (check.GetAttribute("Source") != null)
                    throw new XamlParseException("An external dictionary cannot replace its own source during a patch.");
                while (check.Read()) { }
            }
            return LoadInternal(reader, null, source, assembly, codeBehindForEvents: owner, hotReload: true) as ResourceDictionary
                ?? throw new XamlParseException("The resource dictionary could not be loaded.");
        }
        finally { active.Remove(source); }
    }

    internal static bool IsLoadingDictionaryPatch(Uri source) => t_loadingDictionaryPatches?.Contains(source) == true;
}
