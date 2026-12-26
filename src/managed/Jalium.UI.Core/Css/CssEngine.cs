using System.Collections.Concurrent;
using Jalium.UI.Media;

namespace Jalium.UI.Styling;

/// <summary>
/// The CSS cascade engine: collects the style sheets in scope for an element (application,
/// ancestor, own, plus the inline declaration block), matches selectors, orders the winners
/// (scope &lt; specificity &lt; document order, with !important protection), and applies the
/// merged declarations through the CssBase value layer.
/// </summary>
internal static partial class CssEngine
{
    private const int InlineCacheCapacity = 1024;

    private static readonly ConcurrentDictionary<string, CssCompiledDeclaration[]> s_inlineCache = new();
    private static readonly DependencyObject.LayerValueSource[] s_directionSources =
    [
        DependencyObject.LayerValueSource.ParentTemplateTrigger,
        DependencyObject.LayerValueSource.ParentTemplate,
        DependencyObject.LayerValueSource.StyleTrigger,
        DependencyObject.LayerValueSource.TemplateTrigger,
        DependencyObject.LayerValueSource.StyleSetter,
    ];

    /// <summary>True once any CSS input exists; keeps tree hooks at a single static read otherwise.</summary>
    internal static bool IsActive;
    private static bool s_structuralSelectors;

    internal static void InvalidateSelectorDependents(CssNode element, bool childListChanged = false)
    {
        if (!IsActive) return;
        CssSelectorDependencies.TreeChanged(element);
        if (childListChanged && !CssMatcher.IsCssMatchable(element) &&
            CssMatcher.CssAncestor(element) is { } visibleParent)
            CssSelectorDependencies.TreeChanged(visibleParent);
        if (!CssFirstLine.IsProjection(element) && !CssSelection.IsProjection(element)) CssCounters.NoteEvaluated(element);

        // The changed child receives its own subtree invalidation. For the
        // retained children, notify selector dependencies and honor any wider
        // structural scope instead of recascading the parent by default.
        CssNode? scope = childListChanged ? null : element;
        if (s_structuralSelectors)
        {
            for (var current = element; current is not null; current = CssMatcher.CssAncestor(current))
                if (current.CssRuntimeState?.ScopedStyleSheets is { } sheets &&
                    sheets.Any(static sheet => sheet.HasStructuralDependencies))
                    scope = current;
            if (ApplicationStyleSheetsProvider?.Invoke() is { } application &&
                application.Any(static sheet => sheet.HasStructuralDependencies))
                scope = CssMatcher.Root(element);
        }
        if (scope is not null)
            CssEvaluationScheduler.InvalidateSubtree(scope);
        else
            CssEvaluationScheduler.InvalidateElement(element);
    }

    /// <summary>Application-level sheets, injected by Jalium.UI.Controls (Core cannot see Application).</summary>
    internal static Func<CssStyleSheetCollection?>? ApplicationStyleSheetsProvider;

    /// <summary>Invalidates every open visual root; injected alongside the provider.</summary>
    internal static Action? CascadeRootsInvalidator;

    private static int s_cascadeVersion;

    internal static int CascadeVersion => s_cascadeVersion;

    internal static void MarkActive() => IsActive = true;

    /// <summary>
    /// The public mapping registry changed: compiled declarations (inline cache, per-rule
    /// expansions keyed on the registry version) are stale; refresh everything.
    /// </summary>
    internal static void OnMappingsChanged()
    {
        s_inlineCache.Clear();
        if (IsActive)
        {
            NotifyCascadeChanged();
        }
    }

    /// <summary>Style-sheet collections changed anywhere: bump the version and refresh all roots.</summary>
    internal static void NotifyCascadeChanged(CssNode? scope = null)
    {
        Interlocked.Increment(ref s_cascadeVersion);
        // Each owner of a shared collection receives its own notification.
        // A change from another thread must not walk the owner's parent chain.
        if (scope is null || !scope.Dispatcher.CheckAccess()) CssFontFaces.Changed();
        else CssFontFaces.Invalidate(scope);
        CascadeRootsInvalidator?.Invoke();
    }

    internal static CssElementState EnsureState(CssNode element)
        => element.CssRuntimeState ??= new CssElementState();

    internal static void OnInlineStyleChanged(CssNode element, string? text)
    {
        MarkActive();
        var state = EnsureState(element);
        if (string.IsNullOrWhiteSpace(text))
        {
            state.InlineDeclarations = null;
            state.InlineText = null;
        }
        else
        {
            state.InlineDeclarations = GetOrCompileInline(text);
            state.InlineText = text;
            state.InlineVersion = CssPropertyRegistry.Version;
        }

        EvaluateElement(element);
        CssEvaluationScheduler.InvalidateSubtree(element);
    }

    /// <summary>Compiles an inline declaration block, cached by exact text (list scenarios repeat it).</summary>
    internal static CssCompiledDeclaration[] GetOrCompileInline(string text)
    {
        if (s_inlineCache.TryGetValue(text, out var cached))
        {
            return cached;
        }

        var declarations = CssCompiledStyleRegistry.TryCreateText(text, true, null, out var precompiled)
            ? precompiled.Rules.SelectMany(rule => rule.Declarations).ToList()
            : CssParser.ParseInlineDeclarations(text, null);
        var compiled = CompileDeclarations(declarations);
        if (s_inlineCache.Count >= InlineCacheCapacity)
        {
            s_inlineCache.Clear();
        }

        s_inlineCache[text] = compiled;
        return compiled;
    }

    // ── Cascade evaluation ─────────────────────────────────────────────────────────────

    private readonly record struct MatchedRule(
        int ScopeRank, int Specificity, long OrderKey, CssRule Rule, bool FromState, int[] LayerKey, int Proximity = int.MaxValue);

    private sealed record CascadeCandidate(CssCompiledDeclaration Declaration, bool FromState,
        int ScopeRank, int Specificity, long Order, int[] Layer, bool Inline, int RuleId,
        int Proximity = int.MaxValue, bool PresentationHint = false);

    private readonly record struct MergedDeclaration(CssCompiledDeclaration Declaration, bool FromState);

    private struct ScopeInfo
    {
        private HashSet<string>? _combinedAttributeNames;

        public CssPseudoElement GeneratedTargets;
        public int TypographySignature;
        public CssStateMask SelfStates;
        public CssStateMask AncestorStates;
        public CssStateMask AnyStates;
        public bool UsesId;
        public bool Structural;
        public CssLayerOrder? Layers;
        public IReadOnlySet<string>? AttributeNames { get; private set; }

        public void IncludeAttributes(IReadOnlySet<string> names)
        {
            if (names.Count == 0 || ReferenceEquals(AttributeNames, names)) return;
            if (AttributeNames is null)
            {
                AttributeNames = names;
                return;
            }

            _combinedAttributeNames ??= new HashSet<string>(AttributeNames, StringComparer.Ordinal);
            _combinedAttributeNames.UnionWith(names);
            AttributeNames = _combinedAttributeNames;
        }
    }

    /// <summary>Re-evaluates one element: match → cascade-sort → merge → apply diff.</summary>
    internal static void EvaluateElement(CssNode element)
    {
        if (element.Target is ICssAnonymousBox or ICssGeneratedContentBox or ICssStyledBox) return;
        var state = element.CssRuntimeState;
        state?.ContainerDependent?.Reset();
        state?.FontDependency?.Reset();
        state?.MediaPreferenceDependency?.Reset();
        state?.SelectorDependent?.Reset();
        var registrations = CssRegisteredProperties.For(CssSelection.Origin(element) ?? element);
        if (registrations.Count > 0 || state?.RegisteredProperties is { Count: > 0 })
        {
            state ??= EnsureState(element);
            state.RegisteredProperties = registrations;
        }
        var inlineState = CssFirstLine.AliasOrigin(element)?.CssRuntimeState ?? state;
        if (inlineState?.InlineText is { } inlineText && inlineState.InlineVersion != CssPropertyRegistry.Version)
        {
            inlineState.InlineDeclarations = GetOrCompileInline(inlineText);
            inlineState.InlineVersion = CssPropertyRegistry.Version;
        }

        var inline = inlineState?.InlineDeclarations;

        List<MatchedRule>? matched = null;
        var scopeInfo = default(ScopeInfo);
        if (CssMatcher.IsCssMatchable(element))
        {
            matched = CollectMatchedRules(element, ref scopeInfo);
        }
        if (CssGeneratedContent.Kind(element).IsMarker())
            (matched ??= []).Insert(0, new(int.MinValue, 0, long.MinValue, CssListProperties.MarkerDefaults, false, [-1]));
        state = element.CssRuntimeState;

        if ((matched is null || matched.Count == 0) && inline is not { Length: > 0 })
        {
            // Nothing applies; clear whatever CSS previously owned (DP layers AND layout state).
            if (state?.Applied is { Count: > 0 } || state?.AppliedLayout is not null ||
                state?.CustomProperties is { Count: > 0 } || registrations.Count > 0 ||
                CssMatcher.CssAncestor(element)?.CssRuntimeState?.CustomProperties is { Count: > 0 } || CssSelection.IsProjection(element))
            {
                ApplyMergedDeclarations(element, Array.Empty<MergedDeclaration>());
            }

            if (state is not null)
            {
                state.CascadeVersion = s_cascadeVersion;
                UpdateDependencyTracking(element, state, in scopeInfo);
            }
            else if (NeedsTracking(in scopeInfo))
            {
                UpdateDependencyTracking(element, EnsureState(element), in scopeInfo);
            }

            CssGeneratedContent.Update(element, scopeInfo.GeneratedTargets, scopeInfo.TypographySignature);
            if (!CssFirstLine.IsProjection(element) && !CssSelection.IsProjection(element) && CssFirstLetter.Origin(element.Target) is null) CssCounters.NoteEvaluated(element);
            return;
        }

        var candidates = new Dictionary<string, List<CascadeCandidate>>(StringComparer.Ordinal);
        var needsStartingStyle = element.Target is UIElement ui &&
            (state is { HasAppliedStyle: true } ? !state.HadRenderedStyle :
                !ui.IsArrangeValid || ui.Visibility == Visibility.Collapsed);
        var startingCandidates = needsStartingStyle && matched?.Any(static match => match.Rule.StartingStyle) == true
            ? new Dictionary<string, List<CascadeCandidate>>(StringComparer.Ordinal) : null;
        List<CascadeCandidate>? boxEdges = null;
        List<CascadeCandidate>? startingBoxEdges = null;
        var needsDeferredCascade = false;
        void AddCandidate(CascadeCandidate candidate,
            Dictionary<string, List<CascadeCandidate>> destination, ref List<CascadeCandidate>? edges)
        {
            if (candidate.Declaration.Value is CssPendingSubstitution pending &&
                CssCustomProperties.ContainsSubstitution(pending.RawValue) ||
                candidate.Declaration.Value is CssCustomPropertyValue custom &&
                CssCustomProperties.ContainsSubstitution(custom.RawValue)) needsDeferredCascade = true;
            if (CssLogicalBoxEdges.IsMappedProperty(candidate.Declaration.Name))
            {
                (edges ??= []).Add(candidate);
                return;
            }
            // In the supported horizontal writing mode, each logical property
            // shares a computed value with its physical counterpart. Cascade
            // both names together, including revert-layer in the same layer.
            var axis = candidate.Declaration.Name switch
            {
                "overflow-inline" => "overflow-x",
                "overflow-block" => "overflow-y",
                "inline-size" => "width",
                "block-size" => "height",
                "min-inline-size" => "min-width",
                "min-block-size" => "min-height",
                "max-inline-size" => "max-width",
                "max-block-size" => "max-height",
                _ => candidate.Declaration.Name,
            };
            if (!destination.TryGetValue(axis, out var group)) destination[axis] = group = [];
            group.Add(candidate);
        }

        var nextRuleId = 0;
        if (matched is { Count: > 0 })
        {
            // Ascending order: later entries overwrite earlier ones during the merge.
            matched.Sort(static (a, b) =>
            {
                var byScope = a.ScopeRank.CompareTo(b.ScopeRank);
                if (byScope != 0)
                {
                    return byScope;
                }

                var bySpecificity = a.Specificity.CompareTo(b.Specificity);
                return bySpecificity != 0 ? bySpecificity : a.OrderKey.CompareTo(b.OrderKey);
            });

            foreach (var match in matched)
            {
                var ruleId = nextRuleId++;
                foreach (var declaration in GetCompiledDeclarations(match.Rule))
                {
                    var candidate = new CascadeCandidate(declaration, match.FromState, match.ScopeRank,
                        match.Specificity, match.OrderKey, match.LayerKey, false, ruleId, match.Proximity);
                    if (!match.Rule.StartingStyle) AddCandidate(candidate, candidates, ref boxEdges);
                    if (startingCandidates is not null)
                        AddCandidate(candidate, startingCandidates, ref startingBoxEdges);
                }
            }
        }

        if (inline is { Length: > 0 })
        {
            // Inline is the highest cascade origin short of !important.
            var ruleId = nextRuleId;
            foreach (var declaration in inline)
            {
                var candidate = new CascadeCandidate(declaration, false, int.MaxValue, int.MaxValue, long.MaxValue, [], true, ruleId);
                AddCandidate(candidate, candidates, ref boxEdges);
                if (startingCandidates is not null)
                    AddCandidate(candidate, startingCandidates, ref startingBoxEdges);
            }
        }

        var merged = MergeCandidates(candidates, element);
        ApplyMergedDeclarations(element, merged, boxEdges,
            cascadeCandidates: needsDeferredCascade ? candidates : null);
        if (startingCandidates is not null && element.Target is UIElement startingElement &&
            startingElement.Visibility != Visibility.Collapsed &&
            startingElement.GetValue(CssTransitions.DataProperty) is CssTransitionData)
        {
            var starting = MergeCandidates(startingCandidates, element);
            var preview = PreviewMergedDeclarations(element, starting, startingBoxEdges,
                needsDeferredCascade ? startingCandidates : null);
            foreach (var (property, value) in preview.Values)
            {
                if (CssTransitions.IsConfiguration(property) || Equals(value.Value, element.GetValue(property))) continue;
                startingElement.TryStartCssStartingTransition(property, value.Value, element.GetValue(property));
            }
        }
        var finalState = EnsureState(element);
        finalState.CascadeVersion = s_cascadeVersion;
        UpdateDependencyTracking(element, finalState, in scopeInfo);
        CssGeneratedContent.Update(element, scopeInfo.GeneratedTargets, scopeInfo.TypographySignature);
        if (!CssFirstLine.IsProjection(element) && !CssSelection.IsProjection(element) && CssFirstLetter.Origin(element.Target) is null) CssCounters.NoteEvaluated(element);
    }

    private static List<MergedDeclaration> MergeCandidates(
        Dictionary<string, List<CascadeCandidate>> candidates, CssNode element, bool resolveVariables = false,
        IReadOnlyDictionary<string, CssCustomPropertyValue>? selectedCustom = null,
        IReadOnlyDictionary<string, CssPropertyRegistration>? registrations = null)
    {
        var merged = new List<MergedDeclaration>();
        foreach (var group in candidates.Values)
        {
            if (SelectCandidate(group, element, resolveVariables, selectedCustom, registrations) is { } winner)
                merged.Add(new MergedDeclaration(winner.Declaration, winner.FromState));
        }

        return merged;
    }

    private static bool SameMergedDeclarations(IReadOnlyList<MergedDeclaration> left,
        IReadOnlyList<MergedDeclaration> right)
    {
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (a.FromState != b.FromState || a.Declaration.Name != b.Declaration.Name ||
                !ReferenceEquals(a.Declaration.Value, b.Declaration.Value) ||
                a.Declaration.Important != b.Declaration.Important ||
                a.Declaration.SourceOrder != b.Declaration.SourceOrder)
                return false;
        }
        return true;
    }

    private static CascadeCandidate? SelectCandidate(List<CascadeCandidate> candidates, CssNode element,
        bool resolveVariables = false, IReadOnlyDictionary<string, CssCustomPropertyValue>? selectedCustom = null,
        IReadOnlyDictionary<string, CssPropertyRegistration>? registrations = null)
    {
        var group = new List<CascadeCandidate>(candidates);
        group.Sort(static (a, b) => CompareCandidates(b, a));
        List<int[]>? revertedImportantLayers = null;
        while (group.Count > 0)
        {
            var winner = group[0];
            var revert = winner.Declaration.Value as CssRevertValue ??
                SubstitutedRevert(winner, element, resolveVariables, selectedCustom, registrations);
            if (revert is null) return winner;
            switch (revert.Kind)
            {
                case CssRevertKind.Rule:
                    if (winner.Declaration.Important)
                        (revertedImportantLayers ??= []).Add(winner.Layer);
                    group.RemoveAll(candidate => candidate.RuleId == winner.RuleId);
                    break;
                case CssRevertKind.Layer:
                    // The tentative revert-rule cycle test treats a normal layer
                    // rollback into an earlier important revert-rule as unset.
                    if (!winner.Declaration.Important && revertedImportantLayers is not null &&
                        revertedImportantLayers.Any(layer => CssLayerOrder.Compare(layer, winner.Layer) < 0))
                        return null;
                    group.RemoveAll(candidate => candidate.Layer.SequenceEqual(winner.Layer));
                    break;
                default:
                    // Marker defaults model the UA origin. Author-origin revert
                    // must retain them instead of inheriting the principal text.
                    return CssGeneratedContent.Kind(element).IsMarker()
                        ? group.FirstOrDefault(candidate => candidate.ScopeRank == int.MinValue) : null;
            }
        }
        return null;
    }

    private static CssRevertValue? SubstitutedRevert(CascadeCandidate candidate, CssNode element,
        bool resolveVariables, IReadOnlyDictionary<string, CssCustomPropertyValue>? selectedCustom,
        IReadOnlyDictionary<string, CssPropertyRegistration>? registrations)
    {
        if (candidate.Declaration.Value is CssRawCascadeValue raw)
        {
            if (!resolveVariables || !CssCustomProperties.TrySubstitute(raw.Text, element, out var value, candidate.Declaration.Name)) return null;
            return CssPropertyMetadata.WideKeyword(value) is { } keyword && keyword.StartsWith("revert", StringComparison.Ordinal) ? CssRevertValue.FromKeyword(keyword) : null;
        }
        if (candidate.Declaration.Value is CssCustomPropertyValue custom)
        {
            if (!resolveVariables || selectedCustom is null ||
                !CssCustomProperties.ContainsSubstitution(custom.RawValue) &&
                !TryReadFirstValid(custom.RawValue, out _) ||
                IsCyclicCustomCandidate(candidate.Declaration.Name, custom, selectedCustom) ||
                !CssCustomProperties.TrySubstitute(custom.RawValue, element, out var computed, candidate.Declaration.Name))
                return null;
            var selections = 0;
            while (TryReadFirstValid(computed, out var candidates))
            {
                if (++selections > 32) return null;
                var selected = candidates?.FirstOrDefault(value =>
                    CssCustomProperties.IsValidFirstValidCandidate(value) &&
                    (registrations is null || !registrations.TryGetValue(candidate.Declaration.Name, out var registration) ||
                     registration.Syntax.Universal || CssPropertyMetadata.IsWideKeyword(value) ||
                     CssCustomProperties.ContainsSubstitution(value) ||
                     TryReadFirstValid(value, out var nested) && nested is not null ||
                     registration.Syntax.TryCompute(value,
                         new CssPropertyValueContext(BuildLengthContext(element)), out _)));
                if (selected is null || !CssCustomProperties.TrySubstitute(selected, element,
                        out computed, candidate.Declaration.Name)) return null;
            }
            if (CssCustomProperties.ContainsAttributeFunction(computed) &&
                !CssAttributeSubstitution.TrySubstitute(computed, element,
                    BuildLengthContext(element), out computed, namespaces: custom.Namespaces)) return null;
            return CssPropertyMetadata.WideKeyword(computed) is { } customKeyword &&
                customKeyword.StartsWith("revert", StringComparison.Ordinal)
                ? CssRevertValue.FromKeyword(customKeyword) : null;
        }
        if (candidate.Declaration.Value is not CssPendingSubstitution pending ||
            !resolveVariables && CssCustomProperties.ContainsSubstitution(pending.RawValue)) return null;
        var attribute = CssCustomProperties.ContainsAttributeFunction(pending.RawValue);
        if (!CssCustomProperties.ContainsSubstitution(pending.RawValue)) return null;
        if (!CssCustomProperties.TrySubstitute(pending.RawValue, element, out var expanded, candidate.Declaration.Name) ||
            attribute && !CssAttributeSubstitution.TrySubstitute(expanded, element,
                BuildLengthContext(element), out expanded, namespaces: pending.Namespaces)) return null;
        return RevertFromExpanded(pending.Property, candidate.Declaration.Name, expanded,
            element, pending.Namespaces);
    }

    private static CssRevertValue? RevertFromExpanded(string property, string longhand,
        string value, CssNode element, CssNamespaceContext? namespaces, int depth = 0)
    {
        if (CssPropertyMetadata.WideKeyword(value) is { } keyword &&
            keyword.StartsWith("revert", StringComparison.Ordinal))
            return CssRevertValue.FromKeyword(keyword);
        if (depth >= 32 || !TryReadFirstValid(value, out var candidates) || candidates is null)
            return null;

        var compiled = CompileDeclarations(
            [new CssDeclaration { PropertyName = property, RawValue = value }],
            new CssCompileContext { Namespaces = namespaces }, reportDiagnostics: false);
        foreach (var declaration in compiled)
        {
            if (declaration.Name != longhand) continue;
            if (declaration.Value is CssRevertValue revert) return revert;
            if (declaration.Value is not CssPendingSubstitution pending ||
                !CssCustomProperties.TrySubstitute(pending.RawValue, element,
                    out var expanded, property) ||
                !CssAttributeSubstitution.TrySubstitute(expanded, element,
                    BuildLengthContext(element), out expanded, namespaces: namespaces))
                return null;
            return RevertFromExpanded(property, longhand, expanded, element, namespaces, depth + 1);
        }
        return null;
    }

    private static bool IsCyclicCustomCandidate(string name, CssCustomPropertyValue candidate,
        IReadOnlyDictionary<string, CssCustomPropertyValue> selectedCustom)
    {
        // Check this candidate's graph, not the graph of the previously selected
        // declaration. A cycle stays invalid even when a var() fallback is a keyword.
        var pending = new Stack<string>(CssCustomProperties.References(candidate.RawValue));
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (pending.Count > 0)
        {
            var dependency = pending.Pop();
            if (dependency == name) return true;
            if (!visited.Add(dependency) ||
                !selectedCustom.TryGetValue(dependency, out var local)) continue;
            foreach (var reference in CssCustomProperties.References(local.RawValue)) pending.Push(reference);
        }
        return false;
    }


    private static int CompareCandidates(CascadeCandidate a, CascadeCandidate b)
    {
        var comparison = a.Declaration.Important.CompareTo(b.Declaration.Important);
        if (comparison != 0) return comparison;
        comparison = b.PresentationHint.CompareTo(a.PresentationHint);
        if (comparison != 0) return comparison;
        comparison = a.Inline.CompareTo(b.Inline);
        if (comparison != 0) return comparison;
        comparison = CssLayerOrder.Compare(a.Layer, b.Layer);
        if (comparison != 0) return a.Declaration.Important ? -comparison : comparison;
        comparison = a.ScopeRank.CompareTo(b.ScopeRank);
        if (comparison != 0) return comparison;
        comparison = a.Specificity.CompareTo(b.Specificity);
        if (comparison != 0) return comparison;
        comparison = b.Proximity.CompareTo(a.Proximity);
        if (comparison != 0) return comparison;
        comparison = a.Order.CompareTo(b.Order);
        return comparison != 0 ? comparison : a.Declaration.SourceOrder.CompareTo(b.Declaration.SourceOrder);
    }

    private static List<MatchedRule>? CollectMatchedRules(CssNode element, ref ScopeInfo scopeInfo)
    {
        List<MatchedRule>? matched = null;
        var scopeRank = 0;
        MatchSheets(element, CssInitialLetterProperties.LanguageDefaults, int.MinValue, ref matched, ref scopeInfo,
            requiredSubject: CssInitialLetterProperties.LanguageDeclarationSelector);

        var applicationSheets = ApplicationStyleSheetsProvider?.Invoke();
        if (applicationSheets is { Count: > 0 })
        {
            MatchSheets(element, applicationSheets, scopeRank, ref matched, ref scopeInfo);
        }

        scopeRank++;

        // Ancestor-scoped sheets: farthest first so nearer scopes rank higher.
        List<CssNode>? scopedAncestors = null;
        for (var current = CssSelection.Origin(element) ?? CssFirstLine.RuleOrigin(element) ?? element; current is not null; current = CssMatcher.CssAncestor(current))
        {
            if (current.CssRuntimeState?.ScopedStyleSheets is { Count: > 0 })
            {
                (scopedAncestors ??= new List<CssNode>()).Add(current);
            }
        }

        if (scopedAncestors is not null)
        {
            for (var i = scopedAncestors.Count - 1; i >= 0; i--)
            {
                MatchSheets(element, scopedAncestors[i].CssRuntimeState!.ScopedStyleSheets!, scopeRank++,
                    ref matched, ref scopeInfo, scopedAncestors[i]);
            }
        }

        return matched;
    }

    private static void MatchSheets(
        CssNode element,
        IReadOnlyList<CssStyleSheet> sheets,
        int scopeRank,
        ref List<MatchedRule>? matched,
        ref ScopeInfo scopeInfo, CssNode? scopeRoot = null, bool snapshot = false, CssSelector? requiredSubject = null)
    {
        var subject = CssSelection.Origin(element) ?? CssFirstLine.RuleOrigin(element) ?? element;
        CssMatchSession? session = null;
        for (var sheetIndex = 0; sheetIndex < sheets.Count; sheetIndex++)
        {
            var sheet = sheets[sheetIndex];
            if (requiredSubject is not null)
            {
                var requiredContext = new CssMatchContext(scopeRoot, scopeRoot,
                    Observer: snapshot ? null : CssSelectorDependencies.For(element));
                if (!CssMatcher.Matches(element, requiredSubject, evaluateStates: false, requiredContext)) continue;
            }
            foreach (var layer in sheet.Layers)
                if (layer.Condition is null || layer.Condition.Evaluate(subject))
                    (scopeInfo.Layers ??= new CssLayerOrder()).GetKey(layer.Name);
            scopeInfo.AncestorStates |= sheet.AncestorStateUnion;
            scopeInfo.AnyStates |= sheet.AnyStateUnion;
            scopeInfo.UsesId |= sheet.UsesId;
            if (sheet.HasStructuralDependencies)
            {
                scopeInfo.Structural = true;
                if (!snapshot) s_structuralSelectors = true;
                scopeInfo.IncludeAttributes(sheet.StructuralAttributeNames);
            }
            foreach (var rule in sheet.Rules)
            {
                var bestSpecificity = -1;
                var bestFromState = false;
                var bestProximity = int.MaxValue;
                if (rule.Scope is not null || rule.HasNestedSelectors) session ??= new();
                var observer = !snapshot && (rule.HasStructuralDependencies || rule.HasStateSelectors) ? CssSelectorDependencies.For(element) : null;
                var baseContext = new CssMatchContext(scopeRoot, scopeRoot, Session: session, Observer: observer);
                var scopeStates = rule.Scope?.Selectors().Any(s => s.HasAnyState) == true;
                var bindings = rule.Scope?.Bindings(subject, scopeRoot, true, session!, observer);
                int contextCount = bindings?.Count ?? 1;
                for (int contextIndex = 0; contextIndex < contextCount; contextIndex++)
                {
                    var binding = bindings?[contextIndex];
                    var context = binding is null ? baseContext : baseContext with { Scope = binding.Root, Bindings = binding };
                    var proximity = binding is null ? int.MaxValue : CssScopeRule.Distance(subject, binding.Root);
                    foreach (var selector in rule.Selectors)
                    {
                        if (selector.PseudoElement != CssPseudoElement.None && CssGeneratedContent.Kind(element) == CssPseudoElement.None)
                        {
                            if (CssMatcher.MatchesOrigin(element, selector, false, context))
                            {
                                scopeInfo.GeneratedTargets |= selector.PseudoElement;
                                scopeInfo.SelfStates |= selector.RightmostStates;
                                if ((selector.PseudoElement & (CssPseudoElement.FirstLine | CssPseudoElement.FirstLetter)) != 0 &&
                                    CssMatcher.MatchesOrigin(element, selector, true, context) &&
                                    (rule.Condition is null || rule.Condition.Evaluate(subject)))
                                    scopeInfo.TypographySignature = HashCode.Combine(scopeInfo.TypographySignature,
                                        System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(rule), selector.Specificity, scopeRank, proximity);
                            }
                            continue;
                        }
                        if (selector.PseudoElement == CssPseudoElement.Marker &&
                            CssGeneratedContent.Kind(element) is CssPseudoElement.Before or CssPseudoElement.After)
                        {
                            if (CssMatcher.MatchesOrigin(element, selector, false, context))
                            {
                                scopeInfo.GeneratedTargets |= CssPseudoElement.Marker;
                                scopeInfo.SelfStates |= selector.RightmostStates;
                            }
                            continue;
                        }
                        var canImprove = selector.Specificity > bestSpecificity || selector.Specificity == bestSpecificity && proximity < bestProximity;
                        if (!selector.HasAnyState)
                        {
                            if (canImprove && CssMatcher.Matches(element, selector, evaluateStates: false, context))
                            {
                                bestSpecificity = selector.Specificity;
                                bestFromState = scopeStates; bestProximity = proximity;
                            }
                            continue;
                        }

                        // Track subject states independently of their current truth value.
                        if (!CssMatcher.Matches(element, selector, evaluateStates: false, context)) continue;
                        scopeInfo.SelfStates |= selector.RightmostStates;
                        if (canImprove && CssMatcher.Matches(element, selector, evaluateStates: true, context))
                        {
                            bestSpecificity = selector.Specificity;
                            bestFromState = true; bestProximity = proximity;
                        }
                    }
                }

                if (bestSpecificity >= 0 && (rule.Condition is null || rule.Condition.Evaluate(subject)))
                {
                    scopeInfo.TypographySignature = HashCode.Combine(scopeInfo.TypographySignature,
                        System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(rule), bestSpecificity, scopeRank, bestProximity);
                    int[] layerKey = rule.LayerName is null ? [] : (scopeInfo.Layers ??= new CssLayerOrder()).GetKey(rule.LayerName);
                    (matched ??= new List<MatchedRule>()).Add(new MatchedRule(
                        scopeRank, bestSpecificity, ((long)sheetIndex << 32) | (uint)rule.RuleIndex, rule, bestFromState, layerKey, bestProximity));
                }
            }
        }
    }

    // ── Dynamic-state dependency tracking ──────────────────────────────────────────────

    private static void UpdateDependencyTracking(
        CssNode element, CssElementState state, in ScopeInfo scopeInfo)
    {
        state.SelfStates = scopeInfo.SelfStates;
        state.ScopeAncestorStates = scopeInfo.AncestorStates;
        state.ScopeStates = scopeInfo.AnyStates;
        state.ScopeUsesId = scopeInfo.UsesId;
        state.StructuralDependencies = scopeInfo.Structural;
        state.NativeAttributeNames = scopeInfo.AttributeNames;
        if (scopeInfo.AttributeNames is { Count: > 0 } attributes)
        {
            state.NativeAttributeValues ??= new(StringComparer.Ordinal);
            foreach (var name in attributes)
                if (CssDependencyPropertyLookup.Find(element.GetType(), name) is { } property)
                    state.NativeAttributeValues[name] = element.HasLocalValue(property) ? element.GetValue(property) : DependencyProperty.UnsetValue;
        }

        var needed = NeedsTracking(in scopeInfo);
        if (needed)
        {
            if (state.Handler is null)
            {
                var handler = CreateStateHandler(element);
                state.Handler = handler;
                element.PropertyChangedInternal += handler;
            }
        }
        else if (state.Handler is not null)
        {
            element.PropertyChangedInternal -= state.Handler;
            state.Handler = null;
        }
    }

    /// <summary>
    /// Whether the element needs a PropertyChangedInternal subscription. Effective IsEnabled
    /// reaches descendants without their own DP notifications, so a subject-position
    /// :disabled/:enabled anywhere in scope requires the subscription on every element
    /// (the ancestor whose IsEnabled flips then refreshes its subtree).
    /// </summary>
    private static bool NeedsTracking(in ScopeInfo scopeInfo)
        => scopeInfo.SelfStates != CssStateMask.None ||
           scopeInfo.AncestorStates != CssStateMask.None ||
           (scopeInfo.AnyStates & CssStateMask.Enabled) != 0 ||
           scopeInfo.UsesId || scopeInfo.Structural;

    private static Action<DependencyProperty, object?, object?> CreateStateHandler(CssNode element)
        => (dp, _, _) => OnTrackedPropertyChanged(element, dp);

    private static void OnTrackedPropertyChanged(CssNode element, DependencyProperty dp)
    {
        var state = element.CssRuntimeState;
        if (state is null)
        {
            return;
        }

        if (state.StructuralDependencies)
        {
            // Structural selectors require broad invalidation only for states
            // actually used in this scope. A scrollbar's Value/Minimum/Maximum
            // updates otherwise re-cascade the whole window on every scroll tick
            // merely because an unrelated [attribute] selector exists.
            if ((MapStateMask(dp) & state.ScopeStates) != CssStateMask.None ||
                dp.Name == "Name") InvalidateSelectorDependents(element);
            else if (state.NativeAttributeNames?.Contains(dp.Name) == true)
            {
                var current = element.HasLocalValue(dp) ? element.GetValue(dp) : DependencyProperty.UnsetValue;
                if (state.NativeAttributeValues is null || !state.NativeAttributeValues.TryGetValue(dp.Name, out var previous) || !Equals(current, previous))
                {
                    (state.NativeAttributeValues ??= new(StringComparer.Ordinal))[dp.Name] = current;
                    InvalidateSelectorDependents(element);
                }
            }
            return;
        }

        if (ReferenceEquals(dp, FrameworkElement.NameProperty))
        {
            if (state.ScopeUsesId)
            {
                CssEvaluationScheduler.InvalidateSubtree(element);
            }

            return;
        }

        var mask = MapStateMask(dp);
        if (mask == CssStateMask.None)
        {
            return;
        }

        // Effective IsEnabled propagates down the tree without per-descendant DP change
        // notifications, so :disabled/:enabled anywhere requires a subtree refresh.
        if (ReferenceEquals(dp, UIElement.IsEnabledProperty))
        {
            CssEvaluationScheduler.InvalidateSubtree(element);
            return;
        }

        var affectsSubtree = (state.ScopeAncestorStates & mask) != 0;
        var affectsSelf = (state.SelfStates & mask) != 0;
        if (affectsSubtree)
        {
            CssEvaluationScheduler.InvalidateSubtree(element);
        }
        else if (affectsSelf)
        {
            CssEvaluationScheduler.InvalidateElement(element);
        }
    }

    private static CssStateMask MapStateMask(DependencyProperty dp)
    {
        if (ReferenceEquals(dp, UIElement.IsMouseOverProperty))
        {
            return CssStateMask.Hover;
        }

        if (ReferenceEquals(dp, UIElement.IsPressedProperty))
        {
            return CssStateMask.Active;
        }

        if (ReferenceEquals(dp, UIElement.IsFocusedProperty))
        {
            return CssStateMask.Focus;
        }

        if (ReferenceEquals(dp, UIElement.IsKeyboardFocusedProperty))
        {
            return CssStateMask.KeyboardFocus;
        }

        if (ReferenceEquals(dp, UIElement.IsKeyboardFocusWithinProperty))
        {
            return CssStateMask.FocusWithin;
        }

        if (ReferenceEquals(dp, UIElement.IsEnabledProperty))
        {
            return CssStateMask.Enabled;
        }

        if (dp.Name is "IsChecked" or "IsSelected" or "IsIndeterminate" or "IsCheckable" or "MarkerKind")
        {
            return CssStateMask.Checked;
        }

        if (dp.Name is "IsOpen" or "IsDropDownOpen" or "IsSubmenuOpen" or "IsPaneOpen" or "IsExpanded")
        {
            return CssStateMask.Open;
        }

        if (ReferenceEquals(dp, Jalium.UI.Controls.Button.IsDefaultProperty))
        {
            return CssStateMask.Default;
        }

        if (ReferenceEquals(dp, Jalium.UI.Window.WindowStateProperty))
        {
            return CssStateMask.Presentation;
        }

        if (ReferenceEquals(dp, Jalium.UI.Controls.MediaElement.IsMutedProperty))
        {
            return CssStateMask.Media;
        }

        if (ReferenceEquals(dp, Jalium.UI.Automation.AutomationProperties.IsRequiredForFormProperty))
        {
            return CssStateMask.Optionality;
        }

        if (dp.Name == "IsReadOnly")
        {
            return CssStateMask.Mutability;
        }

        if (ReferenceEquals(dp, Validation.HasErrorProperty) || ReferenceEquals(dp, Validation.ErrorsProperty))
        {
            return CssStateMask.Validity;
        }

        if (dp.Name == "IsEditable")
        {
            return CssStateMask.Placeholder | CssStateMask.Mutability;
        }

        if (dp.Name is "PlaceholderText" or "Text" or "SelectedTime" or "SelectedItem" or "SearchText")
        {
            return CssStateMask.Placeholder | (dp.Name == "Text" ? CssStateMask.Range : CssStateMask.None);
        }

        if (dp.Name is "Value" or "Minimum" or "Maximum" or "RangeStart" or "RangeEnd" or
            "SelectedDate" or "DisplayDateStart" or "DisplayDateEnd")
        {
            return CssStateMask.Range;
        }

        return CssStateMask.None;
    }

    private static CssCompiledDeclaration[] GetCompiledDeclarations(CssRule rule)
    {
        if (rule.ExpandedDeclarations is CssCompiledDeclaration[] cached &&
            rule.ExpandedVersion == CssPropertyRegistry.Version)
        {
            return cached;
        }

        var compiled = CompileDeclarations(new List<CssDeclaration>(rule.Declarations),
            new CssCompileContext { BaseUri = rule.BaseUri, ResourceResolver = rule.ResourceResolver, Namespaces = rule.Namespaces });
        rule.ExpandedDeclarations = compiled;
        rule.ExpandedVersion = CssPropertyRegistry.Version;
        return compiled;
    }

    /// <summary>
    /// Compiles syntax-level declarations: registry lookup, shorthand expansion, then a
    /// per-longhand merge (later wins; !important is not displaced by a later normal value).
    /// </summary>
    internal static CssCompiledDeclaration[] CompileDeclarations(List<CssDeclaration> declarations,
        CssCompileContext? compileContext = null, int firstValidDepth = 0, bool reportDiagnostics = true)
    {
        compileContext ??= CssCompileContext.Default;
        if (declarations.Count == 0)
        {
            return Array.Empty<CssCompiledDeclaration>();
        }

        var expanded = new List<CssCompiledDeclaration>(declarations.Count);
        List<CssCompiledDeclaration>? shorthandBuffer = null;
        foreach (var declaration in declarations)
        {
            if (declaration.PropertyName.StartsWith("--", StringComparison.Ordinal))
            {
                var keyword = CssPropertyMetadata.WideKeyword(declaration.RawValue) ?? declaration.RawValue.Trim();
                expanded.Add(new CssCompiledDeclaration(declaration.PropertyName,
                    keyword is "revert" or "revert-layer" or "revert-rule"
                        ? CssRevertValue.FromKeyword(keyword)
                        : new CssCustomPropertyValue(declaration.RawValue, compileContext.BaseUri, compileContext.Namespaces), declaration.Important));
                continue;
            }
            var descriptor = CssPropertyRegistry.LookupForCompile(declaration.PropertyName, out var canonicalName);
            if (descriptor is null)
            {
                if (reportDiagnostics)
                    CssDiagnostics.Report(
                        declaration.PropertyName, CssDiagnosticReason.UnknownProperty, null,
                        "no CSS mapping and no kebab-case dependency-property form; declaration skipped");
                continue;
            }

            if (descriptor.Kind == CssPropertyKind.Unsupported)
            {
                if (reportDiagnostics)
                    CssDiagnostics.Report(
                        declaration.PropertyName, CssDiagnosticReason.UnsupportedProperty, null,
                        descriptor.UnsupportedReason ?? "not supported");
                continue;
            }

            if (TryReadFirstValid(declaration.RawValue, out var candidates))
            {
                if (candidates is null)
                {
                    if (reportDiagnostics) ReportInvalidValue(declaration);
                    continue;
                }

                CssCompiledDeclaration[]? selected = null;
                if (firstValidDepth < 32)
                    foreach (var candidate in candidates)
                    {
                        if (!CssDeclarationValueSyntax.IsValid(candidate)) continue;
                        var compiled = CompileDeclarations(
                            [new CssDeclaration { PropertyName = declaration.PropertyName,
                                RawValue = candidate, Important = declaration.Important }],
                            compileContext, firstValidDepth + 1, reportDiagnostics: false);
                        if (compiled.Length == 0) continue;
                        selected = compiled;
                        break;
                    }

                if (selected is not null) expanded.AddRange(selected);
                else
                    foreach (var longhand in CssPropertyMetadata.Longhands(canonicalName))
                        expanded.Add(new CssCompiledDeclaration(longhand,
                            new CssWideValue(longhand, "unset"), declaration.Important));
                continue;
            }

            if (CssPropertyMetadata.WideKeyword(declaration.RawValue) is { } wideKeyword)
            {
                foreach (var longhand in CssPropertyMetadata.Longhands(canonicalName))
                    expanded.Add(new CssCompiledDeclaration(longhand,
                        wideKeyword.StartsWith("revert", StringComparison.Ordinal)
                            ? CssRevertValue.FromKeyword(wideKeyword)
                            : new CssWideValue(longhand, wideKeyword), declaration.Important));
                continue;
            }
            if (!CssCustomProperties.HasValidNumericRandomFunctions(declaration.RawValue))
            {
                if (reportDiagnostics) ReportInvalidValue(declaration);
                continue;
            }
            if (CssCustomProperties.ContainsSubstitution(declaration.RawValue))
            {
                if (!CssCustomProperties.HasValidAttributeFunctions(declaration.RawValue) ||
                    !CssCustomProperties.HasValidEnvironmentFunctions(declaration.RawValue))
                {
                    if (reportDiagnostics) ReportInvalidValue(declaration);
                    continue;
                }
                foreach (var longhand in CssPropertyMetadata.Longhands(canonicalName))
                    expanded.Add(new CssCompiledDeclaration(longhand,
                        new CssPendingSubstitution(canonicalName, declaration.RawValue, longhand, compileContext), declaration.Important));
                continue;
            }

            var numericContext = new CssNumericReadContext(compileContext.NumericLengths);
            var reader = new CssTokenReader(declaration.RawValue, numericContext);
            if (descriptor.Kind == CssPropertyKind.Shorthand)
            {
                shorthandBuffer ??= new List<CssCompiledDeclaration>(8);
                shorthandBuffer.Clear();
                if (!descriptor.Expand!(ref reader, compileContext, shorthandBuffer))
                {
                    if (reportDiagnostics) ReportInvalidValue(declaration);
                    continue;
                }

                foreach (var longhand in shorthandBuffer)
                {
                    expanded.Add(numericContext.RequiresRuntime
                        ? new CssCompiledDeclaration(longhand.Name,
                            new CssNumericDeclarationValue(canonicalName, declaration.RawValue, longhand.Name, compileContext.BaseUri), declaration.Important)
                        : longhand.WithImportant(declaration.Important));
                }
            }
            else
            {
                var value = descriptor.Parse!(ref reader, compileContext);
                if (value is null)
                {
                    if (reportDiagnostics) ReportInvalidValue(declaration);
                    continue;
                }

                expanded.Add(new CssCompiledDeclaration(canonicalName, numericContext.RequiresRuntime
                    ? new CssNumericDeclarationValue(canonicalName, declaration.RawValue, canonicalName, compileContext.BaseUri) : value, declaration.Important));
            }
        }

        // Per-longhand merge within one declaration block: later wins, !important protected.
        var indexByName = new Dictionary<string, int>(expanded.Count, StringComparer.Ordinal);
        var merged = new List<CssCompiledDeclaration>(expanded.Count);
        for (var order = 0; order < expanded.Count; order++)
        {
            var declaration = expanded[order].WithSourceOrder(order);
            if (indexByName.TryGetValue(declaration.Name, out var existing))
            {
                if (merged[existing].Important && !declaration.Important)
                {
                    continue;
                }

                merged[existing] = declaration;
            }
            else
            {
                indexByName[declaration.Name] = merged.Count;
                merged.Add(declaration);
            }
        }

        return merged.ToArray();
    }

    internal static bool TryReadFirstValid(string value, out List<string>? candidates)
    {
        candidates = null;
        var reader = new CssTokenReader(value);
        if (!reader.TryReadFunction(out var name, out var arguments) ||
            !name.Equals("first-valid", StringComparison.OrdinalIgnoreCase) || !reader.AtEnd)
            return false;

        var parsed = new List<string>();
        while (arguments.TryReadUntilTopLevelComma(out var candidate))
        {
            if (candidate.IsEmpty || parsed.Count >= 4096) return true;
            // A braced free-form argument keeps its internal commas; the braces
            // delimit the argument and are not part of the chosen CSS value.
            var normalized = CssParser.StripComments(candidate).Trim();
            parsed.Add(!normalized.IsEmpty && normalized[0] == '{'
                ? normalized.Length > 1 && normalized[^1] == '}'
                    ? normalized[1..^1].ToString() : string.Empty
                : candidate.ToString());
            if (arguments.AtEnd)
            {
                candidates = parsed;
                return true;
            }
            if (!arguments.TryReadComma()) return true;
        }
        return true;
    }

    private static void ReportInvalidValue(CssDeclaration declaration)
    {
        var preview = declaration.RawValue.Length <= 64
            ? declaration.RawValue
            : declaration.RawValue[..64] + "…";
        CssDiagnostics.Report(
            declaration.PropertyName, CssDiagnosticReason.InvalidValue, null,
            $"value '{preview}' could not be parsed; declaration dropped");
    }

    // ── Application of merged declarations ─────────────────────────────────────────────

    private static FlowDirection ResolveBoxDirection(CssNode element,
        IReadOnlyList<MergedDeclaration> declarations, CssLengthContext lengths)
    {
        var property = FrameworkElement.FlowDirectionProperty;
        if (element.HasLocalOrAnimatedValue(property) && element.GetValue(property) is FlowDirection local)
            return local;

        var authored = declarations.FirstOrDefault(static item => item.Declaration.Name == "direction");
        FlowDirection? css = null;
        if (authored.Declaration.Value is { } value)
        {
            var probe = new CssSetterCollector();
            value.TryApply(new CssApplyContext(element, lengths, new CssSlotAccumulator()), probe);
            if (probe.Values.TryGetValue(property, out var applied) && applied.Value is FlowDirection direction)
                css = direction;
        }

        // Sample the non-CSS layers directly: GetValue may still include the CSS
        // direction from the previous evaluation until ApplyDiff runs below.
        for (var index = 0; index < s_directionSources.Length; index++)
        {
            if (css.HasValue && (authored.FromState ? index >= 2 : index >= 4)) break;
            if (element.Target.TryGetLayerValue(property, s_directionSources[index], out var native) && native is FlowDirection flow)
                return flow;
        }
        if (css.HasValue) return css.Value;
        if (element.Target.GetEffectiveValueLayer(property) == DependencyValueStore.Layer.Current &&
            element.GetValue(property) is FlowDirection current)
            return current;
        return CssMatcher.CssAncestor(element)?.GetValue(property) is FlowDirection inherited
            ? inherited : FlowDirection.LeftToRight;
    }

    private static CssSetterCollector PreviewMergedDeclarations(CssNode element,
        IReadOnlyList<MergedDeclaration> declarations, List<CascadeCandidate>? boxEdges,
        Dictionary<string, List<CascadeCandidate>>? cascadeCandidates = null)
    {
        var original = EnsureState(element);
        var lengths = BuildLengthContext(element);
        var scratch = new CssElementState { RegisteredProperties = original.RegisteredProperties };
        element.CssRuntimeState = scratch;
        try
        {
            return ApplyMergedDeclarations(element, declarations, boxEdges, lengths, preview: true,
                cascadeCandidates: cascadeCandidates);
        }
        finally
        {
            if (scratch.InheritedColorObservers is { } colorObservers)
                foreach (var observer in colorObservers.Values) observer.Dispose();
            if (scratch.InheritedBoxObservers is { } boxObservers)
                foreach (var observer in boxObservers.Values) observer.Dispose();
            if (scratch.ColorBrushObservers is { } brushObservers)
                foreach (var observer in brushObservers) observer.Dispose();
            scratch.NativeForegroundObserver?.Dispose();
            element.CssRuntimeState = original;
        }
    }

    private static CssSetterCollector ApplyMergedDeclarations(CssNode element, IReadOnlyList<MergedDeclaration> declarations,
        List<CascadeCandidate>? boxEdges = null, CssLengthContext? lengthOverride = null, bool preview = false,
        Dictionary<string, List<CascadeCandidate>>? cascadeCandidates = null)
    {
        var pseudo = CssGeneratedContent.Kind(element);
        if (pseudo.IsMarker() || pseudo is CssPseudoElement.FirstLetter or CssPseudoElement.FirstLine or CssPseudoElement.Selection or CssPseudoElement.Placeholder || CssFirstLine.IsProjection(element))
        {
            bool Applies(string name) => pseudo == CssPseudoElement.Placeholder ? CssPlaceholder.Applies(name) : pseudo == CssPseudoElement.Selection ? CssSelection.Applies(name) : pseudo.IsMarker()
                ? CssListProperties.AppliesToMarker(name) : pseudo == CssPseudoElement.FirstLetter ? CssFirstLetter.Applies(name) :
                    CssFirstLine.AliasOrigin(element) is not null ? CssPropertyMetadata.IsInherited(name) || CssFirstLine.Applies(name) : CssFirstLine.Applies(name);
            declarations = declarations.Where(d => Applies(d.Declaration.Name)).ToArray();
            if (pseudo.IsMarker() || pseudo == CssPseudoElement.Placeholder) boxEdges = null;
            if (cascadeCandidates is not null)
                cascadeCandidates = cascadeCandidates.Where(pair => Applies(pair.Key))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        }
        var custom = new Dictionary<string, CssCustomPropertyValue>(StringComparer.Ordinal);
        void CollectCustomDeclarations()
        {
            custom.Clear();
            foreach (var declaration in declarations)
                if (declaration.Declaration.Value is CssCustomPropertyValue property)
                    custom[declaration.Declaration.Name] = property;
        }
        CollectCustomDeclarations();
        var parent = CssMatcher.CssAncestor(element);
        var customParent = CssSelection.Origin(element) ?? CssFirstLine.CustomParent(element) ?? parent;
        var state = EnsureState(element);
        var previousFontWidth = state.FontStretchPercentage;
        state.ContextualColors = null;
        state.FontStretchPercentage = null;
        state.FontStyleComputed = null;
        state.FontFamilyComputed = null;
        state.ObservedInheritedColors?.Clear();
        state.ObservedInheritedBoxes?.Clear();
        CssColorBrushObserver.Begin(state);
        CssUsedForeground.Begin(state);
        var previousCustomProperties = state.CustomProperties;
        var previousAttrTaintedProperties = state.AttrTaintedProperties;
        var lengths = lengthOverride ?? (declarations.Count > 0 || boxEdges is { Count: > 0 } || state.RegisteredProperties is { Count: > 0 }
            ? BuildLengthContext(element) : CssLengthContext.Default);
        CssRegisteredComputation? computation = null;
        var registry = state.RegisteredProperties;
        void ComputeCustomProperties()
        {
            var contextDependentCustom = registry is { Count: > 0 } ||
                custom.Values.Any(value => CssCustomProperties.ContainsAttributeFunction(value.RawValue));
            if (contextDependentCustom)
            {
                registry ??= new Dictionary<string, CssPropertyRegistration>(StringComparer.Ordinal);
                state.CustomProperties = computation = new(element, customParent?.CssRuntimeState?.CustomProperties,
                    customParent?.CssRuntimeState?.AttrTaintedProperties, custom, registry, lengths,
                    declarations.FirstOrDefault(d => d.Declaration.Name == "font-size").Declaration.Value,
                    declarations.FirstOrDefault(d => d.Declaration.Name == "color").Declaration.Value,
                    declarations.FirstOrDefault(d => d.Declaration.Name == "line-height").Declaration.Value,
                    declarations.Where(d => d.Declaration.Name is "font-family" or "font-weight" or "font-style" or "font-stretch" or "font-variation-settings" or "font-optical-sizing" or "font-size-adjust")
                        .ToDictionary(d => d.Declaration.Name, d => d.Declaration.Value));
                state.AttrTaintedProperties = computation.AttrTaintedProperties;
                state.CustomProperties = computation.Compute();
                state.RegisteredValues = registry.Count > 0 ? computation.TypedValues : null;
            }
            else
            {
                computation = null;
                var rawCustom = custom.ToDictionary(pair => pair.Key, pair => pair.Value.RawValue, StringComparer.Ordinal);
                state.CustomProperties = CssCustomProperties.Compute(customParent?.CssRuntimeState?.CustomProperties,
                    rawCustom, element);
                state.AttrTaintedProperties = CssCustomProperties.ComputeTainted(
                    customParent?.CssRuntimeState?.AttrTaintedProperties, rawCustom, state.CustomProperties, element);
                state.RegisteredValues = null;
            }
        }
        ComputeCustomProperties();
        if (cascadeCandidates is not null)
        {
            // Substitution can produce a cascade-dependent keyword only after the
            // current custom properties are computed. A changed custom or font/color
            // winner can change later substitutions, so revisit until selection settles.
            for (var pass = 0; pass < 8; pass++)
            {
                var resolved = MergeCandidates(cascadeCandidates, element, resolveVariables: true,
                    selectedCustom: custom, registrations: registry);
                if (SameMergedDeclarations(declarations, resolved)) break;
                declarations = resolved;
                CollectCustomDeclarations();
                ComputeCustomProperties();
            }
        }
        if (!preview)
            CssContainerQueries.CustomPropertiesChanged(element, previousCustomProperties, state.CustomProperties,
                previousAttrTaintedProperties, state.AttrTaintedProperties);
        if (CssSelection.IsProjection(element))
        {
            CssSelection.BeginCascade(element, declarations.Select(d => d.Declaration));
            var inherited = new List<MergedDeclaration>(declarations);
            foreach (var name in CssSelection.Properties)
                if (!declarations.Any(d => d.Declaration.Name == name))
                    inherited.Add(new(new CssCompiledDeclaration(name, new CssWideValue(name, "inherit"), false), false));
            declarations = inherited;
        }
        var logicalRightToLeft = false;
        if (boxEdges is { Count: > 0 } ||
            declarations.Any(static item => item.Declaration.Name == "text-align-all"))
            logicalRightToLeft = ResolveBoxDirection(element, declarations, lengths) == FlowDirection.RightToLeft;
        if (boxEdges is { Count: > 0 })
        {
            var resolved = new List<MergedDeclaration>(declarations);
            var edgeGroups = new Dictionary<string, List<CascadeCandidate>>(StringComparer.Ordinal);
            foreach (var candidate in boxEdges)
            {
                var physical = CssLogicalBoxEdges.PhysicalName(candidate.Declaration.Name, logicalRightToLeft)!;
                if (!edgeGroups.TryGetValue(physical, out var group)) edgeGroups[physical] = group = [];
                group.Add(candidate);
            }
            foreach (var group in edgeGroups.Values)
            {
                if (SelectCandidate(group, element, resolveVariables: true) is { } winner)
                    resolved.Add(new MergedDeclaration(winner.Declaration, winner.FromState));
            }
            declarations = resolved;
        }
        var collector = new CssSetterCollector();
        if (declarations.Count > 0)
        {
            var slots = new CssSlotAccumulator { LogicalRightToLeft = logicalRightToLeft };

            // Font matching and explicit variation coordinates establish ex/cap/ch/ic.
            // Probe CSS layers without disturbing native local values or bindings.
            var fontContext = lengths.Fonts ?? CssFontContext.Initial;
            foreach (var fontName in new[] { "font-family", "font-weight", "font-style", "font-stretch", "font-variation-settings", "font-optical-sizing" })
            {
                var merged = declarations.FirstOrDefault(d => d.Declaration.Name == fontName);
                if (merged.Declaration.Value is null) continue;
                var nativeName = fontName == "font-family" ? "FontFamily" : fontName == "font-weight" ? "FontWeight" :
                    fontName == "font-style" ? "FontStyle" : fontName == "font-stretch" ? "FontStretch" : fontName == "font-variation-settings" ? "CssFontVariationSettings" : "CssFontOpticalSizing";
                var native = fontName == "font-variation-settings" ? CssFontVariationSettings.SettingsProperty : fontName == "font-optical-sizing" ? CssFontOpticalSizing.AutoProperty : CssDependencyPropertyLookup.Find(element.GetType(), nativeName);
                if (native is not null && (element.HasLocalOrAnimatedValue(native) ||
                    fontName is "font-variation-settings" or "font-optical-sizing" && element.Target.HasCssAnimatedValue(native))) continue;
                var fontSink = new CssSetterCollector();
                var faceValue = computation?.FontPropertyCycle(fontName) == true ? new CssWideValue(fontName, "unset") : merged.Declaration.Value;
                faceValue.TryApply(new CssApplyContext(element, lengths, slots), fontSink);
                foreach (var entry in fontSink.Values)
                    fontContext = fontContext with { Element = fontContext.Element.With(entry.Key.Name, entry.Value.Value) };
                if (fontName == "font-stretch")
                    fontContext = fontContext with { Element = fontContext.Element with { Width = CssFontStretchValue.Computed(element) } };
                if (fontContext.IsRoot) fontContext = fontContext with { Root = fontContext.Element };
                lengths = lengths.WithFonts(fontContext);
            }

            // font-size: math uses this element's computed depth, even when the
            // math-depth declaration appears after font-size in source order.
            var depthDeclaration = declarations.FirstOrDefault(
                static item => item.Declaration.Name == "math-depth").Declaration.Value;
            var mathDepth = CssMathProperties.ComputedDepth(element, depthDeclaration, lengths);

            // Pre-pass: a font-size declaration in this set establishes the em basis for the
            // other declarations (line-height: 1.5 next to font-size: 16px must use 16).
            foreach (var merged in declarations)
            {
                if (!merged.Declaration.Name.Equals("font-size", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (CssDependencyPropertyLookup.Find(element.GetType(), "FontSize") is { } fontDp &&
                    element.HasLocalOrAnimatedValue(fontDp)) break;

                var probeSink = new CssSetterCollector();
                var probeContext = new CssApplyContext(element, lengths, slots, mathDepth);
                var fontValue = computation?.FontCycle == true ? new CssWideValue("font-size", "unset") : merged.Declaration.Value;
                if (fontValue.TryApply(in probeContext, probeSink))
                {
                    foreach (var applied in probeSink.Values.Values)
                    {
                        if (applied.Value is double newSize && newSize > 0)
                        {
                            lengths = lengths.WithElementFontSize(newSize);
                        }
                    }
                }

                break;
            }

            var adjustDeclaration = declarations.FirstOrDefault(d => d.Declaration.Name == "font-size-adjust").Declaration.Value;
            if (adjustDeclaration is not null && !element.HasLocalOrAnimatedValue(CssFontSizeAdjust.ValueProperty) &&
                !element.Target.HasCssAnimatedValue(CssFontSizeAdjust.ValueProperty))
            {
                var adjustSink = new CssSetterCollector();
                var adjustSource = computation?.FontPropertyCycle("font-size-adjust") == true ? new CssWideValue("font-size-adjust", "unset") : adjustDeclaration;
                adjustSource.TryApply(new CssApplyContext(element, lengths, slots), adjustSink);
                if (adjustSink.Values.TryGetValue(CssFontSizeAdjust.ValueProperty, out var adjustment))
                {
                    fontContext = (lengths.Fonts ?? CssFontContext.Initial);
                    fontContext = fontContext with { Element = fontContext.Element.With("CssFontSizeAdjust", adjustment.Value) };
                    if (fontContext.IsRoot) fontContext = fontContext with { Root = fontContext.Element };
                    lengths = lengths.WithFonts(fontContext);
                }
            }

            var lineDeclaration = declarations.FirstOrDefault(d => d.Declaration.Name == "line-height").Declaration.Value;
            if (lineDeclaration is not null && !(CssDependencyPropertyLookup.Find(element.GetType(), "LineHeight") is { } lineProperty &&
                element.HasLocalOrAnimatedValue(lineProperty)))
            {
                var lineSink = new CssSetterCollector();
                var lineValueSource = computation?.LineCycle == true ? new CssWideValue("line-height", "unset") : lineDeclaration;
                lineValueSource.TryApply(new CssApplyContext(element, lengths, slots), lineSink);
                if (lineSink.Values.TryGetValue(CssComputedLineHeightValue.Property, out var line) && line.Value is CssLineHeight lineValue)
                {
                    fontContext = (lengths.Fonts ?? CssFontContext.Initial) with { ElementLine = lineValue };
                    if (fontContext.IsRoot) fontContext = fontContext with { RootLine = lineValue };
                    lengths = lengths.WithFonts(fontContext);
                }
            }

            foreach (var merged in declarations)
            {
                if (merged.Declaration.Name != "color") continue;
                var foreground = CssDependencyPropertyLookup.Find(element.GetType(), "Foreground");
                if (foreground is not null && element.HasLocalOrAnimatedValue(foreground)) break;
                var colorSink = new CssSetterCollector();
                var colorContext = new CssApplyContext(element, lengths, slots);
                var colorValue = computation?.ColorCycle == true ? new CssWideValue("color", "unset") : merged.Declaration.Value;
                colorValue.TryApply(in colorContext, colorSink);
                foreach (var applied in colorSink.Values.Values)
                    if (applied.Value is Jalium.UI.Media.Brush brush) slots.ForegroundBrush = brush;
                break;
            }

            var context = new CssApplyContext(element, lengths, slots, mathDepth);
            foreach (var merged in declarations)
            {
                // Transform percentages and origins need the final padding/border
                // contributions, which are assembled by the slot flush below.
                if (merged.Declaration.Name is "transform" or "transform-origin") continue;
                collector.CurrentValueIsState = merged.FromState;
                collector.CurrentValueIsImportant = merged.Declaration.Important;
                slots.CurrentContributionIsState = merged.FromState;
                slots.CurrentContributionIsImportant = merged.Declaration.Important;
                if (computation?.FontCycle == true && merged.Declaration.Name == "font-size" ||
                    computation?.ColorCycle == true && merged.Declaration.Name == "color" ||
                    computation?.LineCycle == true && merged.Declaration.Name == "line-height" ||
                    computation?.FontPropertyCycle(merged.Declaration.Name) == true)
                    new CssWideValue(merged.Declaration.Name, "unset").TryApply(context, collector);
                else merged.Declaration.Value.TryApply(in context, collector);
            }

            collector.CurrentValueIsState = false;
            collector.CurrentValueIsImportant = false;
            slots.CurrentContributionIsState = false;
            slots.CurrentContributionIsImportant = false;
            if (declarations.Any(static item => item.Declaration.Name is
                    "outline-width" or "outline-style" or "outline-color"))
            {
                // Native outline defaults differ from CSS. Once an outline longhand is
                // specified, materialize the other CSS initial values in the base layer.
                if (!collector.Values.ContainsKey(FrameworkElement.OutlineThicknessProperty))
                    collector.Set(FrameworkElement.OutlineThicknessProperty, 3.0);
                if (!collector.Values.ContainsKey(FrameworkElement.OutlineStyleProperty))
                    collector.Set(FrameworkElement.OutlineStyleProperty, OutlineStyle.None);
                if (!collector.Values.ContainsKey(FrameworkElement.OutlineBrushProperty))
                    CssOutlineAutoColorProperties.Apply(context, collector);
            }
            slots.Flush(in context, collector);
            slots.TransformReferenceBox = CssTransformReferenceBox.Resolve(element, collector);
            if (CssTransformReferenceBox.UsedBox(element, collector) is
                CssTransformBox.ContentBox or CssTransformBox.FillBox)
                CssTransformReferenceBox.ObserveInsets(element);
            foreach (var merged in declarations)
            {
                if (merged.Declaration.Name is not ("transform" or "transform-origin")) continue;
                collector.CurrentValueIsState = merged.FromState;
                collector.CurrentValueIsImportant = merged.Declaration.Important;
                merged.Declaration.Value.TryApply(in context, collector);
            }
            collector.CurrentValueIsState = false;
            collector.CurrentValueIsImportant = false;
            CssTextDecorationProperties.ComposeNativeValue(element, collector.Values, slots.ForegroundBrush);
        }

        if (!preview)
        {
            ApplyDiff(element, collector.Values, collector.LayoutState);
            if (OperatingSystem.IsMacOS() && previousFontWidth != state.FontStretchPercentage)
                FontWidthRenderingSource.Invalidate(element);
            CssInheritedColorObserver.Finish(state);
            CssInheritedBoxObserver.Finish(state);
            CssColorBrushObserver.Finish(state);
            CssUsedForeground.Finish(state);
        }
        return collector;
    }

    internal static CssLengthContext BuildLengthContext(CssNode element, CssNode? dependent = null)
    {
        if (element.Target is CssXmlElement xml) return xml.Lengths;
        for (var current = element; current is not null; current = current.FrameworkParent)
        {
            var inheritedState = EnsureState(current);
            if (inheritedState.ObservesTypography) continue;
            inheritedState.ObservesTypography = true;
            var observed = current;
            current.PropertyChangedInternal += (property, _, _) =>
            {
                if (property.Name is "FontSize" or "FontFamily" or "FontWeight" or "FontStyle" or "FontStretch" or "CssFontWidthPercentage" or "CssFontVariationSettings" or "CssFontOpticalSizing" or "CssFontSizeAdjust" or "LineHeight" or "CssLineHeight" or "Foreground" or "Visibility" or "FlowDirection")
                    CssEvaluationScheduler.InvalidateSubtree(observed);
            };
        }
        var elementFontSize = ReadFontSize(element);
        var inheritedFontSize = element.FrameworkParent is { } parent
            ? ReadFontSize(parent)
            : CssLengthContext.DefaultFontSize;

        var root = element;
        while (root.FrameworkParent is { } ancestor)
        {
            root = ancestor;
        }

        var rootFontSize = ReferenceEquals(root, element) ? elementFontSize : ReadFontSize(root);
        var rootState = EnsureState(root);
        rootState.ObservesViewport = true;
        var viewports = element.GetValue(Css.ViewportMetricsProperty) as CssViewportMetrics ?? CssViewportMetrics.Uniform(ViewportSize(root));
        var viewportWidth = viewports.Large.Width;
        var viewportHeight = viewports.Large.Height;
        var inherited = element.FrameworkParent;
        var fonts = new CssFontContext(CssFontInfo.Read(element), inherited is null ? CssFontInfo.Initial : CssFontInfo.Read(inherited),
            CssFontInfo.Read(root), CssComputedLineHeightValue.Inherited(element),
            inherited is null ? default : CssComputedLineHeightValue.Inherited(inherited), CssComputedLineHeightValue.Inherited(root),
            ReferenceEquals(root, element), EnsureState(dependent ?? element).FontDependency ??= new(dependent ?? element),
            Jalium.UI.Interop.TextMeasurement.MetricsCacheEpoch);
        return new CssLengthContext(elementFontSize, inheritedFontSize, rootFontSize, viewportWidth, viewportHeight,
            CssContainerUnitContext.Create(element, dependent ?? element, viewports.Small.Width, viewports.Small.Height),
            fonts, viewports, element, dependent ?? element);
    }

    internal static Size ViewportSize(CssNode root) => root.CssRuntimeState?.ViewportAllocation ?? new Size(
        root.ActualWidth > 0 ? root.ActualWidth : double.IsFinite(root.Width) ? root.Width : 0,
        root.ActualHeight > 0 ? root.ActualHeight : double.IsFinite(root.Height) ? root.Height : 0);

    internal static void RecordViewportAllocation(FrameworkElement root, Size size)
    {
        if (root.FrameworkParent is not null || root.CssRuntimeState is not { ObservesViewport: true } state ||
            !double.IsFinite(size.Width) || !double.IsFinite(size.Height) || state.ViewportAllocation == size) return;
        state.ViewportAllocation = size;
        CssEvaluationScheduler.InvalidateSubtree(root);
    }

    private static double ReadFontSize(CssNode element)
    {
        var dp = CssDependencyPropertyLookup.Find(element.GetType(), "FontSize");
        if (dp is not null && dp.PropertyType == typeof(double) &&
            element.GetValue(dp) is double size && size >= 0 && double.IsFinite(size))
        {
            return size;
        }

        return CssLengthContext.DefaultFontSize;
    }

    /// <summary>
    /// Diffs the freshly computed value set against what CSS currently owns on the element:
    /// stale properties are cleared (the layer removal lets the store fall back), new or
    /// changed values are written, identical values are skipped entirely.
    /// </summary>
    private static void ApplyDiff(
        CssNode element,
        Dictionary<DependencyProperty, AppliedCssValue> newValues,
        CssLayoutState? newLayout)
    {
        var state = element.CssRuntimeState;
        // An initial style has no before-change style to transition from. An element
        // arranged before its first CSS declaration already has a presented baseline.
        var allowAutoTransition = state is { HasAppliedStyle: true }
            ? state.HadRenderedStyle
            : element.Target is UIElement { IsArrangeValid: true, Visibility: not Visibility.Collapsed };

        // Layout-state snapshot diff: whole-object equality; any change re-enters layout.
        var oldLayout = state?.AppliedLayout;
        if (!Equals(oldLayout, newLayout))
        {
            element.CssLayout = newLayout;
            EnsureState(element).AppliedLayout = newLayout;
            state = element.CssRuntimeState;
            element.InvalidateMeasure();
            if (element.Target is FrameworkElement positionedElement)
            {
                if ((oldLayout?.IsOutOfFlow == true) != (newLayout?.IsOutOfFlow == true))
                    CssScrollProperties.SuppressAnchoringForPositionChange(positionedElement);
                CssPositionedLayout.StyleChanged(positionedElement);
                if ((oldLayout?.Position ?? CssPositionMode.Static) != (newLayout?.Position ?? CssPositionMode.Static))
                    CssPositionedLayout.ContainingBlockChanged(positionedElement);
            }
            if ((oldLayout?.IsOutOfFlow == true) !=
                (newLayout?.IsOutOfFlow == true) &&
                element.Target is UIElement visibilityElement &&
                CssDisplayProperties.HasVisibilityDeclarations)
                CssDisplayProperties.RefreshVisibility(visibilityElement);
            if (CssLayoutStyleQuery.ComputedValueChanged(oldLayout, newLayout) ||
                CssInsetStyleQuery.ComputedValueChanged(oldLayout, newLayout) ||
                CssBoxSpacingStyleQuery.ComputedValueChanged(oldLayout, newLayout))
                CssEvaluationScheduler.InvalidateSubtree(element);
        }

        var oldApplied = state?.Applied;
        var hasNew = newValues.Count > 0;
        if (!hasNew && oldApplied is not { Count: > 0 })
        {
            var emptyState = EnsureState(element);
            emptyState.HasAppliedStyle = true;
            emptyState.HadRenderedStyle = element.Target is UIElement { Visibility: not Visibility.Collapsed };
            element.Target.SetCssImportantProperties([]);
            CssAnimations.Update(element, null);
            return;
        }

        // Default-valued whitespace declarations still opt TextBlock into CSS
        // source processing and wrapping, so ownership changes need a refresh.
        var hadWhiteSpace = oldApplied?.ContainsKey(CssFlowProperties.WhiteSpaceProperty) == true ||
            oldApplied?.ContainsKey(CssFlowProperties.TextWrapModeProperty) == true ||
            oldApplied?.ContainsKey(CssFlowProperties.TextWrapStyleProperty) == true ||
            oldApplied?.ContainsKey(CssFlowProperties.TabSizeProperty) == true ||
            oldApplied?.ContainsKey(CssFlowProperties.HyphensProperty) == true ||
            oldApplied?.ContainsKey(CssFlowProperties.HyphenateCharacterProperty) == true ||
            oldApplied?.ContainsKey(CssFlowProperties.HyphenateLimitLinesProperty) == true ||
            oldApplied?.ContainsKey(CssFlowProperties.HyphenateLimitLastProperty) == true ||
            oldApplied?.ContainsKey(CssFlowProperties.HyphenateLimitZoneProperty) == true ||
            oldApplied?.ContainsKey(CssFlowProperties.HyphenateLimitCharsProperty) == true ||
            oldApplied?.ContainsKey(CssFlowProperties.WhiteSpaceTrimProperty) == true;
        var hasWhiteSpace = newValues.ContainsKey(CssFlowProperties.WhiteSpaceProperty) ||
            newValues.ContainsKey(CssFlowProperties.TextWrapModeProperty) ||
            newValues.ContainsKey(CssFlowProperties.TextWrapStyleProperty) ||
            newValues.ContainsKey(CssFlowProperties.TabSizeProperty) ||
            newValues.ContainsKey(CssFlowProperties.HyphensProperty) ||
            newValues.ContainsKey(CssFlowProperties.HyphenateCharacterProperty) ||
            newValues.ContainsKey(CssFlowProperties.HyphenateLimitLinesProperty) ||
            newValues.ContainsKey(CssFlowProperties.HyphenateLimitLastProperty) ||
            newValues.ContainsKey(CssFlowProperties.HyphenateLimitZoneProperty) ||
            newValues.ContainsKey(CssFlowProperties.HyphenateLimitCharsProperty) ||
            newValues.ContainsKey(CssFlowProperties.WhiteSpaceTrimProperty);

        if (oldApplied is { Count: > 0 })
        {
            foreach (var (dp, applied) in oldApplied)
            {
                if (!newValues.ContainsKey(dp))
                {
                    element.ClearLayerValue(dp, applied.Layer, allowAutoTransition);
                }
            }
        }

        Dictionary<DependencyProperty, AppliedCssValue>? newApplied = null;
        if (hasNew)
        {
            newApplied = new Dictionary<DependencyProperty, AppliedCssValue>(newValues.Count);
            foreach (var (dp, incoming) in newValues.OrderBy(pair =>
                         CssTransitions.IsConfiguration(pair.Key) || pair.Key == CssAnimations.DataProperty ? 0 : 1))
            {
                if (oldApplied is not null && oldApplied.TryGetValue(dp, out var previous))
                {
                    if (previous.Layer == incoming.Layer && Equals(previous.Value, incoming.Value))
                    {
                        newApplied[dp] = incoming;
                        continue;
                    }

                    if (previous.Layer != incoming.Layer)
                    {
                        // Layer migration (Base ↔ State): remove the old layer first so the
                        // stale value cannot shadow or linger under the new one.
                        element.ClearLayerValue(dp, previous.Layer, allowAutoTransition);
                    }
                }

                element.SetLayerValue(dp, incoming.Value, incoming.Layer, allowAutoTransition);
                newApplied[dp] = incoming;
            }
        }

        var appliedState = EnsureState(element);
        appliedState.Applied = newApplied;
        element.Target.SetCssImportantProperties(newApplied is null ? [] :
            newApplied.Where(pair => pair.Value.Important).Select(pair => pair.Key));
        CssAnimations.Update(element, newApplied is not null &&
            newApplied.TryGetValue(CssAnimations.DataProperty, out var animation)
                ? animation.Value as CssAnimationData : null);
        appliedState.HasAppliedStyle = true;
        // Authorship can change a native fallback even when the CSS value is
        // numerically unchanged (for example explicit border-spacing:0).
        if (element.Target is Jalium.UI.Documents.FlowDocument document &&
            (oldApplied?.ContainsKey(CssTableProperties.SpacingProperty) == true) !=
            (newApplied?.ContainsKey(CssTableProperties.SpacingProperty) == true))
            document.NotifyPaginationStyleChanged();
        appliedState.HadRenderedStyle = element.Target is UIElement { Visibility: not Visibility.Collapsed };
        if (element.Target is UIElement displayElement &&
            (newValues.ContainsKey(CssDisplayProperties.SpecificationProperty) ||
             oldApplied?.ContainsKey(CssDisplayProperties.SpecificationProperty) == true))
            CssDisplayProperties.OnAppliedStyleChanged(displayElement);
        if (hadWhiteSpace != hasWhiteSpace)
            CssFlowProperties.InvalidateWhiteSpaceOrigin(element.Target);
    }

    internal sealed class CssSetterCollector : ICssSetterSink
    {
        public readonly Dictionary<DependencyProperty, AppliedCssValue> Values = new();

        public CssLayoutState? LayoutState;

        public bool CurrentValueIsState { get; set; }
        public bool CurrentValueIsImportant { get; set; }

        public void Set(DependencyProperty property, object? value)
        {
            try
            {
                if (!property.IsValidType(value) || !property.IsValidValue(value))
                {
                    CssDiagnostics.Report(property.Name, CssDiagnosticReason.InvalidValue, null,
                        "CSS value was rejected by the target property validation");
                    return;
                }
            }
            catch (Exception)
            {
                CssDiagnostics.Report(property.Name, CssDiagnosticReason.InvalidValue, null,
                    "target property validation failed; CSS declaration skipped");
                return;
            }
            Values[property] = new AppliedCssValue(CurrentValueIsState
                ? DependencyObject.LayerValueSource.CssState : DependencyObject.LayerValueSource.CssBase,
                value, CurrentValueIsImportant);
        }

        public void SetLayoutState(CssLayoutState state) => LayoutState = state;
    }
}
