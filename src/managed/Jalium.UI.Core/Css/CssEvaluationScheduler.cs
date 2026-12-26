using System.Runtime.CompilerServices;
using Jalium.UI.Media;
using Jalium.UI.Threading;

namespace Jalium.UI.Styling;

/// <summary>
/// Batches CSS re-evaluation per dispatcher (mirroring KeyboardFocusRevalidation): tree
/// changes and sheet swaps enqueue subtree roots, a Render-priority pass prunes nested
/// roots and evaluates each surviving subtree once. LayoutManager flushes pending work
/// before measuring so first-frame styling is in place (no FOUC).
/// </summary>
internal static class CssEvaluationScheduler
{
    private sealed class DispatcherState
    {
        public readonly PendingNodes SubtreeRoots = new(subtree: true);
        public readonly PendingNodes SelfElements = new(subtree: false);
        public readonly Action Callback;
        public volatile bool Scheduled;

        public DispatcherState(Dispatcher dispatcher) => Callback = () => Run(dispatcher, this);
    }

    private sealed class PendingNodes(bool subtree)
    {
        private readonly List<WeakReference<CssNode>?> _references = [];
        private int _count;

        public void Add(CssNode node)
        {
            if (node.IsCssEvaluationPending(subtree))
                return;

            if (_count < _references.Count)
                _references[_count] = new(node);
            else
                _references.Add(new(node));
            _count++;
            node.SetCssEvaluationPending(subtree, true);
        }

        public void DrainInto(HashSet<CssNode> liveNodes)
        {
            // Queued reevaluation must allow detached visuals to be collected.
            // Take strong references only for the active evaluation batch.
            for (int i = 0; i < _count; i++)
            {
                var reference = _references[i];
                if (reference is not null && reference.TryGetTarget(out var node))
                {
                    // Evaluation callbacks may enqueue this node for the next batch.
                    node.SetCssEvaluationPending(subtree, false);
                    liveNodes.Add(node);
                }
                // Reuse the list's backing array, not the weak handles.
                _references[i] = null;
            }
            _count = 0;
            if (_references.Count > MaxReusablePendingCount)
            {
                _references.RemoveRange(MaxReusablePendingCount, _references.Count - MaxReusablePendingCount);
                _references.Capacity = MaxReusablePendingCount;
            }
        }
    }

    private sealed class PendingEvaluation
    {
        public readonly HashSet<CssNode> SubtreeRoots = new();
        public readonly HashSet<CssNode> SelfElements = new();
    }

    private const int MaxChainDepth = 4096;
    private const int MaxReusablePendingCount = 128;
    private const int MaxReusableWalkCapacity = 4096;

    private sealed class SubtreeWalk
    {
        public readonly HashSet<CssNode> Visited = new();
        public readonly Stack<CssNode> Pending = new();
        public readonly HashSet<DependencyObject> SiblingIdentities = new(ReferenceEqualityComparer.Instance);
        public readonly List<CssNode> Children = new();
    }

    [ThreadStatic]
    private static SubtreeWalk? t_subtreeWalk;

    [ThreadStatic]
    private static SubtreeWalk? t_spareWalk;

    [ThreadStatic]
    private static PendingEvaluation? t_pendingEvaluation;

    private static readonly ConditionalWeakTable<Dispatcher, DispatcherState> s_states = new();

    public static void InvalidateSubtree(CssNode root) => Invalidate(root, subtree: true);

    /// <summary>Re-evaluates a single element (subject-position pseudo-class flips).</summary>
    public static void InvalidateElement(CssNode element) => Invalidate(element, subtree: false);

    /// <summary>Runs any pending evaluation synchronously (layout entry, tests).</summary>
    internal static bool HasPending(Dispatcher dispatcher)
        => s_states.TryGetValue(dispatcher, out var state) && state.Scheduled || CssCounters.HasPending(dispatcher) || CssFirstLine.HasPending(dispatcher);

    public static void FlushIfPending(Dispatcher dispatcher)
    {
        CssFontFaces.FlushNotifications(dispatcher);
        if (s_states.TryGetValue(dispatcher, out var state) && state.Scheduled)
        {
            Run(dispatcher, state);
        }
        CssCounters.Flush(dispatcher);
        CssFirstLine.FlushLayout(dispatcher);
        if (s_states.TryGetValue(dispatcher, out state) && state.Scheduled)
        {
            Run(dispatcher, state);
        }
    }

    private static void Invalidate(CssNode node, bool subtree)
    {
        var dispatcher = node.Dispatcher;
        // A node always belongs to the same dispatcher. Repeated tree changes
        // on its thread can reuse a pending entry without entering the queue lock.
        if (node.IsCssEvaluationPending(subtree) && dispatcher.CheckAccess())
            return;

        var state = s_states.GetValue(dispatcher, static owner => new DispatcherState(owner));
        lock (state)
        {
            if (dispatcher.HasShutdownStarted) return;

            (subtree ? state.SubtreeRoots : state.SelfElements).Add(node);
            if (state.Scheduled) return;
            state.Scheduled = true;
        }

        dispatcher.BeginInvoke(DispatcherPriority.Render, state.Callback);
    }

    private static void Run(Dispatcher dispatcher, DispatcherState state)
    {
        if (!state.Scheduled)
        {
            return; // Already flushed synchronously before the dispatcher callback fired.
        }

        var batch = t_pendingEvaluation ?? new PendingEvaluation();
        // Applying CSS can synchronously flush additional work from a property callback.
        t_pendingEvaluation = null;
        try
        {
            DrainPending(state, batch);
            var roots = batch.SubtreeRoots;
            var selfElements = batch.SelfElements;
            if (roots.Count == 0 && selfElements.Count == 0) return;

            foreach (var root in roots)
            {
                if (roots.Count > 1 && HasAncestorIn(root, roots))
                {
                    continue; // Covered by an enqueued ancestor's subtree pass.
                }

                EvaluateSubtree(root);
            }

            foreach (var element in selfElements)
            {
                if (roots.Count > 0 && (roots.Contains(element) || HasAncestorIn(element, roots)))
                {
                    continue; // Already evaluated within a subtree pass.
                }

                CssEngine.EvaluateElement(element);
            }

            CssCounters.Flush(dispatcher);
        }
        finally
        {
            batch.SubtreeRoots.Clear();
            batch.SelfElements.Clear();
            if (batch.SubtreeRoots.EnsureCapacity(0) <= MaxReusablePendingCount &&
                batch.SelfElements.EnsureCapacity(0) <= MaxReusablePendingCount)
                t_pendingEvaluation = batch;
        }
    }

    private static void DrainPending(DispatcherState state, PendingEvaluation batch)
    {
        lock (state)
        {
            if (!state.Scheduled) return;

            state.SubtreeRoots.DrainInto(batch.SubtreeRoots);
            state.SelfElements.DrainInto(batch.SelfElements);
            state.Scheduled = false;
        }
    }

    private static bool HasAncestorIn(CssNode element, HashSet<CssNode> roots)
    {
        var depth = 0;
        for (var current = element.FrameworkParent; current is not null && depth++ < MaxChainDepth;
             current = current.FrameworkParent)
        {
            if (roots.Contains(current))
            {
                return true;
            }
        }

        return false;
    }

    internal static void EvaluateSubtree(CssNode root)
        => VisitSubtree(root, CssEngine.EvaluateElement);

    internal static void VisitStyleSheets(CssNode root, Action<CssStyleSheetCollection> visit)
    {
        if (CssEngine.ApplicationStyleSheetsProvider?.Invoke() is { } application) visit(application);
        VisitSubtree(root, node =>
        {
            if (node.CssRuntimeState?.ScopedStyleSheets is { } sheets) visit(sheets);
        });
    }

    // Both rule evaluation and document-wide lookups require document order,
    // including duplicate suppression across authored, logical and visual children.
    internal static void VisitSubtree(CssNode root, Action<CssNode> visit)
    {
        var walk = t_subtreeWalk ?? new SubtreeWalk();
        // First use of a document rule can scan style sheets inside evaluation.
        // A nested walk must never share the active traversal's visited set.
        t_subtreeWalk = t_spareWalk;
        t_spareWalk = null;
        try
        {
            walk.Pending.Push(root);
            while (walk.Pending.TryPop(out var node))
            {
                if (!walk.Visited.Add(node))
                    continue;

                visit(node);
                walk.Children.Clear();
                foreach (var child in node.EnumerateChildren(walk.SiblingIdentities))
                    walk.Children.Add(child);
                for (int i = walk.Children.Count - 1; i >= 0; i--)
                    walk.Pending.Push(walk.Children[i]);
            }
        }
        finally
        {
            walk.Pending.Clear();
            walk.Children.Clear();
            walk.Visited.Clear();
            walk.SiblingIdentities.Clear();

            // Large document walks should not pin their backing arrays to the UI thread.
            if (walk.Visited.EnsureCapacity(0) <= MaxReusableWalkCapacity &&
                walk.Pending.EnsureCapacity(0) <= MaxReusableWalkCapacity &&
                walk.Children.Capacity <= MaxReusableWalkCapacity &&
                walk.SiblingIdentities.EnsureCapacity(0) <= MaxReusableWalkCapacity)
            {
                t_spareWalk = t_subtreeWalk;
                t_subtreeWalk = walk;
            }
        }
    }
}
