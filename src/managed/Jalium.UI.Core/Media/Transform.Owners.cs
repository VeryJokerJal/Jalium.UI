using System.Runtime.CompilerServices;

namespace Jalium.UI.Media;

// Transform animations can assign a new transform every frame. Keep the
// common single render owner cheap and reuse its weak reference on swaps.
// Shared transforms and layout invalidations use the weak event manager.
public abstract partial class Transform
{
    private static readonly ConditionalWeakTable<UIElement, WeakReference<UIElement>> s_renderOwners = new();
    private WeakReference<UIElement>? _firstRenderOwner;

    internal void AddRenderOwner(UIElement owner)
    {
        var previous = Volatile.Read(ref _firstRenderOwner);
        if (previous == null || !previous.TryGetTarget(out _))
        {
            var reference = s_renderOwners.GetValue(owner, static item => new(item));
            if (Interlocked.CompareExchange(ref _firstRenderOwner, reference, previous) == previous)
            {
                if (previous == null) Changed += OnRenderOwnerChanged;
                return;
            }
        }
        TransformChangedEventManager.AddHandler(this, owner.OnRenderTransformSubPropertyChanged);
    }

    internal void RemoveRenderOwner(UIElement owner)
    {
        var current = Volatile.Read(ref _firstRenderOwner);
        if (current != null && current.TryGetTarget(out var first) && ReferenceEquals(first, owner))
        {
            Changed -= OnRenderOwnerChanged;
            Volatile.Write(ref _firstRenderOwner, null);
            return;
        }
        TransformChangedEventManager.RemoveHandler(this, owner.OnRenderTransformSubPropertyChanged);
    }

    private static void OnRenderOwnerChanged(object? sender, EventArgs args)
    {
        if (sender is Transform transform && Volatile.Read(ref transform._firstRenderOwner) is { } reference &&
            reference.TryGetTarget(out var owner))
            owner.OnRenderTransformSubPropertyChanged(transform, args);
    }
}

// A stylesheet may cache and share a transform long after its original page
// disappears. Keep both render and layout invalidation weak and AOT-safe.
internal sealed class TransformChangedEventManager : WeakEventManager
{
    private static readonly TransformChangedEventManager Current = new();

    internal static void AddHandler(Transform source, EventHandler handler) =>
        Current.ProtectedAddHandler(source, handler);

    internal static void RemoveHandler(Transform source, EventHandler handler) =>
        Current.ProtectedRemoveHandler(source, handler);

    protected override void StartListening(object source) => ((Transform)source).Changed += OnChanged;
    protected override void StopListening(object source) => ((Transform)source).Changed -= OnChanged;

    private void OnChanged(object? sender, EventArgs args)
    {
        if (sender != null) DeliverEvent(sender, args);
    }
}
