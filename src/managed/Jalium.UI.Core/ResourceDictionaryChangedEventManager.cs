namespace Jalium.UI;

/// <summary>
/// Shares one typed source subscription while keeping resource owners weak.
/// A dictionary may outlive many pages that used it as their local resources.
/// </summary>
internal sealed class ResourceDictionaryChangedEventManager : WeakEventManager
{
    private static readonly ResourceDictionaryChangedEventManager Current = new(withKeys: false);
    private static readonly ResourceDictionaryChangedEventManager Merged = new(withKeys: true);
    private readonly bool _withKeys;
    private readonly object _maintenanceGate = new();
    private int _additionsSincePurge;
    private int _lastCollection = GC.CollectionCount(0);

    private ResourceDictionaryChangedEventManager(bool withKeys) => _withKeys = withKeys;

    internal static void AddHandler(ResourceDictionary source, EventHandler handler)
    {
        Current.ProtectedAddHandler(source, handler);
        Current.PurgeAfterCollection();
    }

    internal static void RemoveHandler(ResourceDictionary source, EventHandler handler)
        => Current.ProtectedRemoveHandler(source, handler);

    // A merged theme may be shared by many short-lived local dictionaries.
    // Keep their keyed notifications separate from plain owner notifications.
    internal static void AddMergedHandler(
        ResourceDictionary source, EventHandler<ResourceDictionary.ResourcesChangedEventArgs> handler)
    {
        Merged.ProtectedAddHandler(source, handler);
        Merged.PurgeAfterCollection();
    }

    internal static void RemoveMergedHandler(
        ResourceDictionary source, EventHandler<ResourceDictionary.ResourcesChangedEventArgs> handler)
        => Merged.ProtectedRemoveHandler(source, handler);

    protected override ListenerList NewListenerList() =>
        _withKeys ? new ListenerList<ResourceDictionary.ResourcesChangedEventArgs>() : base.NewListenerList();

    protected override void StartListening(object source)
    {
        var dictionary = (ResourceDictionary)source;
        if (_withKeys)
            dictionary.ChangedWithKeys += OnChanged;
        else
            dictionary.Changed += OnChanged;
    }

    protected override void StopListening(object source)
    {
        var dictionary = (ResourceDictionary)source;
        if (_withKeys)
            dictionary.ChangedWithKeys -= OnChanged;
        else
            dictionary.Changed -= OnChanged;
    }

    private void OnChanged(object? sender, EventArgs args)
    {
        if (sender is ResourceDictionary source) DeliverEvent(source, args);
    }

    private void PurgeAfterCollection()
    {
        bool purge;
        lock (_maintenanceGate)
        {
            // Detached construction and headless measurement need not pump idle
            // callbacks. Bound dead weak wrappers without scanning on each add.
            if (_additionsSincePurge < 64) _additionsSincePurge++;
            int collection = GC.CollectionCount(0);
            purge = _additionsSincePurge == 64 && collection != _lastCollection;
            if (purge)
            {
                _additionsSincePurge = 0;
                _lastCollection = collection;
            }
        }
        if (purge) PurgeStaleEntries();
    }
}
