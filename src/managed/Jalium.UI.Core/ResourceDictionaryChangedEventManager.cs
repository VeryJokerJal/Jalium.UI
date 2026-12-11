namespace Jalium.UI;

/// <summary>
/// Shares one typed source subscription while keeping resource owners weak.
/// A dictionary may outlive many pages that used it as their local resources.
/// </summary>
internal sealed class ResourceDictionaryChangedEventManager : WeakEventManager
{
    private static readonly ResourceDictionaryChangedEventManager Current = new();
    private readonly object _maintenanceGate = new();
    private int _additionsSincePurge;
    private int _lastCollection = GC.CollectionCount(0);

    private ResourceDictionaryChangedEventManager() { }

    internal static void AddHandler(ResourceDictionary source, EventHandler handler)
    {
        Current.ProtectedAddHandler(source, handler);
        Current.PurgeAfterCollection();
    }

    internal static void RemoveHandler(ResourceDictionary source, EventHandler handler)
        => Current.ProtectedRemoveHandler(source, handler);

    protected override void StartListening(object source)
        => ((ResourceDictionary)source).Changed += OnChanged;

    protected override void StopListening(object source)
        => ((ResourceDictionary)source).Changed -= OnChanged;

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
