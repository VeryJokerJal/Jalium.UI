using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Data;
using Jalium.UI.Documents;

namespace Jalium.UI.Markup;

/// <summary>
/// Runtime entry point for JALXAML hot reload patching.
/// </summary>
public static partial class HotReloadRuntime
{
    private static readonly object SyncRoot = new();
    private static readonly Dictionary<string, List<WeakReference<FrameworkElement>>> ComponentsByClass = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Type, IReadOnlyList<DependencyProperty>> DependencyPropertyCache = new();
    private static readonly ConcurrentDictionary<Type, HashSet<string>> DpBackedNamesCache = new();

    // Per-instance record of the DPs the last patch declared on each live component. ResetDeletedProperties
    // uses it to revert ONLY our previously-set DPs when a later patch drops them — never code-behind /
    // runtime-set values. ConditionalWeakTable keys weakly, so it never roots a component past its lifetime.
    private static readonly ConditionalWeakTable<DependencyObject, HashSet<DependencyProperty>> PatchBaseline = new();

    private sealed record MarkupEvent(EventInfo Event, Delegate Handler);
    private static readonly ConditionalWeakTable<object, List<MarkupEvent>> MarkupEvents = new();

    internal static void RecordMarkupEvent(object instance, EventInfo info, Delegate handler)
    {
        if (instance is FrameworkElement or Application)
            MarkupEvents.GetOrCreateValue(instance).Add(new(info, handler));
    }

    private static void PatchMarkupEvents(FrameworkElement target, FrameworkElement source, FrameworkElement owner)
    {
        // Nested controls can own their own handlers. Only change declarations made by this
        // particular component. Programmatic subscriptions never enter this table.
        MarkupEvents.TryGetValue(source, out var incoming);
        UpdateMarkupEvents(target, incoming, owner);
    }

    private static void UpdateMarkupEvents(object target, IReadOnlyCollection<MarkupEvent>? incoming, object owner)
    {
        MarkupEvents.TryGetValue(target, out var current);
        if (current == null && incoming == null) return;
        var desired = incoming?.Where(e => ReferenceEquals(e.Handler.Target, owner)).ToArray() ?? [];
        if (current != null)
        {
            foreach (var old in current.ToArray())
            {
                if (!ReferenceEquals(old.Handler.Target, owner) || desired.Contains(old)) continue;
                old.Event.RemoveEventHandler(target, old.Handler);
                current.Remove(old);
            }
        }
        foreach (var item in desired)
        {
            if (current?.Contains(item) == true) continue;
            item.Event.AddEventHandler(target, item.Handler);
            RecordMarkupEvent(target, item.Event, item.Handler);
        }
    }

    // Track entries installed by markup, including the initial load. Keys added by application
    // code must survive reloading a dictionary, including its merged and themed sections.
    private sealed record ResourceBaseline(Dictionary<object, object?> Values,
        HashSet<ResourceDictionary> Merged, Dictionary<object, ResourceDictionary> Themes);
    private static readonly ConditionalWeakTable<object, ResourceBaseline> ResourceBaselines = new();

    internal static void RecordMarkupResource(object owner, object key, object? value)
    {
        var baseline = ResourceBaselines.GetValue(owner, static _ => new(new(), new(), new()));
        baseline.Values[key] = value;
    }

    internal static void RecordMarkupDictionary(object owner, ResourceDictionary source)
    {
        var baseline = ResourceBaselines.GetValue(owner, static _ => new(new(), new(), new()));
        foreach (DictionaryEntry entry in source)
            baseline.Values[entry.Key] = entry.Value;
        baseline.Merged.UnionWith(source.MergedDictionaries);
        foreach (var pair in source.ThemeDictionaries)
            baseline.Themes[pair.Key] = pair.Value;
    }

    private static void PatchLocalResources(FrameworkElement target, FrameworkElement source)
    {
        ResourceBaselines.TryGetValue(target, out var previous);
        if (previous == null && !source.HasResources) return;
        var incoming = source.Resources;
        var current = target.Resources;
        var declared = MergeResourceChanges(current, incoming, previous);
        target.Resources = incoming;
        RemapResourceOwner(target, current, incoming, previous);
        ResourceBaselines.AddOrUpdate(target, declared);
    }

    private static ResourceBaseline MergeResourceChanges(ResourceDictionary current, ResourceDictionary incoming, ResourceBaseline? previous)
    {
        var declared = new ResourceBaseline(incoming.Keys.Cast<object>().ToDictionary(k => k, k => incoming[k]),
            incoming.MergedDictionaries.ToHashSet(), new(incoming.ThemeDictionaries));

        // A runtime replacement of a markup value must survive even if the incoming
        // markup still declares the same key.
        foreach (var key in current.Keys.Cast<object>())
        {
            var value = current[key];
            if (previous != null && previous.Values.TryGetValue(key, out var old))
            {
                if (ReferenceEquals(old, value)) continue;
            }
            else if (declared.Values.ContainsKey(key)) continue;
            incoming[key] = value;
        }

        // Merged dictionaries are searched in reverse order. Framework themes
        // precede application markup, runtime overrides added after it stay last.
        int insert = 0;
        bool pastMarkup = false;
        foreach (var dictionary in current.MergedDictionaries)
        {
            if (previous?.Merged.Contains(dictionary) == true)
            {
                pastMarkup = true;
                continue;
            }
            if (declared.Merged.Contains(dictionary)) continue;
            if (pastMarkup) incoming.MergedDictionaries.Add(dictionary);
            else incoming.MergedDictionaries.Insert(insert++, dictionary);
        }
        foreach (var pair in current.ThemeDictionaries)
        {
            var old = previous?.Themes.GetValueOrDefault(pair.Key);
            if (old != null ? old != pair.Value : !declared.Themes.ContainsKey(pair.Key))
                incoming.ThemeDictionaries[pair.Key] = pair.Value;
        }
        return declared;
    }

    private sealed record ComponentOrigin(Uri? Uri, Assembly Source);
    private static readonly ConditionalWeakTable<object, ComponentOrigin> ComponentOrigins = new();

    internal static void RegisterComponent(object component, Uri? uri, Assembly? assembly)
    {
        if (component is Application or FrameworkElement)
            ComponentOrigins.AddOrUpdate(component, new(uri, assembly ?? component.GetType().Assembly));
        RegisterComponent(component);
    }

    internal static (Uri? Uri, Assembly Source) GetComponentOrigin(object owner)
        => ComponentOrigins.TryGetValue(owner, out var origin)
            ? (origin.Uri, origin.Source) : (null, owner.GetType().Assembly);

    public static void RegisterComponent(object component)
    {
        // Lazily start the IDE hot-reload pipe agent on the first component registration —
        // no-op unless the JALIUM_HOTRELOAD_PIPE environment variable was injected by the IDE.
        HotReloadAgent.EnsureStarted();
        if (component is Application app) FinishApplicationLoad(app);

        if (component is not FrameworkElement element)
        {
            return;
        }

        var xClass = element.GetType().FullName;
        if (string.IsNullOrWhiteSpace(xClass))
        {
            return;
        }

        lock (SyncRoot)
        {
            if (!ComponentsByClass.TryGetValue(xClass, out var entries))
            {
                entries = [];
                ComponentsByClass[xClass] = entries;
            }

            CleanupDeadEntries(entries);

            if (entries.Any(wr => wr.TryGetTarget(out var current) && ReferenceEquals(current, element)))
            {
                return;
            }

            entries.Add(new WeakReference<FrameworkElement>(element));
        }
    }

    /// <summary>
    /// Applies a JALXAML patch to all active instances of the specified x:Class.
    /// </summary>
    /// <remarks>
    /// Each active instance is patched against its OWN freshly-parsed source tree. Re-parsing
    /// per instance (instead of broadcasting one shared object graph) is what keeps multi-instance
    /// reload correct: grafting a source element into instance #2 would otherwise reparent/steal it
    /// out of instance #1 (Jalium collections auto-detach on Add), corrupting all-but-last instance.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Hot-reload reflectively mirrors DPs and CLR properties between the patched and current trees.")]
    public static HotReloadPatchResult ApplyPatch(string xClass, string filePath, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(xClass);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        if (xClass == "!one.capabilities" && content is "local-resources-v1" or "dictionary-v1" or "application-v1")
            return new HotReloadPatchResult(0, 0, 0, content);
        if (xClass == "!one.dictionary" || xClass.StartsWith("!one.dictionary:", StringComparison.Ordinal))
            return PatchDictionary(xClass, filePath, content);

        if (Application.Current is { } app && (app.GetType().FullName == xClass || xClass == "!one.application"))
            return PatchApplication(app, filePath, content);
        if (xClass == "!one.application") return new(0, 0, 0, "No active application.");

        List<FrameworkElement> activeInstances = [];
        lock (SyncRoot)
        {
            if (ComponentsByClass.TryGetValue(xClass, out var entries))
            {
                CleanupDeadEntries(entries);
                foreach (var entry in entries)
                    if (entry.TryGetTarget(out var element) && (element.CheckAccess() || HotReloadAgent.ApplyInlineForTests))
                        activeInstances.Add(element);
            }
        }

        // The editor reader tolerates an incomplete final tag while typing. A saved
        // patch must nevertheless be a whole, single-root document before it can
        // replace a live tree. Check syntax without constructing a shadow window.
        try
        {
            using var reader = JalxamlParser.CreateReader(content);
            int depth = 0, roots = 0;
            while (reader.Read())
            {
                if (reader.NodeType == System.Xml.XmlNodeType.Element)
                {
                    if (depth == 0)
                    {
                        roots++;
                        string? declared = reader.GetAttribute("Class", "http://schemas.microsoft.com/winfx/2006/xaml") ??
                            reader.GetAttribute("Class", "https://schemas.jalium.dev/jalxaml/markup");
                        if (declared != null && declared != xClass)
                            throw new XamlParseException($"Unexpected class '{declared}'.");
                    }
                    if (!reader.IsEmptyElement) depth++;
                }
                else if (reader.NodeType == System.Xml.XmlNodeType.EndElement) depth--;
            }
            if (roots != 1 || depth != 0 || !content.AsSpan().TrimEnd().EndsWith(">", StringComparison.Ordinal))
                throw new XamlParseException("A single complete root element is required.");
        }
        catch (Exception ex)
        {
            return new(0, 0, 1, $"Failed to parse JALXAML patch: {ex.Message}");
        }
        if (activeInstances.Count == 0)
            return new(0, 0, 0, "No active instances for target x:Class.");

        var sources = new List<FrameworkElement>(activeInstances.Count);
        foreach (var target in activeInstances)
        {
            // Stage the whole broadcast before mutating the first window. Every view has
            // its own assembly, base URI, namescope, handlers and freshly-built subtrees.
            try
            {
                if (XamlReader.ParseForHotReload(content, target) is not FrameworkElement source ||
                    !source.GetType().IsAssignableFrom(target.GetType()))
                    return new(0, 0, 1, $"Incompatible root for '{target.GetType().FullName}'.");
                ValidateNames(target, source);
                sources.Add(source);
            }
            catch (Exception ex)
            {
                return new(0, 0, 1, $"Failed to parse JALXAML patch for '{target.GetType().FullName}': {ex.Message}");
            }
        }

        var updated = 0;
        var fallback = 0;
        var failed = 0;
        var patchedRoots = new List<FrameworkElement>(activeInstances.Count);
        var failureMessages = new List<string>();

        for (var i = 0; i < activeInstances.Count; i++)
        {
            var targetRoot = activeInstances[i];
            var incomingRoot = sources[i];
            try
            {
                var counters = new PatchCounters(targetRoot);
                ApplyElementPatch(targetRoot, incomingRoot, counters);
                RemapNames(targetRoot, incomingRoot, counters);
                updated += counters.UpdatedElements;
                fallback += counters.FallbackReplacements;
                // Surface elements skipped as type-incompatible — otherwise an unpatched element
                // is invisible to the IDE's success gate and the stale edit is reported as success.
                failed += counters.FailedElements;
                patchedRoots.Add(targetRoot);
            }
            catch (Exception ex)
            {
                failed++;
                failureMessages.Add($"Patch failed for '{targetRoot.GetType().FullName}': {ex.Message}");
            }
        }

        // A successful in-place patch mutates DP/CLR values and grafts visual children
        // directly, but — unlike a normal property set carrying AffectsMeasure/Render
        // metadata, or a window resize — it neither marks the tree dirty nor requests a
        // frame. Without this the page stays visually stale (typically blank) until some
        // unrelated event (e.g. a manual resize) forces a relayout + full present. Force
        // that relayout + full repaint here for every root we patched.
        foreach (var root in patchedRoots)
        {
            InvalidatePatchedRoot(root);
        }

        var message = failed > 0
            ? $"{failed} element(s)/instance(s) could not be patched in place. {string.Join(" | ", failureMessages)}".TrimEnd()
            : string.Empty;
        return new HotReloadPatchResult(updated, fallback, failed, message);
    }

    /// <summary>
    /// Forces a relayout + full repaint of a freshly hot-reloaded root. This mirrors what
    /// Window.OnSizeChanged does — which is exactly why a manual window resize "fixes" an
    /// otherwise-stale hot reload: re-measure + re-record render, then push the next frame
    /// down the FULL replay path so a FLIP_SEQUENTIAL partial present cannot leave
    /// stale/blank pixels in the alternate back buffer.
    /// </summary>
    /// <remarks>
    /// Deliberately uses InvalidateVisual() (which flips the render-dirty flag so
    /// retained-mode visual caches re-record OnRender), NOT InvalidateComposition — the
    /// latter only marks the composition subtree dirty and would replay the stale command
    /// list, leaving patched content blank. Runs on the UI thread (ApplyPatch is already
    /// marshalled there by HotReloadAgent).
    /// </remarks>
    private static void InvalidatePatchedRoot(FrameworkElement root)
    {
        root.InvalidateMeasure();
        root.InvalidateVisual();

        var host = FindWindowHost(root);
        host?.RequestFullInvalidation();
        host?.InvalidateWindow();
    }

    /// <summary>Walks the visual ancestry from <paramref name="visual"/> up to its hosting IWindowHost, if any.</summary>
    private static IWindowHost? FindWindowHost(Visual? visual)
    {
        for (var current = visual; current != null; current = current.VisualParent)
        {
            if (current is IWindowHost host)
            {
                return host;
            }
        }

        return null;
    }

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Hot-reload mirrors DPs and CLR properties via reflection.")]
    private static void ApplyElementPatch(FrameworkElement target, FrameworkElement source, PatchCounters counters)
    {
        if (!AreTypesCompatible(target.GetType(), source.GetType()))
        {
            counters.FailedElements++;
            return;
        }

        counters.Matched[source] = target;
        PatchMarkupEvents(target, source, counters.Owner);
        PatchLocalResources(target, source);
        CopyDependencyProperties(target, source);
        CopyClrProperties(target, source);
        UpdateAttributeMetadata(target, source);
        RemapStaticUses(target, source);
        counters.UpdatedElements++;

        if (target is Panel targetPanel && source is Panel sourcePanel)
        {
            PatchPanelChildren(targetPanel, sourcePanel, counters);
            return;
        }

        if (target is ContentControl targetContent && source is ContentControl sourceContent)
        {
            PatchContentControl(targetContent, sourceContent, counters);
            return;
        }

        if (target is ItemsControl targetItems && source is ItemsControl sourceItems)
        {
            PatchItemsControl(targetItems, sourceItems, counters);
            return;
        }

        if (target is Border targetBorder && source is Border sourceBorder)
        {
            PatchSingleChildContainer(
                targetBorder,
                sourceBorder,
                static border => border.Child,
                static (border, child) => border.Child = child,
                counters);
            return;
        }

        if (target is BulletDecorator targetBullet && source is BulletDecorator sourceBullet)
        {
            // Bullet and Child are ordinary WPF CLR properties. Patch both slots explicitly before
            // the general Decorator branch so the bullet subtree is not silently skipped.
            PatchSingleChildContainer(
                targetBullet,
                sourceBullet,
                static decorator => decorator.Bullet,
                static (decorator, child) => decorator.Bullet = child,
                counters);
            PatchSingleChildContainer(
                targetBullet,
                sourceBullet,
                static decorator => decorator.Child,
                static (decorator, child) => decorator.Child = child,
                counters);
            return;
        }

        if (target is Viewbox targetViewbox && source is Viewbox sourceViewbox)
        {
            PatchSingleChildContainer(
                targetViewbox,
                sourceViewbox,
                static viewbox => viewbox.Child,
                static (viewbox, child) => viewbox.Child = child,
                counters);
            return;
        }

        if (target is Decorator targetDecorator && source is Decorator sourceDecorator)
        {
            // Decorator base family (AdornerDecorator / InkPresenter / PopupRoot / PopupWindow):
            // Child is an ordinary WPF CLR property, skipped by the generic DP copy path.
            PatchSingleChildContainer(
                targetDecorator,
                sourceDecorator,
                static decorator => decorator.Child,
                static (decorator, child) => decorator.Child = child,
                counters);
            return;
        }

        if (target is Popup targetPopup && source is Popup sourcePopup)
        {
            PatchSingleChildContainer(
                targetPopup,
                sourcePopup,
                static popup => popup.Child,
                static (popup, child) => popup.Child = child,
                counters);
            return;
        }

    }

    /// <summary>
    /// Patches a Grid RowDefinition / ColumnDefinition list. Same count → mirror each definition's DPs
    /// in place (Height/Width/Min/Max are all DPs); count change → rebuild from the source definitions
    /// (they are layout structure, not visual children, so grafting the per-instance source objects is
    /// safe). Without this, editing a track count or a Height="*" is silently dropped on hot reload.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Mirrors DefinitionBase DependencyProperties via reflection.")]
    private static void PatchDefinitionList<T>(IList<T> targetList, IList<T> sourceList, PatchCounters counters)
        where T : DependencyObject
    {
        if (targetList.Count == sourceList.Count)
        {
            for (var i = 0; i < targetList.Count; i++)
            {
                CopyDependencyProperties(targetList[i], sourceList[i]);
                counters.UpdatedElements++;
            }

            return;
        }

        targetList.Clear();
        foreach (var definition in sourceList)
        {
            targetList.Add(definition);
        }

        counters.FallbackReplacements++;
    }

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Recurses into ApplyElementPatch which mirrors DPs/CLR properties via reflection.")]
    private static void PatchPanelChildren(Panel targetPanel, Panel sourcePanel, PatchCounters counters)
    {
        // Grid's RowDefinitions/ColumnDefinitions are declarative layout structure (IEnumerable CLR
        // properties skipped by the copy paths). Patch them before the children so a row/column edit
        // (added track, changed Height="*") takes effect in the same reload.
        if (targetPanel is Grid targetGrid && sourcePanel is Grid sourceGrid)
        {
            PatchDefinitionList(targetGrid.RowDefinitions, sourceGrid.RowDefinitions, counters);
            PatchDefinitionList(targetGrid.ColumnDefinitions, sourceGrid.ColumnDefinitions, counters);
        }

        var existingChildren = targetPanel.Children.Cast<UIElement>().ToList();
        var sourceChildren = sourcePanel.Children.Cast<UIElement>().ToList();
        var used = new HashSet<UIElement>();
        var merged = new List<UIElement>(sourceChildren.Count);
        var grafted = new HashSet<UIElement>();

        for (var i = 0; i < sourceChildren.Count; i++)
        {
            var sourceChild = sourceChildren[i];
            var matched = FindMatchingChild(existingChildren, used, sourceChild, i);

            if (matched == null)
            {
                merged.Add(sourceChild);
                grafted.Add(sourceChild);
                counters.FallbackReplacements++;
                continue;
            }

            used.Add(matched);
            if (matched is FrameworkElement targetChildFe && sourceChild is FrameworkElement sourceChildFe)
            {
                ApplyElementPatch(targetChildFe, sourceChildFe, counters);
                merged.Add(matched);
            }
            else
            {
                merged.Add(sourceChild);
                grafted.Add(sourceChild);
                counters.FallbackReplacements++;
            }
        }

        // Only rebuild the visual children when the set/order actually changed. Re-adding the same
        // children in the same order would still fire detach/attach side effects (DynamicResource
        // re-resolve, focus loss, per-element interaction reset) on children that did not change.
        if (merged.Count == existingChildren.Count
            && merged.Where((child, idx) => !ReferenceEquals(child, existingChildren[idx])).Count() == 0)
        {
            return;
        }

        // A visual detach alone is insufficient: sourcePanel.Children also owns the logical-parent
        // relationship, and adding such an element to targetPanel would throw "logical child already
        // has a parent". Remove only the source elements selected for grafting from their disposable
        // source collection before rebuilding the live target collection.
        foreach (var child in grafted)
        {
            sourcePanel.Children.Remove(child);
            ReleaseSourceElementForGraft(child);
        }

        targetPanel.Children.Clear();
        foreach (var child in merged)
        {
            targetPanel.Children.Add(child);
        }
    }

    private static UIElement? FindMatchingChild(
        List<UIElement> existingChildren,
        HashSet<UIElement> used,
        UIElement sourceChild,
        int indexHint)
    {
        if (sourceChild is FrameworkElement sourceFe && !string.IsNullOrWhiteSpace(sourceFe.Name))
        {
            var named = existingChildren.FirstOrDefault(candidate =>
                !used.Contains(candidate)
                && candidate is FrameworkElement candidateFe
                && candidate.GetType() == sourceChild.GetType()
                && string.Equals(candidateFe.Name, sourceFe.Name, StringComparison.Ordinal));

            return named;
        }

        // Positional fallback for unnamed children. NOTE: reordering unnamed same-type siblings
        // pairs by slot, so an element can receive a sibling's properties — name children (x:Name)
        // to make in-place reload identity-stable.
        if (indexHint >= 0 && indexHint < existingChildren.Count)
        {
            var indexed = existingChildren[indexHint];
            if (!used.Contains(indexed) && CanReuseChild(indexed, sourceChild))
            {
                return indexed;
            }
        }

        return null;
    }

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Recurses into ApplyElementPatch which mirrors DPs/CLR properties via reflection.")]
    private static void PatchItemsControl(ItemsControl target, ItemsControl source, PatchCounters counters)
    {
        // Data-bound lists are owned by the binding (the ItemsSource DP itself is transferred by
        // CopyDependencyProperties); only merge inline-declared Items. A HeaderedItemsControl's
        // Header is patched regardless (handled below, after the items).
        if (target.ItemsSource == null && source.ItemsSource == null)
        {
            PatchObjectCollection(target.Items, source.Items, counters);
        }

        PatchHeaderIfPresent(target, source, counters);
    }

    /// <summary>
    /// Merges a source content-item collection into the target in place: items are matched (by x:Name,
    /// then position) and patched recursively; the collection is only rebuilt when the set/order
    /// actually changed (rebuilding would lose selection / scroll / focus). Works on any
    /// <see cref="IList"/> content collection — ItemsControl.Items (ItemCollection) and
    /// NavigationView.MenuItems (ObservableCollection&lt;object&gt;) alike; neither's Add/Clear performs
    /// AddVisualChild, so grafting per-instance source items across live instances is safe.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Recurses into ApplyElementPatch which mirrors DPs/CLR properties via reflection.")]
    private static void PatchObjectCollection(IList targetList, IList sourceList, PatchCounters counters)
    {
        var existingItems = targetList.Cast<object>().ToList();
        var sourceItems = sourceList.Cast<object>().ToList();

        var used = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var merged = new List<object>(sourceItems.Count);
        var grafted = new HashSet<object>(ReferenceEqualityComparer.Instance);

        for (var i = 0; i < sourceItems.Count; i++)
        {
            var sourceItem = sourceItems[i];
            var matched = FindMatchingItem(existingItems, used, sourceItem, i);

            if (matched == null)
            {
                merged.Add(sourceItem);
                grafted.Add(sourceItem);
                counters.FallbackReplacements++;
                continue;
            }

            used.Add(matched);
            if (matched is FrameworkElement targetItemFe && sourceItem is FrameworkElement sourceItemFe)
            {
                ApplyElementPatch(targetItemFe, sourceItemFe, counters);
                merged.Add(matched);
            }
            else
            {
                // Non-element item (data object / string): no in-place patch possible — take source.
                merged.Add(sourceItem);
                grafted.Add(sourceItem);
                counters.FallbackReplacements++;
            }
        }

        // No-op when the set/order is reference-identical — avoids a Reset that would tear down and
        // regenerate every item container (losing selection / scroll position / focus).
        if (merged.Count == existingItems.Count
            && merged.Where((item, idx) => !ReferenceEquals(item, existingItems[idx])).Count() == 0)
        {
            return;
        }

        // Inline UIElement items acquire the source ItemsControl as their logical parent during
        // parsing. Release the disposable source collection's ownership before grafting them into
        // the live target; otherwise collection-change realization reports a parent conflict.
        foreach (var item in grafted)
        {
            sourceList.Remove(item);
            if (item is UIElement sourceElement)
            {
                ReleaseSourceElementForGraft(sourceElement);
            }
        }

        targetList.Clear();
        foreach (var item in merged)
        {
            targetList.Add(item);
        }
    }

    private static object? FindMatchingItem(
        List<object> existingItems,
        HashSet<object> used,
        object sourceItem,
        int indexHint)
    {
        if (sourceItem is FrameworkElement sourceFe && !string.IsNullOrWhiteSpace(sourceFe.Name))
        {
            var named = existingItems.FirstOrDefault(candidate =>
                candidate != null
                && !used.Contains(candidate)
                && candidate is FrameworkElement candidateFe
                && candidate.GetType() == sourceItem.GetType()
                && string.Equals(candidateFe.Name, sourceFe.Name, StringComparison.Ordinal));

            return named;
        }

        // Positional fallback for unnamed items. Same identity caveat as FindMatchingChild:
        // reordering unnamed same-type items pairs by slot — name items (x:Name) for stability.
        if (indexHint >= 0 && indexHint < existingItems.Count)
        {
            var indexed = existingItems[indexHint];
            if (indexed != null && !used.Contains(indexed) && CanReuseChild(indexed, sourceItem))
            {
                return indexed;
            }
        }

        return null;
    }

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Recurses into ApplyElementPatch which mirrors DPs/CLR properties via reflection.")]
    private static void PatchContentControl(ContentControl target, ContentControl source, PatchCounters counters)
    {
        PatchObjectContent(
            target.Content,
            source.Content,
            value => target.Content = value,
            () => source.Content = null,
            counters);

        // ContentControl-derived controls carry a second element-bearing surface beyond Content:
        PatchHeaderIfPresent(target, source, counters);

        if (target is NavigationView targetNav && source is NavigationView sourceNav)
        {
            PatchObjectCollection(targetNav.MenuItems, sourceNav.MenuItems, counters);
            PatchObjectCollection(targetNav.FooterMenuItems, sourceNav.FooterMenuItems, counters);
        }

        if (target is InfoBar targetInfoBar && source is InfoBar sourceInfoBar)
        {
            // InfoBar.ActionButton is an element-valued (ButtonBase) DP — skipped by both copy paths.
            PatchObjectContent(
                targetInfoBar.ActionButton,
                sourceInfoBar.ActionButton,
                value => targetInfoBar.ActionButton = value as ButtonBase,
                () => sourceInfoBar.ActionButton = null,
                counters);
        }
    }

    /// <summary>
    /// Patches an object-typed content slot (ContentControl.Content, *.Header, …) in place: element
    /// content is recursed when type-compatible, otherwise the source element is detached from its
    /// per-instance source tree and grafted; non-element content (string / view-model) is assigned
    /// directly. The <paramref name="setContent"/> setter abstracts the target slot, while
    /// <paramref name="clearSourceContent"/> releases the disposable source owner's normal
    /// visual/logical ownership before the element is grafted.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Recurses into ApplyElementPatch which mirrors DPs/CLR properties via reflection.")]
    private static void PatchObjectContent(
        object? targetContent,
        object? sourceContent,
        Action<object?> setContent,
        Action clearSourceContent,
        PatchCounters counters)
    {
        if (sourceContent is not UIElement sourceElement)
        {
            // Non-element content (string / view-model object).
            setContent(sourceContent);
            return;
        }

        if (targetContent is FrameworkElement targetFe && sourceElement is FrameworkElement sourceFe
            && CanReuseChild(targetFe, sourceFe))
        {
            ApplyElementPatch(targetFe, sourceFe, counters);
            return;
        }

        // Clear the owning source slot first so its normal property callback removes both logical
        // and visual ownership. The fallback cleanup covers slots whose setter manages only one
        // tree (or whose visual was realized under an internal presenter).
        ReleaseSourceElementForGraft(sourceElement, clearSourceContent);
        setContent(sourceElement);
        counters.FallbackReplacements++;
    }

    /// <summary>
    /// Patches an element-valued <c>Header</c> (HeaderedContentControl / Expander / GroupBox /
    /// HeaderedItemsControl / …) in place. Reflection-based because these controls share no common
    /// "headered" base type. String / scalar headers are already handled by the Header DP in
    /// CopyDependencyProperties; only element-valued headers need the recurse / graft treatment here.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Reflects the Header property and recurses into ApplyElementPatch.")]
    private static void PatchHeaderIfPresent(object target, object source, PatchCounters counters)
    {
        var headerProperty = target.GetType().GetProperty("Header", BindingFlags.Instance | BindingFlags.Public);
        if (headerProperty is null
            || headerProperty.PropertyType != typeof(object)
            || !headerProperty.CanRead
            || !headerProperty.CanWrite
            || headerProperty.GetIndexParameters().Length != 0)
        {
            return;
        }

        var targetHeader = headerProperty.GetValue(target);
        var sourceHeader = headerProperty.GetValue(source);
        if (targetHeader is not UIElement && sourceHeader is not UIElement)
        {
            return;
        }

        PatchObjectContent(
            targetHeader,
            sourceHeader,
            value => headerProperty.SetValue(target, value),
            () => headerProperty.SetValue(source, null),
            counters);
    }

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Recurses into ApplyElementPatch which mirrors DPs/CLR properties via reflection.")]
    private static void PatchSingleChildContainer<TContainer>(
        TContainer target,
        TContainer source,
        Func<TContainer, UIElement?> getChild,
        Action<TContainer, UIElement?> setChild,
        PatchCounters counters)
        where TContainer : FrameworkElement
    {
        var sourceChild = getChild(source);
        if (sourceChild == null)
        {
            setChild(target, null);
            return;
        }

        var targetChild = getChild(target);
        if (targetChild is FrameworkElement targetFe && sourceChild is FrameworkElement sourceFe
            && CanReuseChild(targetFe, sourceFe))
        {
            ApplyElementPatch(targetFe, sourceFe, counters);
            return;
        }

        // Detach from the source tree before grafting — Border/Viewbox single-child setters throw
        // on an already-parented child (no auto-detach, unlike Panel.Children.Add).
        ReleaseSourceElementForGraft(sourceChild, () => setChild(source, null));
        setChild(target, sourceChild);
        counters.FallbackReplacements++;
    }

    /// <summary>
    /// Releases an element from the disposable parse tree before grafting it into a live tree.
    /// Clearing the owning property/collection is the primary path because it preserves owner
    /// invariants; the explicit cleanup is a backstop for controls that manage only one tree.
    /// </summary>
    private static void ReleaseSourceElementForGraft(UIElement sourceElement, Action? clearSourceSlot = null)
    {
        clearSourceSlot?.Invoke();

        sourceElement.DetachFromVisualParent();

        // Once the visual parent is gone, FrameworkElement.Parent exposes only a remaining logical
        // parent. RemoveLogicalChild is internal to Core and intentionally available to Xaml via IVT.
        if (sourceElement is FrameworkElement { Parent: FrameworkElement logicalParent } frameworkElement)
        {
            logicalParent.RemoveLogicalChild(frameworkElement);
        }
    }

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Hot-reload mirrors DependencyProperty static fields between matched types via reflection.")]
    private static void CopyDependencyProperties(DependencyObject target, DependencyObject source)
    {
        var dps = GetDependencyPropertiesForType(target.GetType());

        var sourceFe = source as FrameworkElement;
        var targetFe = target as FrameworkElement;

        foreach (var dp in dps)
        {
            if (dp == FrameworkElement.NameProperty)
            {
                continue;
            }

            // Read-only DPs hold runtime-computed values (e.g. IsMouseOver, Thumb.IsDragging); a
            // parse-time local value must never clobber them. WPF throws on SetValue of a read-only
            // DP — here we simply skip so the control's own logic keeps owning the value.
            if (dp.ReadOnly)
            {
                continue;
            }

            // {DynamicResource} in the patch: re-register a LIVE subscription on the target (copying
            // the resolved snapshot alone would leave the value frozen and not theme-reactive).
            // MUST be the local-layer query: the permissive TryGetDynamicResourceKey also reports the
            // implicit theme style's subscription, which turned every themed property (e.g.
            // TextBlock.Foreground) into a "dynamic resource" and silently discarded the literal
            // value written in the patch.
            if (sourceFe != null && targetFe != null
                && DynamicResourceBindingOperations.TryGetLocalDynamicResourceKey(sourceFe, dp, out var resourceKey)
                && resourceKey != null)
            {
                DynamicResourceBindingOperations.SetDynamicResource(targetFe, dp, resourceKey);
                continue;
            }

            // {Binding} in the patch: transfer the binding itself. ReadLocalValue cannot see bindings
            // (they live outside _localValues), so a literal copy would silently drop new/changed bindings.
            // Only plain {Binding} exposes a ParentBinding — MultiBinding/PriorityBinding/TemplateBinding
            // do not, and are not re-attached here (known limitation, rare in page-body markup).
            if (source.GetBindingExpression(dp) is BindingExpression sourceBinding && sourceBinding.ParentBinding != null)
            {
                if (targetFe != null)
                {
                    DynamicResourceBindingOperations.ClearLocalDynamicResource(targetFe, dp);
                }
                target.SetBinding(dp, sourceBinding.ParentBinding);
                continue;
            }

            var sourceValue = source.ReadLocalValue(dp);
            if (ReferenceEquals(sourceValue, DependencyProperty.UnsetValue))
            {
                continue;
            }

            // Element-valued DPs (ContentControl.Content, Viewbox.Child, …) are visual children, not
            // scalar properties — leave them to the dedicated child-patch handlers. Blindly SetValue'ing
            // them here would call AddVisualChild on an already-parented source element and throw,
            // which is what made every ContentControl/Viewbox root fall back to a full restart.
            if (sourceValue is UIElement || IsSameLiteral(target, source, dp.Name))
            {
                continue;
            }

            // Replacing a {DynamicResource}-bound value with a literal: drop the stale LOCAL
            // subscription so the next theme/resource change does not revert the hot-reloaded value.
            // Style/template-layer subscriptions (implicit theme style) must survive — the literal
            // local value outranks them anyway, and they take over again when it is removed.
            if (targetFe != null)
            {
                DynamicResourceBindingOperations.ClearLocalDynamicResource(targetFe, dp);
            }

            target.SetValue(dp, sourceValue);
        }

        // Attached properties (Grid.Row/Column/Span, Canvas.Left/Top, DockPanel.Dock, …) are keyed by
        // the OWNER type's DP and stored in the child's own _localValues — the target-type field scan
        // above never enumerates them, so editing Grid.Row etc. on a reused child would otherwise be
        // silently dropped. Mirror them straight from the source's local-value entries, which DO
        // include attached DPs.
        var ownDependencyProperties = new HashSet<DependencyProperty>(dps);
        foreach (var entry in source.GetLocalValueEntriesInternal())
        {
            var dp = entry.Key;
            if (ownDependencyProperties.Contains(dp) || dp == FrameworkElement.NameProperty || dp == NameScope.NameScopeProperty || dp.ReadOnly)
            {
                continue;
            }

            var value = entry.Value;
            if (ReferenceEquals(value, DependencyProperty.UnsetValue) || value is UIElement)
            {
                continue;
            }

            target.SetValue(dp, value);
        }

        ResetDeletedProperties(target, source, targetFe, dps);
    }

    /// <summary>
    /// Declarative "delete reverts": resets DPs that a PREVIOUS patch of this instance set but the
    /// current patch no longer sets, so removing an attribute/binding in the .jalxaml reverts the live
    /// value to its default. A per-instance baseline of the DPs WE set is kept in <see cref="PatchBaseline"/>;
    /// only those DPs are ever cleared, so code-behind- and runtime-set values are never touched — which
    /// is exactly why a naive "clear every local value the source omits" pass would be unsafe.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Reads bindings reflectively to determine the set of source-declared DPs.")]
    private static void ResetDeletedProperties(DependencyObject target, DependencyObject source, FrameworkElement? targetFe, IReadOnlyList<DependencyProperty> dps)
    {
        // The DPs this patch declared on the source: its locally-set values (incl. attached DPs) plus
        // any property carrying a {Binding}. Element-valued DPs are owned by the child-patch handlers.
        var declared = AuthoredProperties(source);
        foreach (var entry in source.GetLocalValueEntriesInternal())
        {
            if (entry.Value is not UIElement)
            {
                declared.Add(entry.Key);
            }
        }

        foreach (var dp in dps)
        {
            if (source.GetBindingExpression(dp) is BindingExpression sb && sb.ParentBinding != null)
            {
                declared.Add(dp);
            }
        }

        if (!PatchBaseline.TryGetValue(target, out var previouslyDeclared))
            previouslyDeclared = AuthoredProperties(target);
        if (previouslyDeclared.Count > 0)
        {
            foreach (var dp in previouslyDeclared)
            {
                if (declared.Contains(dp) || dp == FrameworkElement.NameProperty || dp == NameScope.NameScopeProperty || dp.ReadOnly)
                {
                    continue;
                }

                if (targetFe != null)
                {
                    DynamicResourceBindingOperations.ClearLocalDynamicResource(targetFe, dp);
                }

                target.ClearValue(dp);
            }
        }

        PatchBaseline.AddOrUpdate(target, declared);
    }

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Hot-reload reflectively enumerates the type's DependencyProperty fields.")]
    private static IReadOnlyList<DependencyProperty> GetDependencyPropertiesForType(Type type)
        => DependencyPropertyCache.GetOrAdd(type, static t =>
        {
            var result = new List<DependencyProperty>();
            for (var current = t; current != null; current = current.BaseType)
            {
                var fields = current.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                foreach (var field in fields)
                {
                    if (!typeof(DependencyProperty).IsAssignableFrom(field.FieldType))
                    {
                        continue;
                    }

                    if (field.GetValue(null) is DependencyProperty dp && !result.Contains(dp))
                    {
                        result.Add(dp);
                    }
                }
            }

            return result;
        });

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Hot-reload mirrors public CLR properties between matched types via reflection — opt-in development feature.")]
    private static void CopyClrProperties(object target, object source)
    {
        var targetType = target.GetType();
        var sourceType = source.GetType();
        if (!AreTypesCompatible(targetType, sourceType))
        {
            return;
        }

        // DP-backed CLR wrappers must NOT be mirrored here. property.GetValue reads the EFFECTIVE
        // value — defaults, inherited and styled values included — so mirroring them bakes the
        // never-shown parse tree's runtime state into the live element as local values: every patch
        // un-minimized the user's window (WindowState=Normal), reset its position (Left/Top=NaN),
        // and hardened inherited font values into local ones. Everything DP-backed is already
        // copied with correct local-only semantics (bindings, dynamic resources, delete-reverts)
        // by CopyDependencyProperties; this reflection pass exists ONLY for true CLR-only scalars.
        var dpBackedNames = DpBackedNamesCache.GetOrAdd(targetType, static t =>
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dp in GetDependencyPropertiesForType(t))
            {
                names.Add(dp.Name);
            }

            return names;
        });

        // Enumerates the SOURCE type's properties. When the target is an x:Class subtype and the source
        // is the parsed base type, subtype-only CLR properties are not mirrored — uncommon for XAML
        // roots, and all DPs (including inherited) are still covered by CopyDependencyProperties.
        var properties = sourceType.GetProperties(BindingFlags.Instance | BindingFlags.Public);
        foreach (var property in properties)
        {
            if (!property.CanRead || !property.CanWrite)
            {
                continue;
            }

            if (property.GetIndexParameters().Length != 0)
            {
                continue;
            }

            // "Handle"/"RenderTarget" are live-host plumbing, not markup state: the parsed source
            // tree never owns a native window or a render surface, so its values are always
            // zero/null. Mirroring them onto a shown window silently freezes presentation — the
            // compositor treats Handle==0 as an off-screen window and stops presenting frames
            // (values keep changing, the screen never does).
            if (property.Name is "Name" or "Parent" or "VisualParent" or "TemplatedParent"
                or "Handle" or "RenderTarget")
            {
                continue;
            }

            if (dpBackedNames.Contains(property.Name) || target is DependencyObject oldElement &&
                source is DependencyObject newElement && IsSameLiteral(oldElement, newElement, property.Name))
            {
                continue;
            }

            var propertyType = property.PropertyType;
            if (typeof(DependencyObject).IsAssignableFrom(propertyType)
                || typeof(System.Collections.IEnumerable).IsAssignableFrom(propertyType) && propertyType != typeof(string))
            {
                continue;
            }

            try
            {
                var value = property.GetValue(source);

                // Element-valued CLR properties (e.g. a Header holding a panel) are visual content,
                // not scalars — they are patched in place by the dedicated handlers (PatchHeaderIfPresent
                // etc.). Copying the reference here would reparent/steal the source element and may throw.
                if (value is UIElement)
                {
                    continue;
                }

                // Only write real differences. Re-setting an equal value is never needed for the
                // patch and hands every stateful setter (window chrome, IME, focus plumbing …) a
                // chance to run side effects mid-patch.
                object? currentValue = null;
                try
                {
                    currentValue = property.GetValue(target);
                }
                catch
                {
                    // Unreadable on the live instance — fall through and attempt the write.
                }

                if (Equals(currentValue, value))
                {
                    continue;
                }

                property.SetValue(target, value);
            }
            catch
            {
                // Ignore non-copyable CLR properties.
            }
        }
    }

    private static void CleanupDeadEntries(List<WeakReference<FrameworkElement>> entries)
    {
        entries.RemoveAll(static wr => !wr.TryGetTarget(out _));
    }

    private static bool AreTypesCompatible(Type targetType, Type sourceType)
    {
        return targetType == sourceType
               || sourceType.IsAssignableFrom(targetType)
               || targetType.IsAssignableFrom(sourceType);
    }

    private sealed class PatchCounters(FrameworkElement owner)
    {
        public FrameworkElement Owner { get; } = owner;
        public Dictionary<object, object> Matched { get; } = new(ReferenceEqualityComparer.Instance);
        public int UpdatedElements;
        public int FallbackReplacements;
        public int FailedElements;
    }
}
