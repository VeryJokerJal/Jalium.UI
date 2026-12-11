using System.Runtime.CompilerServices;

namespace Jalium.UI.Styling;

/// <summary>Tracks selector reads beyond a stylesheet's host, including ancestor and sibling states.</summary>
internal static class CssSelectorDependencies
{
    private static readonly ConditionalWeakTable<CssNode, CssSelectorSource> s_sources = new();
    internal static CssSelectorDependent For(CssNode node) => (node.CssRuntimeState ??= new()).SelectorDependent ??= new(node);
    internal static CssSelectorSource Source(CssNode node)
    {
        // A ConditionalWeakTable factory can run more than once for a key.
        // Subscribe only the instance that actually won registration.
        var source = s_sources.GetValue(node, static _ => new());
        source.Attach(node);
        return source;
    }
    internal static void TreeChanged(CssNode node)
    {
        if (s_sources.TryGetValue(node, out var source)) source.Notify(null);
    }

    internal static void NativeValueChanged(DependencyObject target, string property)
    {
        if (CssNode.Existing(target) is { } node && s_sources.TryGetValue(node, out var source))
            source.Notify(property);
    }
}

internal sealed class CssSelectorDependent(CssNode node)
{
    private readonly WeakReference<CssNode> _node = new(node);
    private readonly HashSet<CssSelectorSource> _sources = [];
    internal void Reset()
    {
        lock (_sources)
        {
            foreach (var source in _sources) source.Remove(this);
            _sources.Clear();
        }
    }

    internal void Observe(CssNode source, string? property)
    {
        var observer = CssSelectorDependencies.Source(source);
        lock (_sources)
        {
            _sources.Add(observer);
            observer.Add(this, property);
        }
    }
    internal void Invalidate() { if (_node.TryGetTarget(out var node)) CssEvaluationScheduler.InvalidateElement(node); }
}

internal sealed class CssSelectorSource
{
    private sealed class Subscription
    {
        internal WeakReference<CssSelectorDependent>? Dependent;
        internal HashSet<string>? Properties;
        internal bool Tree;

        internal bool TryGetDependent([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CssSelectorDependent? target)
        {
            target = null;
            return Dependent?.TryGetTarget(out target) == true;
        }
    }

    private readonly List<Subscription> _subscriptions = [];
    private Subscription? _spareSubscription;

    private bool _attached;

    internal void Attach(CssNode source)
    {
        lock (_subscriptions)
        {
            if (_attached) return;
            source.PropertyChangedInternal += (property, _, _) => Notify(property.Name);
            _attached = true;
        }
    }

    internal void Add(CssSelectorDependent dependent, string? property)
    {
        lock (_subscriptions)
        {
            Subscription? found = null;
            for (var i = _subscriptions.Count - 1; i >= 0; i--)
            {
                var subscription = _subscriptions[i];
                if (!subscription.TryGetDependent(out var target))
                {
                    ReleaseSubscription(i, subscription);
                    continue;
                }
                if (ReferenceEquals(target, dependent))
                    found = subscription;
            }
            if (found is null)
            {
                found = _spareSubscription ?? new();
                _spareSubscription = null;
                // Only recycle the subscription's managed storage. A weak
                // handle may already have been finalized when its former
                // owning graph becomes reachable again. Never retarget it.
                found.Dependent = new(dependent);
                _subscriptions.Add(found);
            }

            if (property is null) found.Tree = true;
            else (found.Properties ??= new(StringComparer.Ordinal)).Add(property);
        }
    }

    internal void Remove(CssSelectorDependent dependent)
    {
        lock (_subscriptions)
        {
            for (var i = _subscriptions.Count - 1; i >= 0; i--)
            {
                var subscription = _subscriptions[i];
                if (!subscription.TryGetDependent(out var target) || ReferenceEquals(target, dependent))
                    ReleaseSubscription(i, subscription);
            }
        }
    }

    internal void Notify(string? property)
    {
        CssSelectorDependent? first = null;
        List<CssSelectorDependent>? remaining = null;
        lock (_subscriptions)
        {
            for (var i = _subscriptions.Count - 1; i >= 0; i--)
            {
                var subscription = _subscriptions[i];
                if (!subscription.TryGetDependent(out var target))
                    ReleaseSubscription(i, subscription);
                else if (property is null ? subscription.Tree : subscription.Properties?.Contains(property) == true)
                {
                    if (first is null) first = target;
                    else (remaining ??= []).Add(target!);
                }
            }
        }
        // Dispatcher wakeup and re-evaluation can reenter Observe/Reset.
        // Notify the captured dependents only after releasing the source lock.
        first?.Invalidate();
        if (remaining is not null)
            foreach (var target in remaining) target.Invalidate();
    }

    private void ReleaseSubscription(int index, Subscription subscription)
    {
        _subscriptions.RemoveAt(index);
        if (_spareSubscription is not null) return;

        subscription.Dependent = null;
        subscription.Tree = false;
        subscription.Properties?.Clear();
        _spareSubscription = subscription;
    }
}
