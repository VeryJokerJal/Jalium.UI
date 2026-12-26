namespace Jalium.UI;

public partial class ResourceDictionary
{
    // Capture slots, not their public values. Enumerating an entire compiled
    // theme through the indexer would run deferred factories during startup.
    internal sealed record MarkupSnapshot(
        Dictionary<object, object?> Values,
        ResourceDictionary[] Merged,
        Dictionary<object, ResourceDictionary> Themes,
        Dictionary<string, object> Names);

    internal MarkupSnapshot CaptureMarkup() => new(new(_innerDictionary), [.. _mergedDictionaries],
        _themeDictionaries == null ? [] : new(_themeDictionaries), new(_nameScope, StringComparer.Ordinal));

    internal static bool MatchesMarkup(object? original, object? current)
        => ReferenceEquals(original, current) ||
            original is DeferredResourceEntry deferred && deferred.WasResolvedTo(current);

    // Source, BaseUri, owners and event subscriptions belong to this live
    // instance. Replacing those would disconnect already loaded consumers.
    internal void ApplyMarkup(MarkupSnapshot state)
    {
        using var scope = DeferNotifications();
        _innerDictionary.Clear();
        foreach (var pair in state.Values) _innerDictionary.Add(pair.Key, pair.Value);
        _mergedDictionaries.Clear();
        foreach (var merged in state.Merged) _mergedDictionaries.Add(merged);
        _themeDictionaries?.Clear();
        foreach (var pair in state.Themes) ThemeDictionaries.Add(pair.Key, pair.Value);
        _nameScope.Clear();
        foreach (var pair in state.Names) _nameScope.Add(pair.Key, pair.Value);
        OnChanged();
    }
}
