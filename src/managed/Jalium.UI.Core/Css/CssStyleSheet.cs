using System.Collections.Frozen;

namespace Jalium.UI.Styling;

public enum CssDiagnosticSeverity : byte
{
    Info,
    Warning,
}

/// <summary>A parse-time diagnostic. CSS parsing never throws; malformed constructs are skipped.</summary>
public readonly struct CssParseDiagnostic
{
    public CssDiagnosticSeverity Severity { get; }
    public string Message { get; }
    public int Line { get; }
    /// <summary>Zero-based UTF-16 source offset, or -1 for diagnostics without a source location.</summary>
    public int Start { get; }
    /// <summary>Length of the relevant source range in UTF-16 code units.</summary>
    public int Length { get; }

    internal CssParseDiagnostic(CssDiagnosticSeverity severity, string message, int line, int start = -1, int length = 0)
    {
        Severity = severity;
        Message = message;
        Line = line;
        Start = start;
        Length = length;
    }

    public override string ToString() => $"{Severity} (line {Line}): {Message}";
}

/// <summary>One declaration: property name (lower-cased), raw value text, and the !important flag.</summary>
internal sealed class CssDeclaration
{
    public required string PropertyName;
    public required string RawValue;
    public bool Important;

    /// <summary>Per-target-type conversion cache, populated lazily by the apply pipeline.</summary>
    internal object? ConversionCache;
}

/// <summary>A rule set: selector group plus declarations, in document order.</summary>
internal sealed class CssRule
{
    private CssSelector[] _selectors = null!;
    private bool _hasStructuralSelectors;

    public required CssSelector[] Selectors
    {
        get => _selectors;
        init
        {
            _selectors = value;
            foreach (var selector in value)
            {
                _hasStructuralSelectors |= selector.HasStructuralDependencies;
                HasNestedSelectors |= selector.ContainsNesting;
                HasStateSelectors |= selector.HasAnyState;
            }
        }
    }

    public required CssDeclaration[] Declarations;
    public int RuleIndex;
    public Uri? BaseUri;
    public ICssResourceResolver? ResourceResolver;
    public CssCondition? Condition;
    public string? LayerName;
    public CssScopeRule? Scope;
    public CssNamespaceContext? Namespaces;
    public bool StartingStyle;

    internal IEnumerable<CssSelector> DependencySelectors => Scope is null ? Selectors : Selectors.Concat(Scope.Selectors());
    internal bool HasStructuralDependencies => Scope is not null || _hasStructuralSelectors;
    internal bool HasNestedSelectors { get; private set; }
    internal bool HasStateSelectors { get; private set; }

    /// <summary>Longhand-expanded declarations, populated lazily by the apply pipeline.</summary>
    internal object? ExpandedDeclarations;

    /// <summary>Registry version the expansion was compiled against (public-mapping invalidation).</summary>
    internal int ExpandedVersion;
}

/// <summary>A keyframe block's selectors and declaration list, retained in source order.</summary>
internal sealed record CssKeyframeBlock(double[] Offsets, CssDeclaration[] Declarations);

/// <summary>A named CSS animation definition. Later definitions with the same name win.</summary>
internal sealed record CssKeyframesRule(string Name, CssKeyframeBlock[] Blocks, int Offset,
    CssCondition? Condition = null)
{
    internal Uri? BaseUri { get; set; }
    internal ICssResourceResolver? ResourceResolver { get; set; }
    internal CssNamespaceContext? Namespaces { get; init; }
}

/// <summary>
/// A parsed CSS style sheet. Instances are immutable after parsing and can be shared
/// across elements, windows, and threads.
/// </summary>
public sealed partial class CssStyleSheet
{
    private readonly CssParseDiagnostic[] _diagnostics;

    internal CssRule[] Rules { get; }
    internal CssImport[] Imports { get; }
    internal CssLayerDeclaration[] Layers { get; }
    internal CssPropertyRegistration[] Properties { get; }
    internal CssFontFaceRule[] FontFaces { get; }
    internal CssFontFeatureValuesRule[] FontFeatureValues { get; }
    internal CssKeyframesRule[] Keyframes { get; }
    internal CssCounterStyleRule[] CounterStyles { get; }
    internal CssPageRule[] PageRules { get; }

    internal CssStateMask AncestorStateUnion { get; }

    internal CssStateMask AnyStateUnion { get; }

    internal bool HasCombinators { get; }

    internal bool UsesId { get; }

    // Parsed sheets are immutable. Dependency metadata must not recursively walk
    // the same selectors again for every element in a newly opened dialog.
    internal bool HasStructuralDependencies { get; }
    internal IReadOnlySet<string> StructuralAttributeNames { get; }

    public string? SourceLabel { get; }

    public IReadOnlyList<CssParseDiagnostic> Diagnostics => _diagnostics;

    /// <summary>
    /// Resolves a pack/application URI to a stream. Registered by the Jalium.UI.Xaml assembly
    /// (module initializer), mirroring <see cref="TypeResolver.ResolveTypeByName"/>.
    /// </summary>
    internal static Func<Uri, Stream?>? UriStreamResolver { get; set; }

    /// <summary>Qualifies application-relative CSS paths for generated resources.</summary>
    internal static Func<Uri, Uri>? ApplicationResourceUriResolver { get; set; }

    internal CssStyleSheet(CssRule[] rules, CssParseDiagnostic[] diagnostics, string? sourceLabel, CssImport[]? imports = null,
        CssLayerDeclaration[]? layers = null, CssPropertyRegistration[]? properties = null,
        CssFontFaceRule[]? fonts = null, CssKeyframesRule[]? keyframes = null, CssCounterStyleRule[]? counterStyles = null,
        CssFontFeatureValuesRule[]? fontFeatureValues = null, CssPageRule[]? pageRules = null)
    {
        Rules = rules;
        Imports = imports ?? [];
        Layers = layers ?? [];
        Properties = properties ?? [];
        FontFaces = fonts ?? [];
        FontFeatureValues = fontFeatureValues ?? [];
        Keyframes = keyframes ?? [];
        CounterStyles = counterStyles ?? [];
        PageRules = pageRules ?? [];
        if (CounterStyles.Length > 0) CssCounterStyles.IsActive = true;
        if (PageRules.Length > 0) CssPageRules.IsActive = true;
        if (FontFaces.Length > 0 || FontFeatureValues.Length > 0) CssFontFaces.IsActive = true;
        if (Properties.Length > 0) CssRegisteredProperties.IsActive = true;
        _diagnostics = diagnostics;
        SourceLabel = sourceLabel;

        var ancestorStates = CssStateMask.None;
        var anyStates = CssStateMask.None;
        var hasCombinators = false;
        var usesId = false;
        foreach (var rule in rules)
        {
            foreach (var selector in rule.DependencySelectors)
            {
                ancestorStates |= selector.AncestorStates;
                anyStates |= selector.RightmostStates | selector.AncestorStates;
                hasCombinators |= selector.HasCombinators;
                foreach (var compound in selector.Compounds)
                {
                    usesId |= compound.Id is not null;
                }
            }
        }

        AncestorStateUnion = ancestorStates;
        AnyStateUnion = anyStates;
        HasCombinators = hasCombinators;
        UsesId = usesId;
        var structuralAttributes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            if (!rule.HasStructuralDependencies) continue;
            HasStructuralDependencies = true;
            foreach (var selector in rule.DependencySelectors)
                foreach (var name in selector.AttributeNames()) structuralAttributes.Add(name);
        }
        StructuralAttributeNames = structuralAttributes.ToFrozenSet(StringComparer.Ordinal);
    }

    public static CssStyleSheet Parse(string cssText, string? sourceLabel = null)
    {
        ArgumentNullException.ThrowIfNull(cssText);
        return CssParser.Parse(cssText, sourceLabel);
    }

    public static CssStyleSheet Parse(string cssText, string? sourceLabel, Uri? baseUri)
    {
        var sheet = Parse(cssText, sourceLabel);
        foreach (var rule in sheet.Rules) rule.BaseUri = baseUri;
        foreach (var property in sheet.Properties) property.BaseUri = baseUri;
        foreach (var font in sheet.FontFaces) font.BaseUri = baseUri;
        foreach (var keyframes in sheet.Keyframes) keyframes.BaseUri = baseUri;
        foreach (var counter in sheet.CounterStyles) counter.BaseUri = baseUri;
        return sheet;
    }

    public static CssStyleSheet Parse(string cssText, string? sourceLabel, Uri? baseUri, ICssResourceResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        var sheet = Parse(cssText, sourceLabel, baseUri);
        foreach (var rule in sheet.Rules) rule.ResourceResolver = resolver;
        foreach (var font in sheet.FontFaces) font.Resolver = resolver;
        foreach (var keyframes in sheet.Keyframes) keyframes.ResourceResolver = resolver;
        foreach (var counter in sheet.CounterStyles) counter.ResourceResolver = resolver;
        return sheet;
    }

    public static CssStyleSheet FromStream(Stream stream, string? sourceLabel = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using (stream)
        {
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var (text, _) = CssStyleSheetEncoding.Decode(buffer.ToArray());
            return Parse(text, sourceLabel);
        }
    }

    /// <summary>Loads a CSS file without expanding <c>@import</c>. Relative paths use the current working directory.</summary>
    public static CssStyleSheet FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        using var stream = File.OpenRead(fullPath);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var (text, _) = CssStyleSheetEncoding.Decode(buffer.ToArray());
        return Parse(text, fullPath, new Uri(fullPath));
    }

    /// <summary>Loads a style sheet from a pack/application or file URI without expanding <c>@import</c>.</summary>
    public static CssStyleSheet FromUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.IsAbsoluteUri && uri.IsFile) return FromFile(uri.LocalPath);
        uri = ApplicationResourceUriResolver?.Invoke(uri) ?? uri;
        if (CssCompiledStyleRegistry.TryCreateResource(uri, out var compiled)) return compiled;
        var resolver = UriStreamResolver;
        var stream = resolver?.Invoke(uri);
        if (stream is null)
        {
            throw new InvalidOperationException(
                $"Unable to resolve CSS style sheet '{uri}'. Ensure the resource exists and the Jalium.UI.Xaml assembly is loaded.");
        }

        using (stream)
        {
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var (text, _) = CssStyleSheetEncoding.Decode(buffer.ToArray());
            return Parse(text, uri.ToString(), uri);
        }
    }
}
