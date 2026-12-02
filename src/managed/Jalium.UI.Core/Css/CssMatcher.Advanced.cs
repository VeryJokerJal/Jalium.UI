using System.Globalization;
using Jalium.UI.Markup;

namespace Jalium.UI.Styling;

internal static partial class CssMatcher
{
    internal static CssNode Root(CssNode element)
    { while (CssAncestor(element) is { } parent) element = parent; return element; }

    internal static IEnumerable<CssNode> Children(CssNode element)
    {
        var children = element.LogicalChildren;
        while (children.MoveNext())
        {
            if (children.Current is not CssNode child) continue;
            if (CssGeneratedContent.Kind(child) != CssPseudoElement.None) continue;
            if (IsCssMatchable(child)) yield return child;
            else foreach (var content in Children(child)) yield return content;
        }
    }

    private static List<CssNode> Siblings(CssNode element, CssMatchContext context = default)
    {
        if (CssAncestor(element) is not { } parent) return [element];
        context.Observe(parent);
        return Children(parent).ToList();
    }

    private static CssNode? PreviousSibling(CssNode element)
    {
        var siblings = Siblings(element);
        var index = siblings.IndexOf(element);
        return index > 0 ? siblings[index - 1] : null;
    }

    private static bool EvaluateStructural(CssNode element, CssPseudoClass pseudo, CssMatchContext context)
    {
        if (pseudo == CssPseudoClass.Empty)
        {
            if (Children(element).Any()) return false;
            if (element.Target is CssXmlElement xml) return !xml.Source.Nodes().OfType<System.Xml.Linq.XText>().Any(text => text.Value.Length > 0);
            foreach (var name in new[] { "Text", "Content" })
                if (CssDependencyPropertyLookup.Find(element.GetType(), name) is { } dp &&
                    element.GetValue(dp) is string { Length: > 0 }) return false;
            return true;
        }
        var siblings = Siblings(element, context);
        if (pseudo is CssPseudoClass.FirstOfType or CssPseudoClass.LastOfType or CssPseudoClass.OnlyOfType)
            siblings.RemoveAll(s => s.ExpandedName != element.ExpandedName);
        var index = siblings.IndexOf(element);
        if (index < 0) return false;
        return pseudo switch
        {
            CssPseudoClass.FirstChild or CssPseudoClass.FirstOfType => index == 0,
            CssPseudoClass.LastChild or CssPseudoClass.LastOfType => index == siblings.Count - 1,
            CssPseudoClass.OnlyChild or CssPseudoClass.OnlyOfType => siblings.Count == 1,
            _ => false,
        };
    }

    private static bool MatchesAttribute(CssNode element, CssAttributeSelector selector, CssMatchContext context)
    {
        if (element.Target is CssXmlElement xml)
        {
            foreach (var attribute in xml.Attributes(selector.NamespaceUri, selector.Name))
                if (CompareAttribute(attribute.Value, selector)) return true;
            return false;
        }

        var target = element.Target;
        var name = selector.Name;
        var namespaceUri = selector.NamespaceUri;
        HashSet<CssExpandedName>? explicitNames = null;
        if (target.GetValue(Css.AttributesProperty) is IDictionary<string, string> explicitAttributes)
        {
            foreach (var pair in explicitAttributes)
            {
                var expanded = Css.AttributeName(pair.Key);
                if (expanded.LocalName != name || namespaceUri is not null && expanded.NamespaceUri != namespaceUri)
                    continue;
                if (CompareAttribute(pair.Value, selector)) return true;
                (explicitNames ??= new()).Add(expanded);
            }
        }

        bool hasUnqualified = explicitNames?.Contains(new(string.Empty, name)) == true;
        bool hasQualifiedMarkup = false;
        foreach (var markupAttribute in CssXmlIdentity.GetAuthoredAttributes(target))
        {
            var expanded = markupAttribute.Name;
            if (expanded.LocalName != name) continue;
            hasQualifiedMarkup |= expanded.NamespaceUri.Length > 0;
            if (namespaceUri is not null && expanded.NamespaceUri != namespaceUri) continue;

            hasUnqualified |= expanded.NamespaceUri.Length == 0;
            var attribute = CssXmlIdentity.ReadAttribute(target, name, markupAttribute);
            if (attribute.Property is { } property) context.Observe(element, property);
            if (explicitNames?.Contains(expanded) != true && attribute.Value is { } value &&
                CompareAttribute(value, selector)) return true;
        }

        if (namespaceUri is not (null or "") || hasUnqualified || hasQualifiedMarkup) return false;
        if (name == "id") return element.Name is { Length: > 0 } id && CompareAttribute(id, selector);
        if (name == "class") return Css.GetClass(target) is { Length: > 0 } classes && CompareAttribute(classes, selector);
        return CssDependencyPropertyLookup.Find(element.GetType(), name) is { } dp && element.HasLocalValue(dp) &&
            Convert.ToString(element.GetValue(dp), CultureInfo.InvariantCulture) is { } nativeValue &&
            CompareAttribute(nativeValue, selector);
    }

    private static bool CompareAttribute(string value,CssAttributeSelector selector)
    {
        if (selector.Operator.Length == 0) return true;
        var comparison = selector.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return selector.Operator switch
        {
            "=" => value.Equals(selector.Value, comparison),
            "~=" => selector.Value.Length > 0 && value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(v => v.Equals(selector.Value, comparison)),
            "|=" => value.Equals(selector.Value, comparison) || value.StartsWith(selector.Value + "-", comparison),
            "^=" => selector.Value.Length > 0 && value.StartsWith(selector.Value, comparison),
            "$=" => selector.Value.Length > 0 && value.EndsWith(selector.Value, comparison),
            "*=" => selector.Value.Length > 0 && value.Contains(selector.Value, comparison), _ => false,
        };
    }

    private static bool MatchesFunction(CssNode element, CssFunctionalPseudo function, bool evaluateStates, CssMatchContext context)
    {
        if (function.Name is "is" or "where" or "not" or "nesting")
        {
            if (function.Name == "nesting") context = context with { Scope = context.ScopeFor(function.NestingScope) };
            bool negate = function.Name == "not";
            foreach (var selector in function.Selectors)
                if (Matches(element, selector, evaluateStates, context)) return !negate;
            return negate;
        }

        if (function.Name == "dir")
        {
            // Native XAML FlowDirection defines selector direction. CSS direction
            // uses separate value layers and does not define this semantic value.
            var property = FrameworkElement.FlowDirectionProperty;
            var direction = FlowDirection.LeftToRight;
            for (var current = element; current is not null; current = current.FrameworkParent)
            {
                context.Observe(current, "FlowDirection");
                if (current.Target.TryGetValueWithoutCss(property, out var native) && native is FlowDirection value)
                {
                    direction = value;
                    break;
                }
                if (!property.GetMetadata(current.GetType()).Inherits) break;
            }
            if (element.Target is CssXmlElement xml && xml.Computed.TryGetValue("direction", out var specified))
                direction = specified == "rtl" ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            var argument = function.DirectionArgument ?? string.Empty;
            return AsciiEquals(argument, "ltr") && direction == FlowDirection.LeftToRight ||
                   AsciiEquals(argument, "rtl") && direction == FlowDirection.RightToLeft;
        }
        if (function.Name == "lang")
        {
            // Inherited DP values are resolved lazily, so an ancestor's change does
            // not raise PropertyChangedInternal on every descendant.
            for (var current = element; current is not null; current = current.FrameworkParent)
                context.Observe(current, "Language");
            var language = (element.GetValue(FrameworkElement.LanguageProperty) as XmlLanguage ??
                XmlLanguage.GetLanguage("en-US")).IetfLanguageTag;
            if (element.Target is CssXmlElement xml) language = xml.InheritedAttribute("lang", System.Xml.Linq.XNamespace.Xml) ?? xml.InheritedAttribute("lang") ?? string.Empty;
            return function.LanguageRanges?.Any(range => MatchesLanguageRange(range, language)) == true;
        }
        return MatchesRelationalFunction(element, function, evaluateStates, context);
    }

    private static bool MatchesRelationalFunction(CssNode element, CssFunctionalPseudo function, bool evaluateStates, CssMatchContext context)
    {
        if (function.Name == "has")
        {
            // Relative selectors are anchored with :scope. Search forward; their anchor
            // excludes unrelated nodes, including descendants that are before the anchor.
            var searchRoot=CssAncestor(element) ?? element;
            context.Observe(searchRoot);
            var candidates = Descendants(searchRoot);
            return candidates.Any(candidate => !ReferenceEquals(candidate, element) &&
                function.Selectors.Any(s => Matches(candidate, s, evaluateStates, context with { RelativeAnchor = element })));
        }
        var siblings = Siblings(element, context);
        if (function.Name.EndsWith("of-type", StringComparison.Ordinal)) siblings.RemoveAll(s => s.ExpandedName != element.ExpandedName);
        if (function.Selectors.Length > 0) siblings.RemoveAll(s => !function.Selectors.Any(selector => Matches(s, selector, evaluateStates, context)));
        var index = siblings.IndexOf(element);
        if (index < 0) return false;
        var position = function.Name.StartsWith("nth-last-", StringComparison.Ordinal) ? siblings.Count - index : index + 1;
        var difference = (long)position - function.B;
        return function.A == 0 ? difference == 0 : difference % function.A == 0 && difference / function.A >= 0;
    }

    private static bool MatchesLanguageRange(string range, string tag)
    {
        if (range.Length == 0 || tag.Length == 0) return range.Length == tag.Length;
        range = CssLanguageTagCanonicalizer.ToExtlangForm(range);
        tag = CssLanguageTagCanonicalizer.ToExtlangForm(tag);
        var parts = range.Split('-');
        var subtags = tag.Split('-');
        if (!AsciiEquals(parts[0], "*") && !AsciiEquals(parts[0], subtags[0])) return false;
        var rangeIndex = 1;
        var tagIndex = 1;
        while (rangeIndex < parts.Length)
        {
            if (parts[rangeIndex] == "*") { rangeIndex++; continue; }
            if (tagIndex >= subtags.Length) return false;
            if (AsciiEquals(parts[rangeIndex], subtags[tagIndex])) { rangeIndex++; tagIndex++; continue; }
            if (subtags[tagIndex].Length == 1) return false;
            tagIndex++;
        }
        return true;
    }

    private static bool AsciiEquals(string left, string right)
    {
        if (left.Length != right.Length) return false;
        for (var i = 0; i < left.Length; i++)
        {
            var a = left[i]; var b = right[i];
            if (a is >= 'A' and <= 'Z') a = (char)(a + ('a' - 'A'));
            if (b is >= 'A' and <= 'Z') b = (char)(b + ('a' - 'A'));
            if (a != b) return false;
        }
        return true;
    }

    private static IEnumerable<CssNode> Descendants(CssNode element)
    {
        foreach (var child in Children(element))
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
