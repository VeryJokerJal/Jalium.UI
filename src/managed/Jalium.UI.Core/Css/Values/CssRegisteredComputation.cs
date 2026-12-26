using System.Collections;
using Jalium.UI.Media;

namespace Jalium.UI.Styling;

/// <summary>Resolves custom properties and their implicit font/color dependencies in one graph.</summary>
internal sealed class CssRegisteredComputation : IReadOnlyDictionary<string, string>
{
    private const string FontNode = "@font-size";
    private const string ColorNode = "@color";
    private const string LineNode = "@line-height";
    private readonly CssNode _element;
    private readonly IReadOnlyDictionary<string, string>? _inherited;
    private readonly IReadOnlySet<string>? _inheritedTainted;
    private readonly IReadOnlyDictionary<string, CssCustomPropertyValue> _declarations;
    private readonly IReadOnlyDictionary<string, CssPropertyRegistration> _registrations;
    private readonly CssLengthContext _lengths;
    private readonly CssCompiledValue? _font, _color;
    private readonly CssCompiledValue? _line;
    private readonly IReadOnlyDictionary<string, CssCompiledValue> _faces;
    private readonly Dictionary<string, object?> _faceValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _computed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _resolved = new(StringComparer.Ordinal);
    internal HashSet<string> AttrTaintedProperties { get; } = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cyclic = new(StringComparer.Ordinal);
    private readonly List<string> _visiting = [];
    private readonly Dictionary<string, HashSet<string>>? _dependencies;
    private bool _dependenciesChanged;
    private readonly string[] _names;
    private double? _fontSize;
    private double? _lineHeight;
    private Color? _foreground;
    private CssPropertyValueContext? _initialContext;
    private CssPropertyValueContext? _valueContext;
    internal Dictionary<string, CssTypedValue> TypedValues { get; } = new(StringComparer.Ordinal);
    internal bool FontCycle => _cyclic.Contains(FontNode);
    internal bool ColorCycle => _cyclic.Contains(ColorNode);
    internal bool LineCycle => _cyclic.Contains(LineNode);
    internal bool FontPropertyCycle(string name) => _cyclic.Contains("@" + name);

    internal CssRegisteredComputation(CssNode element, IReadOnlyDictionary<string, string>? inherited,
        IReadOnlySet<string>? inheritedTainted,
        IReadOnlyDictionary<string, CssCustomPropertyValue> declarations, IReadOnlyDictionary<string, CssPropertyRegistration> registrations,
        CssLengthContext lengths, CssCompiledValue? font, CssCompiledValue? color, CssCompiledValue? line = null,
        IReadOnlyDictionary<string, CssCompiledValue>? faces = null)
    {
        _element = element; _inherited = inherited; _inheritedTainted = inheritedTainted;
        _declarations = declarations; _registrations = registrations;
        _lengths = lengths; _font = font; _color = color;
        _line = line; _faces = faces ?? new Dictionary<string, CssCompiledValue>();
        _names = (inherited?.Keys ?? []).Concat(registrations.Keys).Concat(declarations.Keys).Distinct(StringComparer.Ordinal).ToArray();
        // Descendants still compute inherited and initial values, but without
        // any local declarations there are no dependency edges to discover.
        if (declarations.Count == 0 && font is null && color is null && line is null && _faces.Count == 0)
            return;

        _dependencies = declarations.ToDictionary(pair => pair.Key,
            pair => CssCustomProperties.References(pair.Value.RawValue, candidate =>
                !registrations.TryGetValue(pair.Key, out var registration) || registration.Syntax.Universal ||
                CssPropertyMetadata.IsWideKeyword(candidate) ||
                CssCustomProperties.ContainsSubstitution(candidate) ||
                CssEngine.TryReadFirstValid(candidate, out var nested) && nested is not null ||
                registration.Syntax.TryCompute(candidate, new CssPropertyValueContext(lengths), out _))
                .ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        AddOrdinaryDependencies(FontNode, "FontSize", font);
        AddOrdinaryDependencies(ColorNode, "Foreground", color);
        AddOrdinaryDependencies(LineNode, "LineHeight", line);
        foreach (var name in FontProperties)
            AddOrdinaryDependencies("@" + name, NativeFontName(name), _faces.GetValueOrDefault(name));
        _cyclic.UnionWith(CssCustomProperties.CyclicNames(_dependencies));
    }

    internal IReadOnlyDictionary<string, string> Compute()
    {
        for (var pass = 0; pass < 8; pass++)
        {
            _dependenciesChanged = false;
            foreach (var name in _names) Resolve(name);
            // Unit/color computation discovers implicit edges. Revisit earlier branches
            // if those edges join a larger component than the recursive back-edge path.
            if (!_dependenciesChanged || _dependencies is null) break;
            var completeCycles = CssCustomProperties.CyclicNames(_dependencies);
            if (completeCycles.All(_cyclic.Contains)) break;
            _cyclic.UnionWith(completeCycles);
            _computed.Clear(); _resolved.Clear(); TypedValues.Clear(); AttrTaintedProperties.Clear();
            _fontSize = null; _foreground = null;
            _lineHeight = null; _faceValues.Clear();
        }
        return _computed;
    }

    private void AddOrdinaryDependencies(string name, string propertyName, CssCompiledValue? value)
    {
        _dependencies![name] = value is CssPendingSubstitution pending &&
            (FontProperty(propertyName) is not { } property || !_element.HasLocalOrAnimatedValue(property))
            ? CssCustomProperties.References(pending.RawValue).ToHashSet(StringComparer.Ordinal) : [];
    }

    private void AddImplicitDependency(string name)
    {
        if (_visiting.Count > 0 && _dependencies is not null &&
            _dependencies.TryGetValue(_visiting[^1], out var dependencies) && dependencies.Add(name))
            _dependenciesChanged = true;
    }

    private void MarkCycle(string name)
    {
        var start = _visiting.IndexOf(name);
        if (start < 0) return;
        foreach (var value in _visiting.Skip(start)) _cyclic.Add(value);
    }

    private string? Resolve(string name)
    {
        if (_visiting.Contains(name)) { MarkCycle(name); return null; }
        if (_resolved.Contains(name)) return _computed.GetValueOrDefault(name);
        if (_visiting.Count >= 128) { _cyclic.Add(name); return null; }
        if (!_declarations.TryGetValue(name, out var declaration))
        { _resolved.Add(name); return SetDefault(name, false); }
        var keyword = CssPropertyMetadata.WideKeyword(declaration.RawValue) ?? declaration.RawValue.Trim();
        if (CssPropertyMetadata.IsWideKeyword(keyword))
        {
            _resolved.Add(name);
            return SetDefault(name, keyword.Equals("inherit", StringComparison.OrdinalIgnoreCase), keyword.Equals("initial", StringComparison.OrdinalIgnoreCase));
        }
        if (_cyclic.Contains(name)) { _resolved.Add(name); return SetDefault(name, false, invalidLocal: true); }
        _visiting.Add(name);
        string? computed = null;
        string? computedKeyword = null;
        var tainted = false;
        try
        {
            var resolveNumericRandom = _registrations.TryGetValue(name, out var randomRegistration) &&
                !randomRegistration.Syntax.Universal;
            bool Expand(string source, out string expandedValue)
                => CssCustomProperties.Substitute(source, dependency => Resolve(dependency), out expandedValue,
                    validateFallback: ValidateFallback, validateFallbackFor: _registrations.ContainsKey,
                    isTainted: AttrTaintedProperties.Contains,
                    onUsed: dependency => tainted |= AttrTaintedProperties.Contains(dependency), element: _element,
                    onAttributeUsed: () => tainted = true, isActive: _visiting.Contains,
                    randomContext: new(name, resolveNumericRandom));
            var valid = Expand(declaration.RawValue, out var expanded);
            var selections = 0;
            while (valid && CssEngine.TryReadFirstValid(expanded, out var candidates))
            {
                if (++selections > 32) { valid = false; break; }
                var selected = candidates?.FirstOrDefault(candidate =>
                    CssCustomProperties.IsValidFirstValidCandidate(candidate) &&
                    (!_registrations.TryGetValue(name, out var registered) || registered.Syntax.Universal ||
                     CssPropertyMetadata.IsWideKeyword(candidate) ||
                     CssCustomProperties.ContainsSubstitution(candidate) ||
                     CssEngine.TryReadFirstValid(candidate, out var nested) && nested is not null ||
                     registered.Syntax.TryCompute(candidate, Context(declaration.BaseUri), out _)));
                if (selected is null || !Expand(selected, out expanded))
                { valid = false; break; }
            }
            if (valid)
            {
                tainted |= CssCustomProperties.ContainsAttributeFunction(expanded);
                if (CssAttributeSubstitution.TrySubstitute(expanded, _element, _lengths, out var substituted,
                        namespaces: declaration.Namespaces))
                {
                    computedKeyword = CssPropertyMetadata.WideKeyword(substituted);
                    if (computedKeyword is not ("inherit" or "unset" or "initial"))
                    {
                        if (!_registrations.TryGetValue(name, out var registration)) computed = substituted;
                        else if (registration.Syntax.TryCompute(substituted, Context(declaration.BaseUri), out var typed))
                        { computed = typed!.Text; TypedValues[name] = typed; }
                    }
                }
            }
        }
        finally { _visiting.RemoveAt(_visiting.Count - 1); }
        _resolved.Add(name);
        if (computedKeyword is "inherit" or "unset" or "initial")
            return SetDefault(name, computedKeyword == "inherit", computedKeyword == "initial");
        if (computed is null || _cyclic.Contains(name))
        { TypedValues.Remove(name); return SetDefault(name, false, invalidLocal: true); }
        _computed[name] = computed;
        if (tainted) AttrTaintedProperties.Add(name);
        return computed;
    }

    private bool ValidateFallback(string name, string fallback)
        => !_registrations.TryGetValue(name, out var registration) || registration.Syntax.TryCompute(fallback, new(_lengths), out _);

    private string? SetDefault(string name, bool explicitInherit, bool initial = false, bool invalidLocal = false)
    {
        AttrTaintedProperties.Remove(name);
        _registrations.TryGetValue(name, out var registration);
        if (invalidLocal && registration is null) return null;
        if (!initial && (explicitInherit || registration?.Inherits != false || CssSelection.IsProjection(_element)) && _inherited is not null && _inherited.TryGetValue(name, out var inherited))
        {
            _computed[name] = inherited;
            if (_inheritedTainted?.Contains(name) == true ||
                CssCustomProperties.ContainsAttributeFunction(inherited)) AttrTaintedProperties.Add(name);
            if (registration is not null && registration.Syntax.TryCompute(inherited, Context(null), out var typed)) TypedValues[name] = typed!;
            return inherited;
        }
        if (registration?.InitialValue is { } initialValue && registration.Syntax.TryCompute(initialValue, Context(registration.BaseUri, true), out var value))
        {
            TypedValues[name] = value!; _computed[name] = value!.Text; return value.Text;
        }
        return null;
    }

    private CssPropertyValueContext Context(Uri? baseUri, bool initial = false)
    {
        // Resolve font and color lazily against this computation, without creating
        // four delegates per node. Keep initial values and URL bases distinct.
        ref var cached = ref (initial ? ref _initialContext : ref _valueContext);
        if (cached is not null && ReferenceEquals(cached.BaseUri, baseUri))
            return cached;

        return cached = new(_lengths, this, CssMatcher.CssAncestor(_element) is null, initial, baseUri);
    }

    private static readonly string[] FontProperties = ["font-family", "font-weight", "font-style", "font-stretch", "font-variation-settings", "font-optical-sizing", "font-size-adjust"];
    private static string NativeFontName(string name) => name switch
    {
        "font-family" => "FontFamily", "font-weight" => "FontWeight", "font-stretch" => "FontStretch",
        "font-variation-settings" => "CssFontVariationSettings", "font-optical-sizing" => "CssFontOpticalSizing",
        "font-size-adjust" => "CssFontSizeAdjust", _ => "FontStyle",
    };
    private DependencyProperty? FontProperty(string name) => name switch
    {
        "CssFontSizeAdjust" => CssFontSizeAdjust.ValueProperty,
        "CssFontVariationSettings" => CssFontVariationSettings.SettingsProperty,
        "CssFontOpticalSizing" => CssFontOpticalSizing.AutoProperty,
        _ => CssDependencyPropertyLookup.Find(_element.GetType(), name),
    };

    internal CssFontInfo Font()
    {
        var result = (_lengths.Fonts ?? CssFontContext.Initial).Element;
        foreach (var name in FontProperties)
        {
            var node = "@" + name;
            AddImplicitDependency(node);
            if (_faceValues.TryGetValue(name, out var cached))
            {
                result = result.With(NativeFontName(name), cached);
                if (name == "font-stretch") result = result with { Width = CssFontStretchValue.Computed(_element) };
                continue;
            }
            if (_visiting.Contains(node)) { MarkCycle(node); continue; }
            var property = FontProperty(NativeFontName(name));
            if (!_faces.TryGetValue(name, out var declaration) || property is not null && _element.HasLocalOrAnimatedValue(property)) continue;
            _visiting.Add(node);
            var sink = new ProbeSink();
            try
            {
                var lengths = _lengths;
                if (name == "font-size-adjust")
                {
                    var fonts = lengths.Fonts ?? CssFontContext.Initial;
                    lengths = lengths.WithElementFontSize(FontSize()).WithFonts(fonts with { Element = result, Root = fonts.IsRoot ? result : fonts.Root });
                }
                declaration.TryApply(new CssApplyContext(_element, lengths, new()), sink);
            }
            finally { _visiting.RemoveAt(_visiting.Count - 1); }
            if (property is not null && !_cyclic.Contains(node) && sink.Values.TryGetValue(property, out var value))
            {
                _faceValues[name] = value; result = result.With(property.Name, value);
                if (name == "font-stretch") result = result with { Width = CssFontStretchValue.Computed(_element) };
            }
        }
        return result;
    }

    internal double LineHeight()
    {
        AddImplicitDependency(LineNode);
        if (_lineHeight is { } cached) return cached;
        var fonts = _lengths.Fonts ?? CssFontContext.Initial;
        var fallback = _lengths.WithElementFontSize(FontSize()).WithFonts(fonts with { Element = Font(), ElementLine = fonts.ParentLine });
        if (_visiting.Contains(LineNode)) { MarkCycle(LineNode); return fallback.Fonts!.Resolve(CssUnit.Lh, fallback); }
        var property = CssDependencyPropertyLookup.Find(_element.GetType(), "LineHeight");
        if (_line is null || property is not null && _element.HasLocalOrAnimatedValue(property))
            return fonts.Resolve(CssUnit.Lh, _lengths.WithElementFontSize(FontSize()));
        _visiting.Add(LineNode);
        var sink = new ProbeSink();
        var context = _lengths.WithElementFontSize(FontSize()).WithFonts(fonts with { Element = Font() });
        try { _line.TryApply(new CssApplyContext(_element, context, new()), sink); }
        finally { _visiting.RemoveAt(_visiting.Count - 1); }
        if (!LineCycle && sink.Values.TryGetValue(CssComputedLineHeightValue.Property, out var value) && value is CssLineHeight line)
        {
            context = context.WithFonts(context.Fonts! with { ElementLine = line });
            _lineHeight = context.Fonts!.Resolve(CssUnit.Lh, context);
        }
        else _lineHeight = fallback.Fonts!.Resolve(CssUnit.Lh, fallback);
        return _lineHeight.Value;
    }

    internal double FontSize()
    {
        AddImplicitDependency(FontNode);
        if (_fontSize is { } cached) return cached;
        if (_visiting.Contains(FontNode)) { MarkCycle(FontNode); return _lengths.InheritedFontSize; }
        var property = CssDependencyPropertyLookup.Find(_element.GetType(), "FontSize");
        if (property is not null && _element.HasLocalOrAnimatedValue(property)) return _lengths.ElementFontSize;
        if (_font is null) return _lengths.ElementFontSize;
        _visiting.Add(FontNode);
        var sink = new ProbeSink();
        var context = new CssApplyContext(_element, _lengths, new());
        try { _font.TryApply(context, sink); }
        finally { _visiting.RemoveAt(_visiting.Count - 1); }
        _fontSize = !FontCycle && property is not null && sink.Values.TryGetValue(property, out var value) && value is double size && size > 0
            ? size : _lengths.InheritedFontSize;
        return _fontSize.Value;
    }

    internal Color Foreground()
    {
        AddImplicitDependency(ColorNode);
        if (_foreground is { } cached) return cached;
        var property = CssDependencyPropertyLookup.Find(_element.GetType(), "Foreground");
        Color Native() => property is not null && _element.GetValue(property) is SolidColorBrush brush ? brush.Color : Colors.Black;
        Color Inherited() => CssMatcher.CssAncestor(_element) is { } parent && property is not null && parent.GetValue(property) is SolidColorBrush brush ? brush.Color : Colors.Black;
        if (_visiting.Contains(ColorNode)) { MarkCycle(ColorNode); return Inherited(); }
        if (_color is null || property is not null && _element.HasLocalOrAnimatedValue(property)) return Native();
        _visiting.Add(ColorNode);
        var sink = new ProbeSink(); var context = new CssApplyContext(_element, _lengths, new());
        try { _color.TryApply(context, sink); }
        finally { _visiting.RemoveAt(_visiting.Count - 1); }
        _foreground = !ColorCycle && property is not null && sink.Values.TryGetValue(property, out var value) && value is SolidColorBrush brush ? brush.Color : Inherited();
        return _foreground.Value;
    }

    private sealed class ProbeSink : ICssSetterSink
    {
        internal readonly Dictionary<DependencyProperty, object?> Values = [];
        public bool CurrentValueIsState { get; set; }
        public bool CurrentValueIsImportant { get; set; }
        public void Set(DependencyProperty property, object? value) => Values[property] = value;
        public void SetLayoutState(CssLayoutState state) { }
    }

    public string this[string key] => Resolve(key) ?? throw new KeyNotFoundException(key);
    public IEnumerable<string> Keys => _names.Where(ContainsKey);
    public IEnumerable<string> Values => Keys.Select(key => this[key]);
    public int Count => Keys.Count();
    public bool ContainsKey(string key) => Resolve(key) is not null;
    public bool TryGetValue(string key, out string value) { value = Resolve(key)!; return value is not null; }
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => Keys.Select(key => new KeyValuePair<string, string>(key, this[key])).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
