using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using Jalium.UI.Controls;
using Jalium.UI.Diagnostics;
using Snapshot = Jalium.UI.ResourceDictionary.MarkupSnapshot;

namespace Jalium.UI.Markup;

public static partial class HotReloadRuntime
{
    private sealed class DictionaryMount(Uri source, Assembly? assembly, object? owner, WeakReference<ResourceDictionary>[] ambient,
        Snapshot declared, string? content)
    {
        public int Thread { get; } = Environment.CurrentManagedThreadId;
        public Uri Source { get; } = source;
        public Assembly? Assembly { get; } = assembly;
        public WeakReference<object>? Owner { get; set; } = owner == null ? null : new(owner);
        public WeakReference<ResourceDictionary>[] Ambient { get; } = ambient;
        public Snapshot Declared { get; set; } = declared;
        public string? Content { get; set; } = content;
        public List<StaticUse> Uses { get; } = [];
        public int NextCollection { get; set; } = 256;
    }

    private sealed record StaticUse(WeakReference<DependencyObject> Target, DependencyProperty Property, object Key);
    private sealed record LocalChange(DependencyObject Target, DependencyProperty Property, object? OldValue, object? NewValue);
    private sealed record DictionaryChange(ResourceDictionary Target, DictionaryMount Mount, Snapshot Old, Snapshot Incoming, Snapshot Merged);
    private static readonly ConditionalWeakTable<ResourceDictionary, DictionaryMount> DictionarySources = new();
    private static readonly ConditionalWeakTable<DependencyObject, Dictionary<DependencyProperty, StaticUse>> StaticUses = new();
    [ThreadStatic] private static bool t_hasDictionaryPatches;

    internal static void TrackDictionary(ResourceDictionary source, object? owner, IReadOnlyList<ResourceDictionary>? ambient, string? content)
    {
        if (source.Source == null) return;
        var references = ambient?.Where(parent => !ReferenceEquals(parent, source))
            .Select(parent => new WeakReference<ResourceDictionary>(parent)).ToArray() ?? [];
        DictionarySources.AddOrUpdate(source, new(source.Source, source.SourceAssembly, owner, references, source.CaptureMarkup(), content));
    }

    internal static void TrackDictionaryCopy(ResourceDictionary target, ResourceDictionary source, object owner)
    {
        if (!DictionarySources.TryGetValue(source, out var original)) return;
        // A property wrapper can be merged into preexisting application or window
        // resources. Only entries contributed by this file belong to the patch.
        var copy = new DictionaryMount(original.Source, original.Assembly, owner, original.Ambient, source.CaptureMarkup(), original.Content);
        DictionarySources.AddOrUpdate(target, copy);
        DictionarySources.Remove(source);
    }

    [RequiresUnreferencedCode("Checks the active resource parser scope.")]
    internal static string? GetDictionaryPatch(Uri source, ref Assembly? assembly)
    {
        if (XamlReader.IsLoadingDictionaryPatch(source)) throw new XamlParseException($"Cyclic resource dictionary '{source}'.");
        if (!t_hasDictionaryPatches) return null;
        foreach (var pair in DictionarySources)
        {
            var mount = pair.Value;
            if (mount.Thread != Environment.CurrentManagedThreadId || mount.Source != source || mount.Content == null)
                continue;
            if (mount.Assembly != assembly && !(source.IsAbsoluteUri && source.Scheme == "resource")) continue;
            assembly = mount.Assembly;
            return mount.Content;
        }
        return null;
    }

    // Both the builder and the text reader publish successful static lookups.
    // Retain no view or data context and never replace an unrelated local edit.
    private static void TrackStaticUse(object? sender, StaticResourceResolvedEventArgs args)
    {
        if (args.TargetObject is not DependencyObject target ||
            !DictionarySources.TryGetValue(args.ResourceDictionary, out var mount)) return;
        var property = args.TargetProperty switch
        {
            DependencyProperty dp => dp,
            PropertyInfo info => DependencyProperty.FromName(target.GetType(), info.Name),
            string name => DependencyProperty.FromName(target.GetType(), name),
            _ => null
        };
        if (property == null || property.ReadOnly || mount.Thread != Environment.CurrentManagedThreadId) return;
        var use = new StaticUse(new(target), property, args.ResourceKey);
        StaticUses.GetOrCreateValue(target)[property] = use;
        if (mount.Uses.Count >= mount.NextCollection)
        {
            mount.Uses.RemoveAll(IsObsolete);
            mount.NextCollection = Math.Max(256, mount.Uses.Count * 2);
        }
        mount.Uses.Add(use);
    }

    private static bool IsObsolete(StaticUse use)
        => !use.Target.TryGetTarget(out var item) || !StaticUses.TryGetValue(item, out var slots) ||
            !ReferenceEquals(slots.GetValueOrDefault(use.Property), use);

    private static void RemapStaticUses(DependencyObject target, DependencyObject source)
    {
        StaticUses.Remove(target);
        if (!StaticUses.TryGetValue(source, out var slots)) return;
        foreach (var use in slots.Values) use.Target.SetTarget(target);
        StaticUses.AddOrUpdate(target, slots);
        StaticUses.Remove(source);
    }

    private static void RemapResourceOwner(object owner, ResourceDictionary current, ResourceDictionary incoming, ResourceBaseline? old)
    {
        if (ReferenceEquals(current, incoming)) return;
        DictionarySources.Remove(current);
        if (old != null)
            foreach (var dictionary in old.Merged)
                if (!incoming.MergedDictionaries.Contains(dictionary)) DictionarySources.Remove(dictionary);
        if (DictionarySources.TryGetValue(incoming, out var mount))
            mount.Owner = new(owner);
    }

    static HotReloadRuntime() => ResourceDictionaryDiagnosticsStore.StaticResourceResolved += TrackStaticUse;

    private static Snapshot PreserveOverrides(Snapshot old, Snapshot declared, Snapshot next)
    {
        var values = new Dictionary<object, object?>(next.Values);
        foreach (var pair in old.Values)
            if (declared.Values.TryGetValue(pair.Key, out var original)
                ? !ResourceDictionary.MatchesMarkup(original, pair.Value) : !next.Values.ContainsKey(pair.Key))
                values[pair.Key] = pair.Value;
        var names = new Dictionary<string, object>(next.Names, StringComparer.Ordinal);
        foreach (var pair in old.Names)
            if (declared.Names.TryGetValue(pair.Key, out var previous)
                ? !ReferenceEquals(previous, pair.Value) : !names.ContainsKey(pair.Key))
                names[pair.Key] = pair.Value;
        var themes = new Dictionary<object, ResourceDictionary>(next.Themes);
        foreach (var pair in old.Themes)
            if (declared.Themes.TryGetValue(pair.Key, out var current)
                ? !ReferenceEquals(current, pair.Value) : !themes.ContainsKey(pair.Key))
                themes[pair.Key] = pair.Value;
        var merged = new List<ResourceDictionary>();
        var index = 0;
        foreach (var child in old.Merged)
        {
            if (Array.IndexOf(declared.Merged, child) < 0) merged.Add(child);
            else if (index < next.Merged.Length) merged.Add(next.Merged[index++]);
        }
        merged.AddRange(next.Merged.Skip(index));
        return new(values, [.. merged], themes, names);
    }

    private static bool MatchesSource(string selector, string path, DictionaryMount mount)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var source = mount.Source;
        var request = path.Replace('\\', '/');
        if (source.IsAbsoluteUri && source.IsFile)
            return Path.IsPathFullyQualified(path) && Path.GetFullPath(path).Equals(Path.GetFullPath(source.LocalPath), comparison);

        var relative = Uri.UnescapeDataString(source.IsAbsoluteUri ? source.AbsolutePath : source.OriginalString)
            .Replace('\\', '/').TrimStart('/');
        const string prefix = "!one.dictionary:";
        if (selector.StartsWith(prefix, StringComparison.Ordinal))
        {
            var expected = selector[prefix.Length..];
            var separator = expected.IndexOf('/');
            if (separator <= 0 || separator == expected.Length - 1) return false;
            if (source.IsAbsoluteUri) return source.Scheme == "resource" && expected.Equals(relative, comparison);
            if (mount.Assembly?.GetName().Name is { } name &&
                !expected[..separator].Equals(name, StringComparison.OrdinalIgnoreCase)) return false;
            return expected[(separator + 1)..].Equals(relative, comparison);
        }
        if (source.IsAbsoluteUri)
        {
            if (source.Scheme != "resource") return false;
            var slash = relative.IndexOf('/');
            if (slash <= 0) return false;
            relative = relative[(slash + 1)..];
        }
        return relative.Length > 0 && (request.Equals(relative, comparison) || request.EndsWith("/" + relative, comparison));
    }

    [RequiresUnreferencedCode("Reads the new resource markup against the original component's context.")]
    private static HotReloadPatchResult PatchDictionary(string selector, string path, string content)
    {
        var staged = new List<DictionaryChange>();
        var local = new List<LocalChange>();
        var applied = 0;
        var set = 0;
        try
        {
            var mounts = DictionarySources.Where(entry => entry.Value.Thread == Environment.CurrentManagedThreadId &&
                MatchesSource(selector, path, entry.Value)).ToArray();
            if (mounts.Length == 0) return new(0, 0, 0, "This resource dictionary is not loaded.");
            if (mounts.Select(m => m.Value.Source).Distinct().Skip(1).Any())
                return new(0, 0, 1, "Multiple resource sources match the saved file.");

            // Parse all instances in their original ambient scope before touching any
            // live dictionary. Relative child sources stay relative to the saved file.
            foreach (var (target, mount) in mounts)
            {
                object? owner = null;
                mount.Owner?.TryGetTarget(out owner);
                var ambient = mount.Ambient.Select(weak => weak.TryGetTarget(out var item) ? item : null)
                    .OfType<ResourceDictionary>().Where(item => item != target).ToArray();
                using var scope = TemplateAmbientResourceContext.Push(ambient);
                var parsed = XamlReader.ParseDictionaryPatch(mount.Source, mount.Assembly, owner, content);
                var incoming = parsed.CaptureMarkup();
                var prior = target.CaptureMarkup();
                var merged = PreserveOverrides(prior, mount.Declared, incoming);
                staged.Add(new(target, mount, prior, incoming, merged));

                mount.Uses.RemoveAll(IsObsolete);
                foreach (var use in mount.Uses)
                {
                    if (!use.Target.TryGetTarget(out var element) || element.HasBindingInternal(use.Property)) continue;
                    var current = element.ReadLocalValue(use.Property);
                    var previous = target.TryGetValue(use.Key, out var old) ? old : DependencyProperty.UnsetValue;
                    if (!ReferenceEquals(current, previous) && !Equals(current, previous)) continue;
                    if (prior.Values.TryGetValue(use.Key, out var before) && merged.Values.TryGetValue(use.Key, out var after)
                        && ReferenceEquals(before, after)) continue;
                    var next = parsed.TryGetValue(use.Key, out var value) ? value : DependencyProperty.UnsetValue;
                    if (!ReferenceEquals(next, previous)) local.Add(new(element, use.Property, current, next));
                }
            }

            foreach (var change in staged)
            {
                applied++;
                change.Target.ApplyMarkup(change.Merged);
            }
            foreach (var change in local)
            {
                set++;
                ApplyLocal(change, change.NewValue);
            }
            DynamicResourceBindingOperations.RefreshUnloaded();
            foreach (var change in staged)
            {
                change.Mount.Declared = change.Incoming;
                change.Mount.Content = content;
                if (change.Mount.Owner?.TryGetTarget(out var owner) == true && (owner is FrameworkElement fe &&
                    ReferenceEquals(fe.Resources, change.Target) || owner is Application app && ReferenceEquals(app.Resources, change.Target)))
                {
                    ResourceBaselines.AddOrUpdate(owner, new(change.Incoming.Values, [.. change.Incoming.Merged], change.Incoming.Themes));
                }
            }
            t_hasDictionaryPatches = true;
            return new(applied, 0, 0, "Resource dictionary updated.");
        }
        catch (Exception error)
        {
            var failures = new List<string> { error.Message };
            for (var i = set - 1; i >= 0; i--)
            {
                try { ApplyLocal(local[i], local[i].OldValue); }
                catch (Exception rollback) { failures.Add(rollback.Message); }
            }
            for (var i = applied - 1; i >= 0; i--)
            {
                try { staged[i].Target.ApplyMarkup(staged[i].Old); }
                catch (Exception rollback) { failures.Add(rollback.Message); }
            }
            if (applied > 0)
                try { DynamicResourceBindingOperations.RefreshUnloaded(); }
                catch (Exception rollback) { failures.Add(rollback.Message); }
            return new(0, 0, 1, string.Join(" | ", failures));
        }

        static void ApplyLocal(LocalChange change, object? value)
        {
            if (ReferenceEquals(value, DependencyProperty.UnsetValue)) change.Target.ClearValue(change.Property);
            else change.Target.SetValue(change.Property, value);
        }
    }
}
