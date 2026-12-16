using System.Diagnostics;
using System.Linq;
using Jalium.UI.Diagnostics;
using Jalium.UI.Media;

namespace Jalium.UI;

/// <summary>
/// Per-pass layout telemetry returned by <see cref="LayoutManager.UpdateLayout"/>.
/// Lets the Window publish a per-frame "Layout" breakdown to DevTools so we can
/// tell apart "measure ate 20 ms" from "arrange ate 20 ms" from "we ran 12
/// invalidate→measure iterations because the tree is fighting itself".
/// </summary>
internal readonly struct LayoutPassResult
{
    public readonly long TotalTicks;
    public readonly long MeasureTicks;
    public readonly long ArrangeTicks;
    public readonly int MeasureCount;
    public readonly int ArrangeCount;
    public readonly int Iterations;

    public LayoutPassResult(long totalTicks, long measureTicks, long arrangeTicks,
                            int measureCount, int arrangeCount, int iterations)
    {
        TotalTicks = totalTicks;
        MeasureTicks = measureTicks;
        ArrangeTicks = arrangeTicks;
        MeasureCount = measureCount;
        ArrangeCount = arrangeCount;
        Iterations = iterations;
    }
}

/// <summary>
/// Manages the layout invalidation cycle for a visual tree.
/// Provides queue-based measure/arrange processing.
/// Similar to WPF's LayoutManager.
/// </summary>
internal sealed class LayoutManager
{
    private readonly HashSet<UIElement> _measureQueue = new();
    private readonly HashSet<UIElement> _arrangeQueue = new();
    private HashSet<UIElement>? _arrangeWithinSlot;
    private bool _canDeferPendingLayoutForWheel;
    private readonly List<UIElement> _measureSorted = new();
    private readonly List<UIElement> _arrangeSorted = new();
    private readonly Dictionary<Visual, int> _depthCache = new();
    private readonly Comparison<UIElement> _compareDepth;
    private bool _isUpdating;
    private int _layoutIterations;
    private int _startupTracedPasses;
    private const int MaxLayoutIterations = 250;
    // Iteration count that means "this tree is fighting itself" rather than
    // "a couple of invalidations settled". Well clear of any legitimate pass.
    private const int RunawayLayoutIterationThreshold = 32;
    private bool _reportedRunawayLayout;

    public LayoutManager()
    {
        _compareDepth = (first, second) => GetCachedDepth(first).CompareTo(GetCachedDepth(second));
    }

    /// <summary>
    /// Names the elements driving a pass that will not settle. A tree that keeps
    /// re-invalidating itself was previously invisible: the loop just truncated at
    /// <see cref="MaxLayoutIterations"/> and the frame shipped with whatever
    /// geometry it had, so an oscillation showed up as jitter on screen with
    /// nothing in any log to point at it.
    /// </summary>
    [Conditional("DEBUG")]
    private void ReportRunawayLayoutIfNeeded()
    {
        if (_reportedRunawayLayout || _layoutIterations < RunawayLayoutIterationThreshold)
        {
            return;
        }

        _reportedRunawayLayout = true;

        var culprits = _measureQueue.Concat(_arrangeQueue)
            .Distinct()
            .Take(5)
            .Select(e => $"{e.GetType().Name}(depth={GetCachedDepth(e)})");

        Debug.WriteLine(
            $"[Jalium.Layout] layout has not settled after {_layoutIterations} iterations " +
            $"(cap {MaxLayoutIterations}); still queued: {string.Join(", ", culprits)}. " +
            "Something in this subtree invalidates layout from inside measure or arrange.");
    }

    /// <summary>
    /// Queues an element for re-measurement.
    /// Measure invalidation implies arrange invalidation (matching WPF behavior).
    /// </summary>
    public void InvalidateMeasure(UIElement? element) => InvalidateMeasure(element, fromScrolling: false);

    internal void InvalidateMeasure(UIElement? element, bool fromScrolling)
    {
        if (element is null)
            return;

        RecordWheelLayoutDeferral(fromScrolling);
        if (_measureQueue.Add(element))
        {
            _arrangeQueue.Add(element);
            _arrangeWithinSlot?.Remove(element);
            PropagateInvalidMeasureUp(element);
        }
    }

    /// <summary>
    /// Queues an element for re-arrangement.
    /// </summary>
    public void InvalidateArrange(UIElement? element, bool withinCurrentSlot = false) =>
        InvalidateArrange(element, withinCurrentSlot, fromScrolling: false);

    internal void InvalidateArrange(UIElement? element, bool withinCurrentSlot, bool fromScrolling)
    {
        if (element is null)
            return;

        RecordWheelLayoutDeferral(withinCurrentSlot || fromScrolling);
        bool added = _arrangeQueue.Add(element);
        if (withinCurrentSlot)
        {
            if (added)
                (_arrangeWithinSlot ??= new()).Add(element);
        }
        else if (added || _arrangeWithinSlot?.Remove(element) == true)
        {
            PropagateInvalidArrangeUp(element);
        }
    }

    /// <summary>
    /// Removes an element from all queues (e.g., when removed from tree).
    /// </summary>
    public void Remove(UIElement? element)
    {
        if (element is null)
            return;

        _measureQueue.Remove(element);
        _arrangeQueue.Remove(element);
        _arrangeWithinSlot?.Remove(element);
    }

    /// <summary>
    /// Gets whether there are any elements pending layout.
    /// </summary>
    public bool HasPendingLayout => _measureQueue.Count > 0 || _arrangeQueue.Count > 0;

    // The other queued work only repositions children inside existing slots.
    internal bool HasPendingLayoutOutsideCurrentSlots =>
        _measureQueue.Count > 0 || _arrangeQueue.Count != (_arrangeWithinSlot?.Count ?? 0);

    internal bool HasPendingLayoutOutsideScrolling =>
        HasPendingLayoutOutsideCurrentSlots && !_canDeferPendingLayoutForWheel;

    private void RecordWheelLayoutDeferral(bool canDefer)
    {
        // Once another change joins the batch, input must flush it even if it
        // invalidates a control that scrolling already queued.
        _canDeferPendingLayoutForWheel = canDefer &&
            (!HasPendingLayoutOutsideCurrentSlots || _canDeferPendingLayoutForWheel);
    }

    /// <summary>
    /// Monotonically increasing token bumped each time UpdateLayout completes.
    /// Consumers (e.g. Window's per-frame hit-test memoize) compare this against
    /// a captured value to detect "is layout the same as when I last looked?".
    /// Wraps naturally on overflow; equality is the only operation used.
    /// </summary>
    public long Generation { get; private set; }

    /// <summary>
    /// Processes all pending measure and arrange operations.
    /// Called by Window before rendering.
    /// </summary>
    /// <param name="root">The root element (Window).</param>
    /// <param name="availableSize">The available size for the root.</param>
    public LayoutPassResult UpdateLayout(UIElement root, Size availableSize)
    {
        if (_isUpdating)
            return default;

        bool traceStartupPass = _startupTracedPasses < 2 && StartupDiagnostics.IsEnabled;
        int startupPass = traceStartupPass ? ++_startupTracedPasses : 0;
        int initialMeasureQueue = traceStartupPass ? _measureQueue.Count : 0;
        int initialArrangeQueue = traceStartupPass ? _arrangeQueue.Count : 0;
        using var startupPassScope = traceStartupPass
            ? StartupDiagnostics.Begin("LayoutManager.StartupPass", blocksUiThread: true)
            : default;

        // Pending CSS evaluation must land before measure so first-frame styling is in
        // place (no flash of unstyled content). One static-bool read when CSS is unused.
        using (traceStartupPass
            ? StartupDiagnostics.Begin("LayoutManager.StartupInitialCssFlush", blocksUiThread: true)
            : default)
        {
            if (Jalium.UI.Styling.CssEngine.IsActive)
            {
                Jalium.UI.Styling.CssEvaluationScheduler.FlushIfPending(root.Dispatcher);
            }
        }

        _isUpdating = true;
        _layoutIterations = 0;
        _reportedRunawayLayout = false;
        int measuredItems = 0;
        int arrangedItems = 0;
        // Wall-clock breakdown so DevTools can answer "is layout slow because
        // measure is heavy, arrange is heavy, or we're stuck iterating?" without
        // needing per-element diagnostics turned on. Stopwatch.GetTimestamp() is
        // ~10 ns on Windows so the inner deltas don't perturb the measurement.
        long totalStart = Stopwatch.GetTimestamp();
        long measureTicks = 0;
        long arrangeTicks = 0;
        long loopCssTicks = 0;
        long queueTicks = 0;
        int drainedMeasureItems = 0;
        int drainedArrangeItems = 0;
        int postCssMeasureQueue = traceStartupPass ? _measureQueue.Count : 0;
        int postCssArrangeQueue = traceStartupPass ? _arrangeQueue.Count : 0;
        List<StartupLayoutItem>? startupMeasureItems = traceStartupPass ? new(5) : null;
        List<StartupLayoutItem>? startupArrangeItems = traceStartupPass ? new(5) : null;

        try
        {
            // If queues are empty, do a full tree layout.
            if (_measureQueue.Count == 0 && _arrangeQueue.Count == 0)
            {
                var previousAvailableSize = traceStartupPass ? root.PreviousAvailableSize : default;
                long mStart = Stopwatch.GetTimestamp();
                root.Measure(availableSize);
                long itemMeasureTicks = Stopwatch.GetTimestamp() - mStart;
                measureTicks += itemMeasureTicks;
                if (traceStartupPass)
                    RecordStartupLayoutItem(startupMeasureItems!, root, itemMeasureTicks, previousAvailableSize, availableSize);
                measuredItems++;

                long aStart = Stopwatch.GetTimestamp();
                root.Arrange(new Rect(0, 0, availableSize.Width, availableSize.Height));
                long itemArrangeTicks = Stopwatch.GetTimestamp() - aStart;
                arrangeTicks += itemArrangeTicks;
                if (traceStartupPass)
                    RecordStartupLayoutItem(startupArrangeItems!, root, itemArrangeTicks, root.PreviousAvailableSize, availableSize);
                arrangedItems++;
                _layoutIterations = 1;
                if (!Jalium.UI.Styling.CssEvaluationScheduler.HasPending(root.Dispatcher))
                    return new LayoutPassResult(
                        Stopwatch.GetTimestamp() - totalStart,
                        measureTicks, arrangeTicks,
                        measuredItems, arrangedItems, 1);
            }

            // Iterative layout: measure and arrange may trigger further invalidations.
            while ((_measureQueue.Count > 0 || _arrangeQueue.Count > 0 || Jalium.UI.Styling.CssEvaluationScheduler.HasPending(root.Dispatcher))
                   && _layoutIterations < MaxLayoutIterations)
            {
                _layoutIterations++;
                ReportRunawayLayoutIfNeeded();
                long cssStart = traceStartupPass ? Stopwatch.GetTimestamp() : 0;
                Jalium.UI.Styling.CssEvaluationScheduler.FlushIfPending(root.Dispatcher);
                if (traceStartupPass)
                    loopCssTicks += Stopwatch.GetTimestamp() - cssStart;

                // Process measure queue: sort by depth (shallowest first).
                if (_measureQueue.Count > 0)
                {
                    long queueStart = traceStartupPass ? Stopwatch.GetTimestamp() : 0;
                    DrainQueue(_measureQueue, _measureSorted);

                    // Pre-compute depths for all elements before sorting
                    PrecomputeDepths(_measureSorted);
                    _measureSorted.Sort(_compareDepth);
                    if (traceStartupPass)
                    {
                        queueTicks += Stopwatch.GetTimestamp() - queueStart;
                        drainedMeasureItems += _measureSorted.Count;
                    }

                    long mStart = Stopwatch.GetTimestamp();
                    foreach (var element in _measureSorted)
                    {
                        if (!element.IsMeasureValid)
                        {
                            // Zombie guard — see IsInSameTreeAsRoot for the contract.
                            if (!IsInSameTreeAsRoot(element, root))
                                continue;

                            var measureSize = element == root
                                ? availableSize
                                : element.PreviousAvailableSize;

                            var previousAvailableSize = traceStartupPass ? element.PreviousAvailableSize : default;
                            long itemStart = traceStartupPass ? Stopwatch.GetTimestamp() : 0;
                            element.Measure(measureSize);
                            if (traceStartupPass)
                                RecordStartupLayoutItem(startupMeasureItems!, element, Stopwatch.GetTimestamp() - itemStart, previousAvailableSize, measureSize);
                            measuredItems++;
                        }
                    }
                    measureTicks += Stopwatch.GetTimestamp() - mStart;
                }

                // Process arrange queue: sort by depth (shallowest first).
                if (_arrangeQueue.Count > 0)
                {
                    long queueStart = traceStartupPass ? Stopwatch.GetTimestamp() : 0;
                    DrainQueue(_arrangeQueue, _arrangeSorted);
                    _arrangeWithinSlot?.Clear();

                    PrecomputeDepths(_arrangeSorted);
                    _arrangeSorted.Sort(_compareDepth);
                    if (traceStartupPass)
                    {
                        queueTicks += Stopwatch.GetTimestamp() - queueStart;
                        drainedArrangeItems += _arrangeSorted.Count;
                    }

                    long aStart = Stopwatch.GetTimestamp();
                    foreach (var element in _arrangeSorted)
                    {
                        if (!element.IsArrangeValid)
                        {
                            // Zombie guard — see IsInSameTreeAsRoot for the contract.
                            if (!IsInSameTreeAsRoot(element, root))
                                continue;

                            var rect = element == root
                                ? new Rect(0, 0, availableSize.Width, availableSize.Height)
                                : element.PreviousFinalRect;

                            long itemStart = traceStartupPass ? Stopwatch.GetTimestamp() : 0;
                            element.Arrange(rect);
                            if (traceStartupPass)
                                RecordStartupLayoutItem(startupArrangeItems!, element, Stopwatch.GetTimestamp() - itemStart, element.PreviousAvailableSize, rect.Size);
                            arrangedItems++;
                        }
                    }
                    arrangeTicks += Stopwatch.GetTimestamp() - aStart;
                }
            }
            return new LayoutPassResult(
                Stopwatch.GetTimestamp() - totalStart,
                measureTicks, arrangeTicks,
                measuredItems, arrangedItems, _layoutIterations);
        }
        finally
        {
            _isUpdating = false;
            // Scratch snapshots can contain elements detached during this pass.
            // Retain their capacity, not the retired visual tree or its data.
            _measureSorted.Clear();
            _arrangeSorted.Clear();
            _depthCache.Clear();
            Generation++;

            if (traceStartupPass)
            {
                long totalTicks = Stopwatch.GetTimestamp() - totalStart;
                double millisecondsPerTick = 1000.0 / Stopwatch.Frequency;
                long otherTicks = Math.Max(0, totalTicks - measureTicks - arrangeTicks - loopCssTicks - queueTicks);
                StartupDiagnostics.Mark(FormattableString.Invariant(
                    $"LayoutManager.StartupPassSummary pass={startupPass} totalMs={totalTicks * millisecondsPerTick:F3} measureMs={measureTicks * millisecondsPerTick:F3} arrangeMs={arrangeTicks * millisecondsPerTick:F3} loopCssMs={loopCssTicks * millisecondsPerTick:F3} queueMs={queueTicks * millisecondsPerTick:F3} otherMs={otherTicks * millisecondsPerTick:F3} measured={measuredItems} arranged={arrangedItems} iterations={_layoutIterations} initialMeasureQueue={initialMeasureQueue} initialArrangeQueue={initialArrangeQueue} postCssMeasureQueue={postCssMeasureQueue} postCssArrangeQueue={postCssArrangeQueue} drainedMeasure={drainedMeasureItems} drainedArrange={drainedArrangeItems} pendingMeasure={_measureQueue.Count} pendingArrange={_arrangeQueue.Count} cssActive={Jalium.UI.Styling.CssEngine.IsActive} cssPending={Jalium.UI.Styling.CssEvaluationScheduler.HasPending(root.Dispatcher)} topMeasure=[{FormatStartupLayoutItems(startupMeasureItems!)}] topArrange=[{FormatStartupLayoutItems(startupArrangeItems!)}]"),
                    blocksUiThread: true);
            }
        }
    }

    private readonly record struct StartupLayoutItem(
        UIElement Element, long Ticks, Size PreviousAvailableSize, Size Constraint);

    private static void RecordStartupLayoutItem(List<StartupLayoutItem> items, UIElement element,
        long ticks, Size previousAvailableSize, Size constraint)
    {
        int index = 0;
        while (index < items.Count && items[index].Ticks >= ticks)
            index++;
        if (index >= 5)
            return;
        items.Insert(index, new(element, ticks, previousAvailableSize, constraint));
        if (items.Count > 5)
            items.RemoveAt(5);
    }

    private static string FormatStartupLayoutItems(List<StartupLayoutItem> items) =>
        string.Join(";", items.Select(static item => FormattableString.Invariant(
            $"{item.Element.GetType().Name}#{(item.Element as FrameworkElement)?.Name}:ms={item.Ticks * 1000.0 / Stopwatch.Frequency:F3},previous={item.PreviousAvailableSize.Width:F2}x{item.PreviousAvailableSize.Height:F2},constraint={item.Constraint.Width:F2}x{item.Constraint.Height:F2}")));

    private static void DrainQueue(HashSet<UIElement> source, List<UIElement> destination)
    {
        destination.Clear();

        foreach (var element in source)
        {
            if (element is not null)
            {
                destination.Add(element);
            }
        }

        source.Clear();
    }

    // Both propagations stop at a layout-isolated element: its host lays it out from
    // a rectangle the host derives itself, so nothing above the host can be affected
    // by it. The element is already queued by the caller before this runs, so it is
    // never starved. Walking to the root anyway is what turned a scroll bar fading
    // in — or appearing — into a whole extra window-wide measure and arrange round.
    private void PropagateInvalidArrangeUp(UIElement element)
    {
        if (element.IsLayoutIsolated)
            return;

        var parent = element.VisualParent as UIElement;
        while (parent != null)
        {
            if (parent.IsArrangeValid)
                parent.MarkArrangeInvalid();
            _arrangeQueue.Add(parent);
            _arrangeWithinSlot?.Remove(parent);

            // The host itself still has to run: stop once it is queued.
            if (parent.IsLayoutIsolated)
                return;

            parent = parent.VisualParent as UIElement;
        }
    }

    private void PropagateInvalidMeasureUp(UIElement element)
    {
        if (element.IsLayoutIsolated)
            return;

        var parent = element.VisualParent as UIElement;
        while (parent != null)
        {
            if (parent.IsMeasureValid)
                parent.MarkMeasureInvalid();
            _measureQueue.Add(parent);
            _arrangeQueue.Add(parent);
            _arrangeWithinSlot?.Remove(parent);

            if (parent.IsLayoutIsolated)
                return;

            parent = parent.VisualParent as UIElement;
        }
    }

    /// <summary>
    /// Pre-computes depth for all elements in the list, caching intermediate results.
    /// Each parent chain is walked at most once due to memoization.
    /// </summary>
    private void PrecomputeDepths(List<UIElement> elements)
    {
        _depthCache.Clear();
        foreach (var element in elements)
        {
            GetCachedDepth(element);
        }
    }

    private int GetCachedDepth(Visual? element)
    {
        if (element is null)
            return -1;

        if (_depthCache.TryGetValue(element, out int cached))
            return cached;

        int depth = 0;
        var parent = element.VisualParent;
        if (parent != null)
        {
            depth = GetCachedDepth(parent) + 1;
        }

        _depthCache[element] = depth;
        return depth;
    }

    /// <summary>
    /// True when <paramref name="element"/> still belongs to the same visual tree as
    /// <paramref name="root"/> (identical tree tops walking <see cref="DependencyObject.VisualParent"/>).
    ///
    /// The sorted snapshots outlive the queues: an entry detached by an EARLIER entry's
    /// Measure/Arrange in the same drain (template re-apply, items-host teardown) is out of
    /// reach of the detach-time queue removal, yet would still be processed — a "zombie"
    /// measure/arrange with real side effects (e.g. a retired items host stealing containers).
    /// Because detached (FrameworkElement-derived) elements cannot re-enqueue (FindLayoutManager
    /// resolves no host), the drained snapshot is the only path that can layout them, so it must re-check
    /// connectivity per element AT PROCESSING TIME — a check at drain/sort time would miss
    /// mid-pass detaches, and memoizing per drain would go equally stale.
    ///
    /// Tree-top identity is deliberate, NOT "element reaches root": PopupWindow calls
    /// UpdateLayout with its content child as root, so live ancestors (the popup host itself)
    /// sit ABOVE root while PropagateInvalidMeasureUp queues them — they must keep processing.
    ///
    /// Skipped elements are skipped, never removed or revalidated: if one re-attaches,
    /// OnVisualParentChanged re-invalidates and re-enqueues it, so nothing is starved.
    /// </summary>
    private static bool IsInSameTreeAsRoot(UIElement element, UIElement root)
    {
        Visual top = element;
        while (top.VisualParent is { } parent)
            top = parent;

        Visual rootTop = root;
        while (rootTop.VisualParent is { } parent)
            rootTop = parent;

        return ReferenceEquals(top, rootTop);
    }
}
