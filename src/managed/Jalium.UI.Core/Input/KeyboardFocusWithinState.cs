using System.Runtime.InteropServices;
using Jalium.UI.Media;

namespace Jalium.UI.Input;

/// <summary>Tracks focus ancestry even when an overlay's input owner or visual parent changes.</summary>
internal static class KeyboardFocusWithinState
{
    // A removed popup must not retain its content until the next focus change.
    private static WeakReference<UIElement>[] s_tracked = [];
    private static long s_generation;

    [ThreadStatic]
    private static UpdateScratch? t_scratch;

    internal static void Update(UIElement? oldFocus, UIElement? newFocus, IEnumerable<UIElement>? oldAncestors = null)
    {
        var scratch = t_scratch ?? new UpdateScratch();
        t_scratch = null;
        try
        {
            var ancestors = scratch.Ancestors;
            foreach (var reference in s_tracked)
                if (reference.TryGetTarget(out var element))
                    ancestors.TryAdd(element, new TrackedAncestor { Reference = reference });
            Collect(oldFocus, ancestors, scratch.Visited);
            if (oldAncestors != null)
                foreach (var element in oldAncestors)
                    ancestors.TryAdd(element, default);

            var live = scratch.LiveOrder;
            Collect(newFocus, ancestors, scratch.Visited, live);
            var generation = unchecked(++s_generation);

            // Keep both sets until callbacks finish so a reentrant update or an
            // exception can still clear every flag that may have been set.
            var pending = new WeakReference<UIElement>[ancestors.Count];
            int index = 0;
            foreach (var (element, state) in ancestors)
                pending[index++] = state.Reference ?? new WeakReference<UIElement>(element);
            s_tracked = pending;

            foreach (var (element, state) in ancestors)
            {
                if (generation != s_generation) return;
                if (!state.IsLive) element.UpdateIsKeyboardFocusWithin(false);
            }
            foreach (var element in live)
            {
                if (generation != s_generation) return;
                element.UpdateIsKeyboardFocusWithin(true);
            }
            if (generation == s_generation)
            {
                var tracked = new WeakReference<UIElement>[live.Count];
                for (int i = 0; i < live.Count; i++)
                    tracked[i] = ancestors[live[i]].Reference!;
                s_tracked = tracked;
            }
        }
        finally
        {
            // Callbacks can rent a separate buffer while this update is active.
            if (t_scratch is null)
            {
                scratch.Clear();
                t_scratch = scratch;
            }
        }
    }

    private static void Collect(
        UIElement? focus, Dictionary<UIElement, TrackedAncestor> ancestors, HashSet<Visual> visited,
        List<UIElement>? liveOrder = null)
    {
        bool hasInputParent = false;
        Walk(input: false);
        if (hasInputParent)
            Walk(input: true);

        void Walk(bool input)
        {
            visited.Clear();
            for (Visual? current = focus; current != null && visited.Count < 4096 && visited.Add(current);
                current = input ? InputRoute.GetParent(current) : current.VisualParent)
            {
                hasInputParent |= current is IInputRouteParentProvider;
                if (current is UIElement element)
                {
                    ref var state = ref CollectionsMarshal.GetValueRefOrAddDefault(ancestors, element, out _);
                    if (liveOrder is not null && !state.IsLive)
                    {
                        state.IsLive = true;
                        state.Reference ??= new WeakReference<UIElement>(element);
                        liveOrder.Add(element);
                    }
                }
            }
        }
    }

    private struct TrackedAncestor
    {
        internal WeakReference<UIElement>? Reference;
        internal bool IsLive;
    }

    private sealed class UpdateScratch
    {
        internal readonly Dictionary<UIElement, TrackedAncestor> Ancestors = new(ReferenceEqualityComparer.Instance);
        internal readonly HashSet<Visual> Visited = new(ReferenceEqualityComparer.Instance);
        internal readonly List<UIElement> LiveOrder = [];

        internal void Clear()
        {
            Ancestors.Clear();
            Visited.Clear();
            LiveOrder.Clear();
        }
    }
}
