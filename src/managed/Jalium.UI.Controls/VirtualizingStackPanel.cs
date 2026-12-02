using System.Collections.Specialized;
using System.Diagnostics;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Controls.Virtualization;
using Jalium.UI.Styling;
using Jalium.UI.Threading;

using Jalium.UI.Media;

namespace Jalium.UI.Controls;

/// <summary>
/// Arranges and virtualizes content on a single line oriented horizontally or vertically.
/// Generates and recycles item containers based on the current viewport plus cache.
/// </summary>
public class VirtualizingStackPanel : VirtualizingPanel, IScrollInfo
{
    protected internal override bool HasLogicalOrientation => true;

    protected internal override Orientation LogicalOrientation => Orientation;

    #region Dependency Properties

    /// <summary>
    /// Identifies the Orientation dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public static readonly DependencyProperty OrientationProperty =
        DependencyProperty.Register(nameof(Orientation), typeof(Orientation), typeof(VirtualizingStackPanel),
            new PropertyMetadata(Orientation.Vertical, OnLayoutPropertyChanged));

    /// <summary>
    /// Identifies the Spacing dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public static readonly DependencyProperty SpacingProperty =
        DependencyProperty.Register(nameof(Spacing), typeof(double), typeof(VirtualizingStackPanel),
            new PropertyMetadata(0.0, OnLayoutPropertyChanged));

    #endregion

    #region CLR Properties

    /// <summary>
    /// Gets or sets the dimension by which child elements are stacked.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public Orientation Orientation
    {
        get => (Orientation)GetValue(OrientationProperty)!;
        set => SetValue(OrientationProperty, value);
    }

    /// <summary>
    /// Gets or sets the uniform distance, in device-independent pixels, inserted between
    /// adjacent realized items along the stacking axis. Spacing is accounted for when
    /// sizing the extent, resolving scroll offsets, and laying out realized containers.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public double Spacing
    {
        get => (double)GetValue(SpacingProperty)!;
        set => SetValue(SpacingProperty, value);
    }

    private double EffectiveSpacing
    {
        get
        {
            var value = Spacing;
            return (double.IsNaN(value) || double.IsInfinity(value) || value < 0) ? 0 : value;
        }
    }

    /// <summary>
    /// Returns the scroll-axis offset (including cumulative spacing) for the start of
    /// the item at <paramref name="index"/>.
    /// </summary>
    private double GetSpacedOffset(int index) => ApplySpacing(_heightIndex.GetOffsetForIndex(index), index);

    private double GetSpacedOffset(int index, ref ItemHeightIndex.OffsetCursor cursor) =>
        ApplySpacing(_heightIndex.GetOffsetForIndex(index, ref cursor), index);

    private double ApplySpacing(double baseOffset, int index)
    {
        var spacing = EffectiveSpacing;
        if (spacing <= 0 || index <= 0) return baseOffset;
        return baseOffset + index * spacing;
    }

    /// <summary>
    /// Returns the total scroll-axis extent including inter-item spacing.
    /// </summary>
    private double GetSpacedExtent()
    {
        var count = _heightIndex.Count;
        if (count <= 0) return 0;
        var spacing = EffectiveSpacing;
        return _heightIndex.TotalHeight + Math.Max(0, count - 1) * spacing;
    }

    /// <summary>
    /// Binary-search the item index whose visual band contains the given spaced offset.
    /// The inter-item gap (spacing band) after item i is attributed to item i.
    /// </summary>
    private int GetIndexAtSpacedOffset(double spacedOffset)
    {
        var spacing = EffectiveSpacing;
        if (spacing <= 0) return _heightIndex.GetIndexAtOffset(spacedOffset);

        var count = _heightIndex.Count;
        if (count <= 0) return -1;
        if (spacedOffset <= 0) return 0;
        if (spacedOffset >= GetSpacedExtent()) return count - 1;

        int lo = 0;
        int hi = count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            double midStart = _heightIndex.GetOffsetForIndex(mid) + mid * spacing;
            double nextStart = midStart + _heightIndex.GetHeightAt(mid);
            if (mid < count - 1) nextStart += spacing;

            if (spacedOffset < midStart) hi = mid - 1;
            else if (spacedOffset >= nextStart) lo = mid + 1;
            else return mid;
        }
        return Math.Clamp(lo, 0, count - 1);
    }

    /// <summary>
    /// Gets or sets the virtualization mode.
    /// </summary>
    /// <remarks>
    /// When this panel is the items host of a templated <see cref="ItemsControl"/>, the getter
    /// reflects the OWNING control's attached value (owner precedence). The panel-local setter is only
    /// honored for code-only panels with no owner.
    /// </remarks>
    public VirtualizationMode VirtualizationMode
    {
        get => GetVirtualizationMode(GetOwner());
        set => SetVirtualizationMode(this, value);
    }

    /// <summary>
    /// Gets or sets the scroll unit.
    /// </summary>
    /// <remarks>
    /// When this panel is the items host of a templated <see cref="ItemsControl"/>, the getter
    /// reflects the OWNING control's attached value (owner precedence). The panel-local setter is only
    /// honored for code-only panels with no owner.
    /// </remarks>
    public ScrollUnit ScrollUnit
    {
        get => GetScrollUnit(GetOwner());
        set => SetScrollUnit(this, value);
    }

    #endregion

    #region Cleanup Routed Event

    /// <summary>
    /// Identifies the attached event raised before a realized item is virtualized away.
    /// </summary>
    public static readonly RoutedEvent CleanUpVirtualizedItemEvent =
        EventManager.RegisterRoutedEvent(
            "CleanUpVirtualizedItemEvent",
            RoutingStrategy.Direct,
            typeof(CleanUpVirtualizedItemEventHandler),
            typeof(VirtualizingStackPanel));

    /// <summary>Adds a handler for <see cref="CleanUpVirtualizedItemEvent"/>.</summary>
    public static void AddCleanUpVirtualizedItemHandler(
        DependencyObject element,
        CleanUpVirtualizedItemEventHandler handler) =>
        AddAttachedHandler(element, handler);

    /// <summary>Removes a handler for <see cref="CleanUpVirtualizedItemEvent"/>.</summary>
    public static void RemoveCleanUpVirtualizedItemHandler(
        DependencyObject element,
        CleanUpVirtualizedItemEventHandler handler) =>
        RemoveAttachedHandler(element, handler);

    private static void AddAttachedHandler(DependencyObject element, Delegate handler)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(handler);

        switch (element)
        {
            case UIElement uiElement:
                uiElement.AddHandler(CleanUpVirtualizedItemEvent, handler);
                break;
            case ContentElement contentElement:
                contentElement.AddHandler(CleanUpVirtualizedItemEvent, handler);
                break;
            case UIElement3D uiElement3D:
                uiElement3D.AddHandler(CleanUpVirtualizedItemEvent, handler);
                break;
            default:
                throw new ArgumentException("The element must support routed events.", nameof(element));
        }
    }

    private static void RemoveAttachedHandler(DependencyObject element, Delegate handler)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(handler);

        switch (element)
        {
            case UIElement uiElement:
                uiElement.RemoveHandler(CleanUpVirtualizedItemEvent, handler);
                break;
            case ContentElement contentElement:
                contentElement.RemoveHandler(CleanUpVirtualizedItemEvent, handler);
                break;
            case UIElement3D uiElement3D:
                uiElement3D.RemoveHandler(CleanUpVirtualizedItemEvent, handler);
                break;
            default:
                throw new ArgumentException("The element must support routed events.", nameof(element));
        }
    }

    /// <summary>Raises the cleanup event on the owning <see cref="ItemsControl"/>.</summary>
    protected virtual void OnCleanUpVirtualizedItem(CleanUpVirtualizedItemEventArgs e)
    {
        var owner = ItemsOwner ?? ItemsControl.GetItemsOwner(this);
        owner?.RaiseEvent(e);
    }

    #endregion

    #region Private Fields

    private readonly SortedList<int, UIElement> _realizedContainers = new();
    private ItemHeightIndex _heightIndex = new(28);
    private RealizationWindow _currentWindow = RealizationWindow.Empty;
    private double _arrangedOffset = double.NaN;
    private static readonly TimeSpan s_cacheRefillDelay = TimeSpan.FromMilliseconds(90);
    private DispatcherTimer? _cacheRefillTimer;
    private WeakReference<VirtualizingStackPanel>? _scrollCacheRefillTarget;
    private long _lastCacheDeferral;
    private long _lastScrollOffsetChange;
    private bool _isScrollBurst;

    // Two-offset model (T7): _requestedOffset is what the IScrollInfo caller asked for (kept sticky,
    // may be +Infinity for scroll-to-end); _computedOffset is the coerced value committed against the
    // live extent and surfaced through HorizontalOffset/VerticalOffset. The commit is SYNCHRONOUS so
    // Jalium's synchronous-pull ScrollViewer/StackPanel/ItemsPresenter read-back contract is preserved.
    private double _requestedOffset;
    private double _computedOffset;
    private int _bringIntoViewIndex = -1;
    private Size _extent;
    private Size _viewport;
    // The scroll-axis viewport used to calculate the latest realization
    // window. Measure can run with an unbounded constraint before the first
    // arrange reveals the real viewport.
    private double _measuredViewportAxis;
    private double _viewportRecoveryArrangeAxis = double.NaN;
    private double _maxCrossAxis;
    private int _lastKnownItemCount = -1;

    // Reusable buffer to avoid allocations in RecycleOutsideWindow / DetachRealizedRange.
    private readonly List<int> _recycleBuffer = new();
    private Dictionary<UIElement, bool>? _earlyCleanupDecisions;

    // Incremental-collection-change machinery (T6).
    private bool _measureInProgress;
    private bool _itemsChangedDuringMeasure;
    private bool _structureDirty;
    private readonly List<KeyValuePair<int, UIElement>> _shiftBuffer = new();

    #endregion

    #region IScrollInfo Implementation

    /// <summary>
    /// Gets or sets whether the panel can scroll horizontally.
    /// </summary>
    public bool CanHorizontallyScroll { get; set; }

    /// <summary>
    /// Gets or sets whether the panel can scroll vertically.
    /// </summary>
    public bool CanVerticallyScroll { get; set; }

    /// <summary>
    /// Gets the horizontal extent of the content.
    /// </summary>
    public double ExtentWidth => _extent.Width;

    /// <summary>
    /// Gets the vertical extent of the content.
    /// </summary>
    public double ExtentHeight => _extent.Height;

    /// <summary>
    /// Gets the horizontal viewport size.
    /// </summary>
    public double ViewportWidth => _viewport.Width;

    /// <summary>
    /// Gets the vertical viewport size.
    /// </summary>
    public double ViewportHeight => _viewport.Height;

    /// <summary>
    /// Gets the horizontal scroll offset.
    /// </summary>
    public double HorizontalOffset => Orientation == Orientation.Horizontal ? _computedOffset : 0;

    /// <summary>
    /// Gets the vertical scroll offset.
    /// </summary>
    public double VerticalOffset => Orientation == Orientation.Vertical ? _computedOffset : 0;

    /// <summary>
    /// Gets or sets the scroll owner.
    /// </summary>
    public ScrollViewer? ScrollOwner { get; set; }

    /// <summary>
    /// Scrolls up by one line.
    /// </summary>
    public void LineUp()
    {
        if (Orientation == Orientation.Vertical)
        {
            ScrollByLine(-1);
        }
        else
        {
            SetHorizontalOffset(_computedOffset - GetAverageItemSize());
        }
    }

    /// <summary>
    /// Scrolls down by one line.
    /// </summary>
    public void LineDown()
    {
        if (Orientation == Orientation.Vertical)
        {
            ScrollByLine(1);
        }
        else
        {
            SetHorizontalOffset(_computedOffset + GetAverageItemSize());
        }
    }

    /// <summary>
    /// Scrolls left by one line.
    /// </summary>
    public void LineLeft()
    {
        if (Orientation == Orientation.Horizontal)
        {
            ScrollByLine(-1);
        }
        else
        {
            SetVerticalOffset(_computedOffset - GetAverageItemSize());
        }
    }

    /// <summary>
    /// Scrolls right by one line.
    /// </summary>
    public void LineRight()
    {
        if (Orientation == Orientation.Horizontal)
        {
            ScrollByLine(1);
        }
        else
        {
            SetVerticalOffset(_computedOffset + GetAverageItemSize());
        }
    }

    /// <summary>
    /// Scrolls up by one page.
    /// </summary>
    public void PageUp() => SetOffset(_computedOffset - GetViewportAxisSize());

    /// <summary>
    /// Scrolls down by one page.
    /// </summary>
    public void PageDown() => SetOffset(_computedOffset + GetViewportAxisSize());

    /// <summary>
    /// Scrolls left by one page.
    /// </summary>
    public void PageLeft() => SetOffset(_computedOffset - GetViewportAxisSize());

    /// <summary>
    /// Scrolls right by one page.
    /// </summary>
    public void PageRight() => SetOffset(_computedOffset + GetViewportAxisSize());

    /// <summary>
    /// Handles mouse wheel scrolling.
    /// </summary>
    public void MouseWheelUp() => LineUp();

    /// <summary>
    /// Handles mouse wheel scrolling.
    /// </summary>
    public void MouseWheelDown() => LineDown();

    /// <summary>
    /// Handles mouse wheel scrolling.
    /// </summary>
    public void MouseWheelLeft() => LineLeft();

    /// <summary>
    /// Handles mouse wheel scrolling.
    /// </summary>
    public void MouseWheelRight() => LineRight();

    /// <summary>
    /// Sets the horizontal scroll offset.
    /// </summary>
    public void SetHorizontalOffset(double offset)
    {
        if (Orientation != Orientation.Horizontal)
        {
            return;
        }

        SetOffset(offset);
    }

    /// <summary>
    /// Sets the vertical scroll offset.
    /// </summary>
    public void SetVerticalOffset(double offset)
    {
        if (Orientation != Orientation.Vertical)
        {
            return;
        }

        SetOffset(offset);
    }

    /// <summary>
    /// Makes the specified visual visible.
    /// </summary>
    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (Generator != null && visual is DependencyObject container)
        {
            var index = Generator.IndexFromContainer(container);
            if (index >= 0)
            {
                BringIndexIntoView(index);
            }
        }

        return rectangle;
    }

    #endregion

    #region Layout

    /// <inheritdoc />
    protected override bool CanHierarchicallyScrollAndVirtualizeCore => true;

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        if (!ShouldVirtualize())
        {
            _cacheRefillTimer?.Stop();
            return MeasureNonVirtualized(availableSize);
        }

        _measureInProgress = true;
        BeginVisualChildUpdates();
        try
        {
            _itemsChangedDuringMeasure = false;
            var result = MeasureVirtualizedPass(availableSize);

            // A reentrant structural mutation (e.g. a binding side-effect in PrepareContainerForItem
            // that edited the collection) was deferred during the pass above. Re-derive once from the
            // post-mutation generator state. Hard cap of one retry to avoid hangs if a prepare
            // side-effect mutates the collection on every pass.
            if (_itemsChangedDuringMeasure)
            {
                _itemsChangedDuringMeasure = false;

                // The deferred change left the realized map + height index keyed by PRE-mutation
                // indices (OnItemsChanged returned early without touching them). RealizeContainer
                // hands back a cached container for an already-present index WITHOUT consulting the
                // generator, and EnsureHeightIndex only grows the tail — so a retry over that stale
                // state would keep inserted/removed/moved items in their old slots until a later full
                // reset. Reset to a clean baseline first so the retry re-realizes every index from the
                // post-mutation generator. (Reentrant structural mutation is rare, so the full
                // re-realize on this path is an acceptable cost for correctness.)
                ResetVirtualizationState(GetItemCount());
                result = MeasureVirtualizedPass(availableSize);
            }

            return result;
        }
        finally
        {
            _earlyCleanupDecisions?.Clear();
            _measureInProgress = false;
            EndVisualChildUpdates();
        }
    }

    private Size MeasureVirtualizedPass(Size availableSize)
    {
        _earlyCleanupDecisions?.Clear();
        var itemCount = GetItemCount();
        EnsureHeightIndex(itemCount);

        var previousViewport = _viewport;
        SetViewport(CoerceViewport(availableSize));
        var viewportAxisSize = GetAxisSize(_viewport);
        _measuredViewportAxis = viewportAxisSize;
        if (IsUsableViewportAxis(_viewportRecoveryArrangeAxis) &&
            viewportAxisSize >= _viewportRecoveryArrangeAxis - 0.5)
        {
            // Release the one-shot latch only when measure actually adopted
            // the arrange viewport that requested recovery. A smaller finite
            // constraint is still a valid measure, but clearing the latch for
            // it would make an incompatible parent ping-pong forever.
            _viewportRecoveryArrangeAxis = double.NaN;
        }

        if (itemCount == 0)
        {
            _cacheRefillTimer?.Stop();
            ClearRealizedContainers(recycle: true);
            _currentWindow = RealizationWindow.Empty;
            _structureDirty = false;
            UpdateExtent(itemCount, availableSize);
            return FinishMeasurePass(availableSize);
        }

        var (cacheBefore, cacheAfter) = GetCachePixels(viewportAxisSize);

        // A distant item's estimated offset can move while this pass learns row
        // sizes. Measure the requested item first and keep it in the realization
        // window until its final position is known.
        var bringIntoViewIndex = _bringIntoViewIndex;
        _bringIntoViewIndex = -1;
        if (bringIntoViewIndex >= 0 && bringIntoViewIndex < itemCount)
        {
            var target = RealizeContainer(bringIntoViewIndex);
            if (target != null)
            {
                target.Measure(Orientation == Orientation.Vertical
                    ? new Size(availableSize.Width, double.PositiveInfinity)
                    : new Size(double.PositiveInfinity, availableSize.Height));
                _heightIndex.SetMeasuredHeight(bringIntoViewIndex, GetAxisSize(target.DesiredSize));
                ScrollIndexIntoViewport(bringIntoViewIndex);
            }
        }
        else
        {
            bringIntoViewIndex = -1;
        }

        // Re-resolve the requested offset (which may be the +Infinity scroll-to-end sentinel) against
        // the live extent for this pass's window math, then commit it.
        SetComputedOffset(CoerceOffset(_requestedOffset));
        var windowStartOffset = Math.Max(0, _computedOffset - cacheBefore);
        var viewportEndOffset = _computedOffset + viewportAxisSize;
        var windowEndOffset = viewportEndOffset + cacheAfter;

        var startIndex = Math.Max(0, GetIndexAtSpacedOffset(windowStartOffset));
        if (bringIntoViewIndex >= 0) startIndex = Math.Min(startIndex, bringIntoViewIndex);
        var endIndex = Math.Min(itemCount - 1,
            Math.Max(startIndex, GetIndexAtSpacedOffset(windowEndOffset)));

        var newWindow = endIndex >= startIndex
            ? new RealizationWindow(startIndex, endIndex)
            : RealizationWindow.Empty;

        // Fast path: if the realization window hasn't changed AND no structural mutation occurred,
        // skip re-realize and recycle. The _structureDirty guard closes the "hole" bug: after an
        // in-window insert the recomputed window can numerically equal _currentWindow, and the fast
        // path (which only re-measures already-realized children) would otherwise never realize the
        // inserted index, leaving a blank gap. We must still re-measure any child whose measure was
        // invalidated (e.g. a TreeViewItem that expanded/collapsed) so height offsets stay correct.
        if (bringIntoViewIndex < 0 && !_structureDirty && newWindow.Equals(_currentWindow) && _realizedContainers.Count > 0)
        {
            var anyHeightChanged = false;
            var maxCrossAxis = 0.0;
            for (int i = 0; i < _realizedContainers.Count; i++)
            {
                var child = _realizedContainers.Values[i];
                var childAvailable = Orientation == Orientation.Vertical
                    ? new Size(availableSize.Width, double.PositiveInfinity)
                    : new Size(double.PositiveInfinity, availableSize.Height);

                // Always offer the current cross-axis constraint. UIElement.Measure is
                // already O(1) when both validity and constraint match, while a window
                // width change must remeasure realized wrapped rows even though their
                // IsMeasureValid flag was still true from the previous viewport.
                child.Measure(childAvailable);
                var axis = GetAxisSize(child.DesiredSize);
                maxCrossAxis = Math.Max(maxCrossAxis, GetCrossAxisSize(child.DesiredSize));
                var idx = _realizedContainers.Keys[i];
                var oldHeight = _heightIndex.GetHeightAt(idx);
                if (Math.Abs(axis - oldHeight) > 0.5)
                {
                    _heightIndex.SetMeasuredHeight(idx, axis);
                    anyHeightChanged = true;
                }
            }

            _maxCrossAxis = maxCrossAxis;

            UpdateExtent(itemCount, availableSize);

            if (!anyHeightChanged)
            {
                _cacheRefillTimer?.Stop();
                return FinishMeasurePass(availableSize);
            }

            // Heights changed — the realization window boundaries may have shifted,
            // so fall through to the full realization path below.
        }

        // The start index stays fixed during realization. Release rows before it
        // so incoming rows can reuse their templates in the same measure pass.
        // Measuring variable-height rows can still move the end index.
        if (!_structureDirty && !_currentWindow.IsEmpty &&
            startIndex > _currentWindow.StartIndex && endIndex > _currentWindow.EndIndex &&
            VirtualizationMode == VirtualizationMode.Recycling)
        {
            RecycleOutsideWindow(new RealizationWindow(startIndex, itemCount - 1), beforeRealization: true);
            if (_itemsChangedDuringMeasure)
                return CoerceDesiredSize(availableSize);
        }

        bool stableCacheViewport = (cacheBefore > 0 || cacheAfter > 0) && IsUsableViewportAxis(viewportAxisSize) &&
            previousViewport == _viewport && !_structureDirty && !_currentWindow.IsEmpty &&
            bringIntoViewIndex < 0 && GetType() == typeof(VirtualizingStackPanel) &&
            IsLoaded && GetWindowHostOrNull() is Window;

        // Fill the viewport before creating new offscreen rows during repeated input or a large move.
        // A follow-up measure can run at the same offset after the viewport was arranged.
        // It still belongs to the scroll burst, so leave cache refill to the idle timer.
        // End-anchored requests need the full window as the extent changes.
        var scrollDistance = Math.Abs(_computedOffset - _arrangedOffset);
        bool deferCache = stableCacheViewport && CanDeferScrollCache(viewportEndOffset) &&
            (scrollDistance >= viewportAxisSize * 0.25 || IsScrollBurstInProgress());

        // Make rows beyond the estimated trailing cache available to earlier
        // rows in the same pass. Realization can extend the window as sizes change.
        if (deferCache && cacheAfter > 0 && _computedOffset < _arrangedOffset &&
            startIndex < _currentWindow.StartIndex && endIndex < _currentWindow.EndIndex &&
            VirtualizationMode == VirtualizationMode.Recycling)
        {
            RecycleOutsideWindow(new RealizationWindow(0, endIndex), beforeRealization: true);
            if (_itemsChangedDuringMeasure)
                return CoerceDesiredSize(availableSize);
        }

        var realizationStart = deferCache && cacheBefore > 0 ? GetViewportRealizationStart(startIndex) : startIndex;

        // Measuring cache rows can also move the estimated first row during refill.
        bool checkViewportStart = stableCacheViewport && cacheBefore > 0 && double.IsFinite(_requestedOffset);
        double requiredViewportEnd = deferCache && cacheAfter > 0 ? viewportEndOffset : double.PositiveInfinity;
        endIndex = RealizeWindow(realizationStart, windowEndOffset, availableSize, bringIntoViewIndex,
            requiredViewportEnd, out var cacheDeferred, checkViewportStart);
        if (checkViewportStart && !_itemsChangedDuringMeasure)
        {
            var latestOffset = CoerceOffset(_requestedOffset);
            if (GetSpacedOffset(realizationStart) > latestOffset || latestOffset != _computedOffset)
            {
                // Recompute the viewport start with a stable estimate. Leave missing
                // leading cache rows for idle unless the scroll offset itself moved.
                startIndex = Math.Min(startIndex, GetIndexAtSpacedOffset(Math.Max(0, latestOffset - cacheBefore)));
                if (deferCache && latestOffset == _computedOffset && CanDeferScrollCache(viewportEndOffset))
                {
                    realizationStart = GetViewportRealizationStart(startIndex);
                }
                else
                {
                    realizationStart = startIndex;
                    requiredViewportEnd = double.PositiveInfinity;
                }
                endIndex = RealizeWindow(realizationStart, Math.Max(windowEndOffset, latestOffset + viewportAxisSize + cacheAfter),
                    availableSize, bringIntoViewIndex, requiredViewportEnd, out cacheDeferred, updateHeightEstimate: false);
            }
        }

        cacheDeferred |= realizationStart > startIndex;
        _currentWindow = endIndex >= realizationStart
            ? new RealizationWindow(realizationStart, endIndex)
            : RealizationWindow.Empty;

        // Keep previously realized rows in the cache while the missing rows
        // wait. _currentWindow still describes only the contiguous measured range.
        var retainedEnd = cacheDeferred ? Math.Max(endIndex, GetIndexAtSpacedOffset(windowEndOffset)) : endIndex;
        RecycleOutsideWindow(new RealizationWindow(startIndex, retainedEnd));
        if (cacheDeferred && !_itemsChangedDuringMeasure)
            ScheduleCacheRefill();
        else
            _cacheRefillTimer?.Stop();

        _structureDirty = false;
        UpdateExtent(itemCount, availableSize);

        if (bringIntoViewIndex >= 0) ScrollIndexIntoViewport(bringIntoViewIndex);

        return FinishMeasurePass(availableSize);
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        if (!ShouldVirtualize())
        {
            return ArrangeNonVirtualized(finalSize);
        }

        SetViewport(CoerceViewport(finalSize));
        SetComputedOffset(CoerceOffset(_computedOffset));
        var offset = _computedOffset;
        // A stationary viewport covers the old and new paint of the arranged rows.
        var viewportDamage = GetType() == typeof(VirtualizingStackPanel) &&
            double.IsFinite(_arrangedOffset) && _arrangedOffset != offset && finalSize == RenderSize &&
            !CssPositionedLayout.HasPositionedElementsInSubtree(this)
            ? InvalidateArrangedChildrenViewport()
            : null;

        // SortedList iterates in key order — no allocation needed
        bool vertical = Orientation == Orientation.Vertical;
        var offsetCursor = new ItemHeightIndex.OffsetCursor();
        for (int i = 0; i < _realizedContainers.Count; i++)
        {
            var index = _realizedContainers.Keys[i];
            var child = _realizedContainers.Values[i];
            var itemOffset = GetSpacedOffset(index, ref offsetCursor) - offset;
            var itemExtent = _heightIndex.GetHeightAt(index);

            var slot = vertical
                ? new Rect(0, itemOffset, finalSize.Width, itemExtent)
                : new Rect(itemOffset, 0, itemExtent, finalSize.Height);
            child.ArrangeInViewport(slot, viewportDamage);

            child.Visibility = Visibility.Visible;
        }
        _arrangedOffset = offset;

        UpdateExtent(GetItemCount(), finalSize);

        // An outer ScrollViewer can first measure this panel with an
        // unbounded scroll axis, reducing the realization window to one item,
        // and only reveal a finite viewport during arrange. Queue one
        // corrective measure so the remaining visible items are realized
        // without requiring a user scroll.
        var arrangeViewportAxis = GetViewportAxisSize();
        if (ShouldRequestViewportRecovery(arrangeViewportAxis))
        {
            _viewportRecoveryArrangeAxis = arrangeViewportAxis;
            InvalidateMeasure();
        }

        return finalSize;
    }

    /// <inheritdoc />
    protected override HitTestResult? HitTestCore(Point point)
    {
        var bounds = VisualBounds;
        if (!bounds.Contains(point) || Visibility != Visibility.Visible)
        {
            return null;
        }

        var localPoint = new Point(point.X - bounds.X, point.Y - bounds.Y);

        // Respect the layout clip the renderer applies — realized containers may
        // have VisualBounds that extend past the panel viewport along the scroll
        // axis, so a permissive hit-test would otherwise select an item that was
        // clipped away.
        if (!IsPointInsideLayoutClip(localPoint))
        {
            return null;
        }

        if (_realizedContainers.Count > 0)
        {
            var axisOffset = Orientation == Orientation.Vertical
                ? localPoint.Y + _computedOffset
                : localPoint.X + _computedOffset;

            var estimatedIndex = GetIndexAtSpacedOffset(axisOffset);
            int neighborChecks = 0;
            if (estimatedIndex >= 0)
            {
                if (TryHitRealizedContainer(estimatedIndex, localPoint, out var directHit))
                {
                    return directHit;
                }

                for (int delta = 1; delta <= 2; delta++)
                {
                    neighborChecks++;
                    if (TryHitRealizedContainer(estimatedIndex - delta, localPoint, out var beforeHit))
                    {
                        return beforeHit;
                    }

                    neighborChecks++;
                    if (TryHitRealizedContainer(estimatedIndex + delta, localPoint, out var afterHit))
                    {
                        return afterHit;
                    }
                }
            }
        }

        return base.HitTestCore(point);
    }

    #endregion

    #region Virtualization Support

    /// <inheritdoc />
    protected internal override void BringIndexIntoView(int index)
    {
        var itemCount = GetItemCount();
        if (index < 0 || index >= itemCount)
        {
            return;
        }

        ScrollIndexIntoViewport(index);
        if (ShouldVirtualize())
        {
            _bringIntoViewIndex = index;
            InvalidateMeasure();
        }
    }

    private void ScrollIndexIntoViewport(int index)
    {
        var itemStart = GetSpacedOffset(index);
        var itemEnd = itemStart + _heightIndex.GetHeightAt(index);
        var viewportAxis = GetViewportAxisSize();
        if (viewportAxis <= 0)
        {
            SetOffset(itemStart);
            return;
        }

        if (itemStart < _computedOffset)
        {
            SetOffset(itemStart);
        }
        else if (itemEnd > _computedOffset + viewportAxis)
        {
            SetOffset(itemEnd - viewportAxis);
        }
    }

    /// <inheritdoc />
    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        _bringIntoViewIndex = -1;
        // Reentrant structural mutation during measure (e.g. a binding side-effect in
        // PrepareContainerForItem editing the collection): do NOT mutate the height index / realized
        // map under the in-flight realize loop. Defer to the bounded restart in MeasureOverride.
        if (_measureInProgress)
        {
            _itemsChangedDuringMeasure = true;
            _structureDirty = true;
            InvalidateMeasure();
            return;
        }

        var itemCount = GetItemCount();

        // The first structural event (before any measure established the count) initializes cleanly
        // via the full reset path — the incremental primitives assume an established index.
        if (_lastKnownItemCount < 0)
        {
            ResetVirtualizationState(itemCount);
            InvalidateMeasure();
            return;
        }

        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Add:
            {
                var idx = args.ItemIndex;
                var n = args.ItemCount;
                if (idx < 0 || n <= 0)
                {
                    ResetVirtualizationState(itemCount);
                    break;
                }

                _heightIndex.InsertRange(idx, n);
                ShiftRealizedKeys(idx, n);
                if (!_currentWindow.IsEmpty)
                {
                    if (idx <= _currentWindow.StartIndex)
                    {
                        _currentWindow = new RealizationWindow(_currentWindow.StartIndex + n, _currentWindow.EndIndex + n);
                    }
                    else if (idx <= _currentWindow.EndIndex)
                    {
                        _currentWindow = RealizationWindow.Empty;
                    }

                    // idx > EndIndex: window unchanged.
                }

                _lastKnownItemCount = itemCount;
                _structureDirty = true;
                break;
            }

            case NotifyCollectionChangedAction.Remove:
            {
                var idx = args.ItemIndex;
                var n = args.ItemCount;
                if (idx < 0 || n <= 0)
                {
                    ResetVirtualizationState(itemCount);
                    break;
                }

                // The generator already recycled the removed containers; drop the panel's visuals +
                // bookkeeping for [idx, idx+n) (do NOT recycle again), then shift the trailing keys.
                DetachRealizedRange(idx, n);
                _heightIndex.RemoveRange(idx, n);
                ShiftRealizedKeys(idx + n, -n);
                if (!_currentWindow.IsEmpty)
                {
                    if (idx + n <= _currentWindow.StartIndex)
                    {
                        _currentWindow = new RealizationWindow(_currentWindow.StartIndex - n, _currentWindow.EndIndex - n);
                    }
                    else if (idx > _currentWindow.EndIndex)
                    {
                        // window entirely after the removal: unchanged.
                    }
                    else
                    {
                        _currentWindow = RealizationWindow.Empty;
                    }
                }

                _lastKnownItemCount = itemCount;
                _structureDirty = true;
                break;
            }

            case NotifyCollectionChangedAction.Replace:
            {
                var idx = args.ItemIndex;
                var n = args.ItemCount;
                if (idx < 0 || n <= 0)
                {
                    ResetVirtualizationState(itemCount);
                    break;
                }

                // The generator already recycled the old containers; drop the panel's visual +
                // bookkeeping so the next measure re-realizes with the new item. The item count is
                // unchanged, so heights stay and re-measure on realize; window stays put.
                DetachRealizedRange(idx, n);
                _lastKnownItemCount = itemCount;
                _structureDirty = true;
                break;
            }

            case NotifyCollectionChangedAction.Move:
            {
                var oldIdx = args.OldItemIndex;
                var newIdx = args.ItemIndex;
                var n = args.ItemCount;
                if (oldIdx < 0 || newIdx < 0 || n <= 0 || oldIdx == newIdx)
                {
                    ResetVirtualizationState(itemCount);
                    break;
                }

                var lo = Math.Min(oldIdx, newIdx);
                var hi = Math.Max(oldIdx, newIdx) + n;
                DetachRealizedRange(lo, hi - lo);
                _heightIndex.MoveRange(oldIdx, newIdx, n);
                if (!_currentWindow.IsEmpty && !(hi <= _currentWindow.StartIndex || lo > _currentWindow.EndIndex))
                {
                    _currentWindow = RealizationWindow.Empty;
                }

                _lastKnownItemCount = itemCount;
                _structureDirty = true;
                break;
            }

            default:
                ResetVirtualizationState(itemCount);
                break;
        }

        if (ShouldItemsChangeAffectLayoutCore(true, args))
        {
            InvalidateMeasure();
        }
        else
        {
            // WPF avoids a full layout pass for mutations strictly beyond a full realized
            // viewport. Keep the scroll metrics current using the already-updated height index.
            UpdateExtent(itemCount, _viewport);
            CommitComputedOffset(_requestedOffset);
            ScrollOwner?.InvalidateScrollInfo();
        }
    }

    /// <inheritdoc />
    protected override bool ShouldItemsChangeAffectLayoutCore(
        bool areItemChangesLocal,
        ItemsChangedEventArgs args)
    {
        if (!ShouldVirtualize() || !areItemChangesLocal || args == null ||
            _currentWindow.IsEmpty || GetViewportAxisSize() <= 0 ||
            GetSpacedExtent() <= GetViewportAxisSize() + 0.01)
        {
            return true;
        }

        int generatedEndExclusive = _currentWindow.EndIndex + 1;
        int startIndex = ResolveChangeIndex(args.ItemIndex, args.Position);
        if (startIndex < 0)
        {
            return true;
        }

        return args.Action switch
        {
            NotifyCollectionChangedAction.Remove =>
                args.ItemUICount > 0 || startIndex < generatedEndExclusive,
            NotifyCollectionChangedAction.Replace => args.ItemUICount > 0,
            NotifyCollectionChangedAction.Add => startIndex < generatedEndExclusive,
            NotifyCollectionChangedAction.Move =>
                ShouldMoveAffectLayout(args, startIndex, generatedEndExclusive),
            _ => true
        };
    }

    private bool ShouldMoveAffectLayout(
        ItemsChangedEventArgs args,
        int startIndex,
        int generatedEndExclusive)
    {
        int oldIndex = ResolveChangeIndex(args.OldItemIndex, args.OldPosition);
        return oldIndex < 0 ||
               startIndex < generatedEndExclusive ||
               oldIndex < generatedEndExclusive;
    }

    private int ResolveChangeIndex(int absoluteIndex, GeneratorPosition position)
    {
        if (absoluteIndex >= 0)
        {
            return absoluteIndex;
        }

        return Generator?.IndexFromGeneratorPosition(position) ?? -1;
    }

    private void ResetVirtualizationState(int itemCount)
    {
        _bringIntoViewIndex = -1;
        _heightIndex.Reset(itemCount, _heightIndex.EstimatedHeight);
        ClearRealizedContainers(recycle: true);
        _currentWindow = RealizationWindow.Empty;
        _lastKnownItemCount = itemCount;
        _structureDirty = true;
    }

    /// <summary>
    /// Removes the realized container (visual child + bookkeeping) for each key in
    /// [<paramref name="start"/>, start+count). The generator has already recycled these entries, so
    /// this only drops the panel's view of them; the next measure re-realizes. Visuals are detached
    /// BEFORE any key shift so Children stays ascending-by-key.
    /// </summary>
    private void DetachRealizedRange(int start, int count)
    {
        if (_realizedContainers.Count == 0 || count <= 0)
        {
            return;
        }

        _recycleBuffer.Clear();
        for (int i = 0; i < _realizedContainers.Count; i++)
        {
            var key = _realizedContainers.Keys[i];
            if (key >= start && key < start + count)
            {
                _recycleBuffer.Add(key);
            }
        }

        for (int i = 0; i < _recycleBuffer.Count; i++)
        {
            var key = _recycleBuffer[i];
            var child = _realizedContainers[key];
            var visualIndex = Children.IndexOf(child);
            if (visualIndex >= 0)
            {
                RemoveInternalChildRange(visualIndex, 1);
            }

            _realizedContainers.Remove(key);
        }
    }

    /// <summary>
    /// Shifts every realized key &gt;= <paramref name="fromIndex"/> by <paramref name="delta"/>,
    /// preserving the container objects. Does NOT touch Children: a uniform shift of a contiguous
    /// suffix preserves ascending order, matching the generator's own _realizedItems shift so the
    /// panel keys stay equal to the generator keys.
    /// </summary>
    private void ShiftRealizedKeys(int fromIndex, int delta)
    {
        if (_realizedContainers.Count == 0 || delta == 0)
        {
            return;
        }

        _shiftBuffer.Clear();
        for (int i = 0; i < _realizedContainers.Count; i++)
        {
            var key = _realizedContainers.Keys[i];
            if (key >= fromIndex)
            {
                _shiftBuffer.Add(new KeyValuePair<int, UIElement>(key, _realizedContainers.Values[i]));
            }
        }

        for (int i = 0; i < _shiftBuffer.Count; i++)
        {
            _realizedContainers.Remove(_shiftBuffer[i].Key);
        }

        for (int i = 0; i < _shiftBuffer.Count; i++)
        {
            _realizedContainers[_shiftBuffer[i].Key + delta] = _shiftBuffer[i].Value;
        }
    }

    /// <inheritdoc />
    protected override void OnClearChildren()
    {
        base.OnClearChildren();
        _realizedContainers.Clear();
        _currentWindow = RealizationWindow.Empty;
    }

    /// <inheritdoc />
    protected override double GetItemOffsetCore(UIElement child)
    {
        ArgumentNullException.ThrowIfNull(child);
        int index = Generator?.IndexFromContainer(child) ?? -1;
        return index >= 0 ? GetSpacedOffset(index) : 0;
    }

    /// <summary>Called after the viewport size data changes.</summary>
    protected virtual void OnViewportSizeChanged(Size oldViewportSize, Size newViewportSize)
    {
    }

    /// <summary>Called after the viewport offset data changes.</summary>
    protected virtual void OnViewportOffsetChanged(Vector oldViewportOffset, Vector newViewportOffset)
    {
    }

    #endregion

    #region Internal Helpers

    private bool ShouldVirtualize()
    {
        return GetIsVirtualizing(GetOwner()) && Generator != null;
    }

    private int GetItemCount()
    {
        return Generator?.ItemCount ?? Children.Count;
    }

    private void EnsureHeightIndex(int itemCount)
    {
        if (_lastKnownItemCount == itemCount)
        {
            return;
        }

        if (_lastKnownItemCount < 0)
        {
            _heightIndex.Reset(itemCount, _heightIndex.EstimatedHeight);
        }
        else
        {
            _heightIndex.EnsureCount(itemCount);
        }

        _lastKnownItemCount = itemCount;
    }

    private int GetViewportRealizationStart(int cacheStart)
    {
        var start = Math.Max(cacheStart, GetIndexAtSpacedOffset(_computedOffset));
        // Keep already realized rows adjoining the viewport.
        while (start > cacheStart && _realizedContainers.ContainsKey(start - 1))
            start--;
        return start;
    }

    private int RealizeWindow(int startIndex, double windowEndOffset, Size availableSize, int requiredIndex,
        double requiredViewportEnd, out bool cacheDeferred, bool checkViewportStart = false, bool updateHeightEstimate = true)
    {
        cacheDeferred = false;
        _maxCrossAxis = 0;
        var endIndex = startIndex - 1;
        var index = startIndex;
        var itemOffset = _heightIndex.GetOffsetForIndex(startIndex);
        var currentOffset = ApplySpacing(itemOffset, startIndex);

        while (index < _heightIndex.Count && (currentOffset <= windowEndOffset || index <= requiredIndex))
        {
            // The measured heights may have changed the extent or moved the
            // first realized row. Finish the full window if coverage changed.
            if (currentOffset > requiredViewportEnd && index > requiredIndex &&
                !_itemsChangedDuringMeasure && !_realizedContainers.ContainsKey(index) &&
                _computedOffset + GetViewportAxisSize() <= requiredViewportEnd &&
                CoerceOffset(_requestedOffset) == _computedOffset &&
                GetSpacedOffset(startIndex) <= _computedOffset)
            {
                cacheDeferred = true;
                break;
            }

            var child = RealizeContainer(index);
            if (child == null)
            {
                break;
            }

            var childAvailable = Orientation == Orientation.Vertical
                ? new Size(availableSize.Width, double.PositiveInfinity)
                : new Size(double.PositiveInfinity, availableSize.Height);

            child.Measure(childAvailable);
            var axis = GetAxisSize(child.DesiredSize);
            var cross = GetCrossAxisSize(child.DesiredSize);
            var previousEstimate = _heightIndex.EstimatedHeight;
            _heightIndex.SetMeasuredHeight(index, axis, updateHeightEstimate);
            _maxCrossAxis = Math.Max(_maxCrossAxis, cross);

            itemOffset = _heightIndex.GetOffsetAfterMeasuredItem(index, itemOffset, previousEstimate);
            currentOffset = ApplySpacing(itemOffset, index + 1);
            endIndex = index;
            // Newly measured heights can move all the estimated rows before this window.
            if (checkViewportStart && previousEstimate != _heightIndex.EstimatedHeight &&
                GetSpacedOffset(startIndex) > _computedOffset)
            {
                break;
            }
            index++;
        }

        return endIndex;
    }

    private void ScheduleCacheRefill()
    {
        _lastCacheDeferral = Stopwatch.GetTimestamp();

        if (_cacheRefillTimer == null)
        {
            _cacheRefillTimer = new DispatcherTimer(s_cacheRefillDelay, DispatcherPriority.Background,
                OnCacheRefill, Dispatcher);
            Unloaded += (_, _) => _cacheRefillTimer?.Stop();
        }

        if (!_cacheRefillTimer.IsEnabled)
            _cacheRefillTimer.Start();
    }

    private void OnCacheRefill(object? sender, EventArgs e)
    {
        if (Stopwatch.GetElapsedTime(_lastCacheDeferral) < s_cacheRefillDelay)
            return;

        _cacheRefillTimer?.Stop();
        if (IsLoaded)
            InvalidateMeasure();
    }

    private UIElement? RealizeContainer(int index)
    {
        if (_realizedContainers.TryGetValue(index, out var existing))
        {
            return existing;
        }

        if (Generator == null)
        {
            return null;
        }

        var container = Generator.GetOrCreateContainerForIndex(index, out var isNewlyRealized);
        if (container is not UIElement child)
        {
            return null;
        }

        if (isNewlyRealized)
        {
            Generator.PrepareItemContainer(container);
        }

        _realizedContainers[index] = child;

        // SortedList.IndexOfKey gives us the sorted position directly — O(log n)
        var insertPosition = _realizedContainers.IndexOfKey(index);

        if (Children.IndexOf(child) < 0)
        {
            if (_measureInProgress && GetType() == typeof(VirtualizingStackPanel))
            {
                Children.InsertDuringMeasure(Math.Min(insertPosition, Children.Count), child);
            }
            else if (insertPosition >= Children.Count)
            {
                AddInternalChild(child);
            }
            else
            {
                InsertInternalChild(insertPosition, child);
            }
        }

        return child;
    }

    private bool TryHitRealizedContainer(int index, Point localPoint, out HitTestResult? hitResult)
    {
        hitResult = null;
        if (!_realizedContainers.TryGetValue(index, out var child) || child.Visibility != Visibility.Visible)
        {
            return false;
        }

        if (!child.VisualBounds.Contains(localPoint))
        {
            return false;
        }

        if (child is FrameworkElement frameworkElement &&
            CssTransform3D.TryMapParentPointToChildLocal(child, localPoint, out var childPoint))
        {
            // The candidate lookup uses panel coordinates; the public entry
            // point expects coordinates local to the realized container.
            hitResult = frameworkElement.HitTest(childPoint);
            return hitResult != null;
        }

        return false;
    }

    private static bool HasInputForRecycle(UIElement row, Window? window) =>
        row.IsMouseOver || row.IsKeyboardFocusWithin || window?.HasInputStateInSubtree(row) == true;

    private void RecycleOutsideWindow(RealizationWindow window, bool beforeRealization = false)
    {
        if (_realizedContainers.Count == 0 || _itemsChangedDuringMeasure)
        {
            return;
        }

        // Collect indices to recycle using a reusable buffer — zero allocations.
        // Keep-alive: a container marked IsContainerVirtualizable=false is never virtualized away,
        // even when it scrolls out of the realization window (it stays realized + arranged off-screen).
        // This is the prerequisite hook for anchored scrolling, focus retention, and DataGrid edit rows.
        _recycleBuffer.Clear();
        var host = beforeRealization ? GetWindowHostOrNull() as Window : null;
        for (int i = 0; i < _realizedContainers.Count; i++)
        {
            var index = _realizedContainers.Keys[i];
            if (window.Contains(index))
                continue;

            var child = _realizedContainers.Values[i];
            // Retire an input-owning row after realization. Its neighbors can
            // supply containers as soon as their indices leave the window.
            if (beforeRealization && HasInputForRecycle(child, host))
                continue;

            bool canCleanUp = _earlyCleanupDecisions?.TryGetValue(child, out var allowed) == true
                ? allowed && GetIsContainerVirtualizable(child)
                : CanCleanUpContainer(child);
            if (_itemsChangedDuringMeasure)
                return;
            if (canCleanUp)
                _recycleBuffer.Add(index);
            else if (beforeRealization)
                RecordEarlyCleanupDecision(child, allowed: false);
        }

        var isRecycling = VirtualizationMode == VirtualizationMode.Recycling;
        for (int i = 0; i < _recycleBuffer.Count; i++)
        {
            var index = _recycleBuffer[i];
            var child = _realizedContainers[index];

            // Cleanup handlers can transfer focus or capture after the first check.
            // Carry the handler's decision into the final cleanup pass.
            if (beforeRealization && HasInputForRecycle(child, host))
            {
                RecordEarlyCleanupDecision(child, allowed: true);
                continue;
            }

            // SortedList keeps children in order — the visual index matches the sorted position
            // before removal, so find it by position rather than scanning Children
            var visualIndex = Children.IndexOf(child);
            if (visualIndex >= 0)
            {
                if (isRecycling && child is FrameworkElement container &&
                    Generator?.ItemFromContainer(child) is { } item &&
                    !ReferenceEquals(item, child) && !ReferenceEquals(item, DependencyProperty.UnsetValue))
                {
                    container.PrepareForVirtualizationRecycle(this);
                }
                if (_measureInProgress && GetType() == typeof(VirtualizingStackPanel) && visualIndex < Children.Count)
                    Children.RemoveAtDuringMeasure(visualIndex);
                else
                    RemoveInternalChildRange(visualIndex, 1);
            }

            _realizedContainers.Remove(index);
            if (_itemsChangedDuringMeasure)
                return;

            if (Generator != null)
            {
                if (isRecycling)
                {
                    Generator.RecycleIndex(index);
                }
                else
                {
                    Generator.RemoveIndex(index);
                }
            }

            if (_itemsChangedDuringMeasure)
                return;
        }
    }

    private void RecordEarlyCleanupDecision(UIElement child, bool allowed) =>
        (_earlyCleanupDecisions ??= new(ReferenceEqualityComparer.Instance))[child] = allowed;

    private bool CanCleanUpContainer(UIElement child)
    {
        // The default implementation raises a direct event on the items owner.
        // Derived panels can override cleanup even with no routed subscribers.
        if (GetType() == typeof(VirtualizingStackPanel))
        {
            var owner = ItemsOwner ?? ItemsControl.GetItemsOwner(this);
            if (owner is null ||
                (!Jalium.UI.Diagnostics.RoutedEventDiagnostics.IsRecording &&
                 !CleanUpVirtualizedItemEvent.HasClassHandlers &&
                 !owner.HasRoutedEventHandler(CleanUpVirtualizedItemEvent)))
            {
                return GetIsContainerVirtualizable(child);
            }
        }

        var args = new CleanUpVirtualizedItemEventArgs(Generator?.ItemFromContainer(child)!, child)
        {
            Source = this
        };
        args.SetOriginalSource(this);
        OnCleanUpVirtualizedItem(args);
        return !args.Cancel && GetIsContainerVirtualizable(child);
    }

    private void ClearRealizedContainers(bool recycle)
    {
        if (_realizedContainers.Count == 0)
        {
            Children.Clear();
            return;
        }

        var isRecycling = recycle && VirtualizationMode == VirtualizationMode.Recycling;
        for (int i = _realizedContainers.Count - 1; i >= 0; i--)
        {
            var index = _realizedContainers.Keys[i];

            if (Generator != null)
            {
                if (isRecycling)
                {
                    Generator.RecycleIndex(index);
                }
                else
                {
                    Generator.RemoveIndex(index);
                }
            }
        }

        _realizedContainers.Clear();
        Children.Clear();
    }

    private void ScrollByLine(int direction)
    {
        if (ScrollUnit != ScrollUnit.Item)
        {
            SetOffset(_computedOffset + direction * GetAverageItemSize());
            return;
        }

        var current = GetIndexAtSpacedOffset(_computedOffset);
        var target = Math.Clamp(current + direction, 0, Math.Max(0, _heightIndex.Count - 1));
        SetOffset(GetSpacedOffset(target));
    }

    private void SetOffset(double offset)
    {
        if (double.IsNaN(offset))
        {
            return;
        }

        _bringIntoViewIndex = -1;

        // Floor negatives; preserve +Infinity (the scroll-to-end sentinel).
        var requested = offset < 0 ? 0 : offset;
        var coerced = CoerceOffset(requested);
        if (Jalium.UI.Diagnostics.ScrollDiagnostics.Enabled)
        {
            var liveMaximum = Math.Max(0, GetExtentForCoerce() - GetViewportAxisSize());
            Jalium.UI.Diagnostics.ScrollDiagnostics.RecordEvent(
                Name,
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this),
                "vsp-set-offset",
                $"raw={offset:R} requested={requested:R} coerced={coerced:R} " +
                $"oldRequested={_requestedOffset:R} oldComputed={_computedOffset:R} " +
                $"extent={GetExtentForCoerce():R} viewport={GetViewportAxisSize():R} max={liveMaximum:R}");
        }

        if (_requestedOffset == requested && Math.Abs(coerced - _computedOffset) <= 0.01)
        {
            return;
        }

        // Keep _requestedOffset sticky (may be +Infinity) so a later extent growth re-resolves it.
        _requestedOffset = requested;

        if (coerced != _computedOffset && IsLoaded &&
            GetType() == typeof(VirtualizingStackPanel) && ScrollOwner?.GetType() == typeof(ScrollViewer))
        {
            var now = Stopwatch.GetTimestamp();
            _isScrollBurst = _lastScrollOffsetChange != 0 &&
                Stopwatch.GetElapsedTime(_lastScrollOffsetChange, now) < s_cacheRefillDelay;
            _lastScrollOffsetChange = now;
        }

        // COMMIT synchronously so HorizontalOffset/VerticalOffset read back the coerced value in the
        // same call — this preserves Jalium's synchronous-pull ScrollViewer / smooth-scroll / inertia
        // / drag-coalesce contract (which all read the offset immediately after the setter).
        SetComputedOffset(coerced);

        // A pixel scroll within the existing realization window only moves the rows.
        // Keep visible geometry current while offscreen cache work waits for rendering.
        bool usesBuiltInScrollViewer = ScrollOwner?.GetType() == typeof(ScrollViewer);
        if (GetType() == typeof(VirtualizingStackPanel) && double.IsFinite(requested) && CanReuseRealizationWindow(coerced))
        {
            if (!TryTranslateRealizedRows(coerced))
            {
                // Layout rounding and pending row layout can require a real arrange.
                // Keep that scroll work batched within a continuing wheel gesture.
                if (usesBuiltInScrollViewer)
                    InvalidateArrangeFromScroll();
                else
                    InvalidateArrange();
            }
        }
        else if (GetType() == typeof(VirtualizingStackPanel) && usesBuiltInScrollViewer &&
            !_structureDirty && !_currentWindow.IsEmpty && double.IsFinite(requested) && ShouldVirtualize())
        {
            if (CanReuseRealizationWindow(coerced, visibleOnly: true) &&
                TryTranslateRealizedRows(coerced, refillCacheOnRender: true))
            {
                return;
            }

            // A continuing precise wheel gesture can use the arranged rows until
            // the next frame realizes the latest viewport.
            InvalidateMeasureFromScroll();
        }
        else
        {
            InvalidateMeasure();
        }
    }

    internal void RefillScrollCacheBeforeRender(Window window)
    {
        // A measure in the meantime can already have filled the cache.
        if (IsLoaded && IsMeasureValid && !_measureInProgress && !_structureDirty && !_currentWindow.IsEmpty &&
            ReferenceEquals(GetWindowHostOrNull(), window) && ShouldVirtualize() &&
            !CanReuseRealizationWindow(_computedOffset))
        {
            if (IsScrollBurstInProgress() && CanDeferScrollCache(_computedOffset + GetViewportAxisSize()) &&
                CanReuseRealizationWindow(_computedOffset, visibleOnly: true))
            {
                ScheduleCacheRefill();
            }
            else
            {
                InvalidateMeasureFromScroll();
            }
        }
    }

    private bool IsScrollBurstInProgress() =>
        _isScrollBurst && Stopwatch.GetElapsedTime(_lastScrollOffsetChange) < s_cacheRefillDelay;

    private bool CanDeferScrollCache(double viewportEndOffset) =>
        _requestedOffset == _computedOffset && viewportEndOffset < GetSpacedExtent() - 0.01;

    private bool TryTranslateRealizedRows(double offset, bool refillCacheOnRender = false)
    {
        if (!CanTranslateArrangedSlot || GetWindowHostOrNull() is not Window window || CssPositionedLayout.HasPositionedElementsInSubtree(this))
            return false;

        // Check every slot first so snapping or pending row layout keeps the whole
        // move on the normal layout path. Pure translations commit immediately so
        // the next pointer packet sees the new row positions.
        var rows = _realizedContainers.Values;
        for (int i = 0; i < rows.Count; i++)
        {
            if (!rows[i].CanTranslateArrangedSlot)
                return false;
        }

        bool viewportDamaged = TryInvalidateArrangedChildrenClip();
        bool vertical = Orientation == Orientation.Vertical;
        var offsetCursor = new ItemHeightIndex.OffsetCursor();
        for (int i = 0; i < rows.Count; i++)
        {
            double position = GetSpacedOffset(_realizedContainers.Keys[i], ref offsetCursor) - offset;
            rows[i].TranslateArrangedSlot(vertical ? new Point(0, position) : new Point(position, 0), viewportDamaged);
        }
        _arrangedOffset = offset;

        if (refillCacheOnRender)
            window.QueueScrollCacheRefill(_scrollCacheRefillTarget ??= new(this));
        InvalidateVisual();
        return true;
    }

    private bool CanReuseRealizationWindow(double offset, bool visibleOnly = false)
    {
        if (!IsMeasureValid || _measureInProgress || _structureDirty ||
            _currentWindow.IsEmpty || !ShouldVirtualize())
        {
            return false;
        }

        var viewport = GetViewportAxisSize();
        if (!IsUsableViewportAxis(viewport) || !AreClose(viewport, _measuredViewportAxis))
        {
            return false;
        }

        var (cacheBefore, cacheAfter) = GetCachePixels(viewport);
        if (visibleOnly)
        {
            return IsLoaded && (cacheBefore > 0 || cacheAfter > 0) &&
                Math.Abs(offset - _arrangedOffset) < viewport * 0.25 &&
                _currentWindow.Contains(GetIndexAtSpacedOffset(offset)) &&
                _currentWindow.Contains(GetIndexAtSpacedOffset(offset + viewport));
        }

        int startIndex = GetIndexAtSpacedOffset(Math.Max(0, offset - cacheBefore));
        int endIndex = GetIndexAtSpacedOffset(offset + viewport + cacheAfter);

        // Keep one extra row on either side so moving past a row doesn't force
        // a measure unless another row needs to be realized.
        return startIndex >= _currentWindow.StartIndex && startIndex - _currentWindow.StartIndex <= 1 &&
            endIndex <= _currentWindow.EndIndex && _currentWindow.EndIndex - endIndex <= 1;
    }

    private double CoerceOffset(double offset)
    {
        // Use the LIVE extent (not the _extent field, which UpdateExtent only refreshes at the END of
        // MeasureOverride). On the virtualized path that is GetSpacedExtent() (reflects count changes
        // immediately — e.g. tree Collapse All); on the non-virtualized path the height index is
        // empty, so clamp against the measured _extent instead.
        var maxOffset = Math.Max(0, GetExtentForCoerce() - GetViewportAxisSize());
        if (double.IsNaN(offset))
        {
            return 0;
        }

        // +Infinity is the scroll-to-end sentinel; Math.Clamp resolves it to maxOffset.
        return Math.Clamp(offset, 0, maxOffset);
    }

    private double GetExtentForCoerce() =>
        ShouldVirtualize() ? GetSpacedExtent() : GetAxisSize(_extent);

    /// <summary>
    /// Commits the desired size for a measure pass. First re-coerces <see cref="_computedOffset"/>
    /// against the final (post-realization) extent so an extent shift during this pass (count change,
    /// average-size convergence, or a +Infinity scroll-to-end resolving as more rows realize) is
    /// reflected; if that changes the committed offset without a setter call, the scroll owner is
    /// notified so its thumb / ScrollChanged stay in sync.
    /// </summary>
    private Size FinishMeasurePass(Size availableSize)
    {
        CommitComputedOffset(_requestedOffset);
        return CoerceDesiredSize(availableSize);
    }

    private void CommitComputedOffset(double requested)
    {
        var coerced = CoerceOffset(requested);
        if (SetComputedOffset(coerced))
        {
            ScrollOwner?.InvalidateScrollInfo();
        }
    }

    private void SetViewport(Size viewport)
    {
        Size oldViewport = _viewport;
        _viewport = viewport;
        if (!AreClose(oldViewport.Width, viewport.Width) ||
            !AreClose(oldViewport.Height, viewport.Height))
        {
            OnViewportSizeChanged(oldViewport, viewport);
        }
    }

    private bool SetComputedOffset(double offset)
    {
        double oldOffset = _computedOffset;
        _computedOffset = offset;
        if (AreClose(oldOffset, offset))
        {
            return false;
        }

        OnViewportOffsetChanged(
            GetViewportOffsetVector(oldOffset),
            GetViewportOffsetVector(offset));
        return true;
    }

    private Vector GetViewportOffsetVector(double axisOffset) =>
        Orientation == Orientation.Vertical
            ? new Vector(0, axisOffset)
            : new Vector(axisOffset, 0);

    private static bool AreClose(double left, double right) =>
        Math.Abs(left - right) <= 0.01;

    private bool ShouldRequestViewportRecovery(
        double arrangeViewportAxis)
    {
        if (!ShouldVirtualize() ||
            !IsUsableViewportAxis(arrangeViewportAxis))
        {
            return false;
        }

        if (AreClose(
                _viewportRecoveryArrangeAxis,
                arrangeViewportAxis))
        {
            return false;
        }

        if (IsUsableViewportAxis(_measuredViewportAxis) &&
            _measuredViewportAxis >= arrangeViewportAxis - 0.5)
        {
            // The current measure already covers this (possibly smaller)
            // viewport. Drop any stale latch so a later growth can request a
            // fresh recovery.
            _viewportRecoveryArrangeAxis = double.NaN;
            return false;
        }

        return true;
    }

    private static bool IsUsableViewportAxis(double value) =>
        value > 0 &&
        !double.IsNaN(value) &&
        !double.IsInfinity(value);

    private void UpdateExtent(int itemCount, Size availableSize)
    {
        var axisExtent = itemCount <= 0 ? 0 : GetSpacedExtent();
        var crossExtent = _maxCrossAxis;
        if (Orientation == Orientation.Vertical)
        {
            var width = double.IsInfinity(availableSize.Width) ? crossExtent : Math.Max(crossExtent, availableSize.Width);
            _extent = new Size(width, axisExtent);
        }
        else
        {
            var height = double.IsInfinity(availableSize.Height) ? crossExtent : Math.Max(crossExtent, availableSize.Height);
            _extent = new Size(axisExtent, height);
        }
    }

    private Size CoerceViewport(Size availableSize)
    {
        if (Orientation == Orientation.Vertical)
        {
            var width = CoerceFinite(availableSize.Width, _viewport.Width);
            var height = CoerceFinite(availableSize.Height, _viewport.Height);
            return new Size(width, height);
        }

        return new Size(
            CoerceFinite(availableSize.Width, _viewport.Width),
            CoerceFinite(availableSize.Height, _viewport.Height));
    }

    private static double CoerceFinite(double value, double fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return fallback > 0 ? fallback : 0;
        }

        return Math.Max(0, value);
    }

    private Size CoerceDesiredSize(Size availableSize)
    {
        var axis = Math.Min(GetAxisSize(_extent), GetAxisSize(_viewport));
        var cross = _maxCrossAxis;
        if (Orientation == Orientation.Vertical)
        {
            var width = double.IsInfinity(availableSize.Width) ? cross : Math.Min(cross, availableSize.Width);
            return new Size(width, axis);
        }

        var height = double.IsInfinity(availableSize.Height) ? cross : Math.Min(cross, availableSize.Height);
        return new Size(axis, height);
    }

    private double GetAverageItemSize()
    {
        var average = _heightIndex.EstimatedHeight;
        return average > 0 ? average : 24;
    }

    private double GetViewportAxisSize()
    {
        var viewportAxis = GetAxisSize(_viewport);
        return viewportAxis > 0 ? viewportAxis : 0;
    }

    private (double Before, double After) GetCachePixels(double viewport)
    {
        var owner = GetOwner();
        var cache = GetCacheLength(owner);
        var unit = GetCacheLengthUnit(owner);
        return (ToCachePixels(cache.CacheBeforeViewport, unit, viewport),
            ToCachePixels(cache.CacheAfterViewport, unit, viewport));
    }

    private double ToCachePixels(double cacheValue, VirtualizationCacheLengthUnit unit, double viewportAxisSize)
    {
        if (cacheValue <= 0)
        {
            return 0;
        }

        return unit switch
        {
            VirtualizationCacheLengthUnit.Pixel => cacheValue,
            VirtualizationCacheLengthUnit.Item => cacheValue * GetAverageItemSize(),
            VirtualizationCacheLengthUnit.Page => cacheValue * viewportAxisSize,
            _ => cacheValue
        };
    }

    private double GetAxisSize(Size size) => Orientation == Orientation.Vertical ? size.Height : size.Width;

    private double GetCrossAxisSize(Size size) => Orientation == Orientation.Vertical ? size.Width : size.Height;

    private Size MeasureNonVirtualized(Size availableSize)
    {
        var spacing = EffectiveSpacing;
        double axis = 0;
        double cross = 0;
        bool sawVisible = false;
        foreach (UIElement child in Children.EnumerateStruct())
        {
            child.Visibility = Visibility.Visible;
            child.Measure(availableSize);
            if (sawVisible) axis += spacing;
            axis += GetAxisSize(child.DesiredSize);
            cross = Math.Max(cross, GetCrossAxisSize(child.DesiredSize));
            sawVisible = true;
        }

        if (Orientation == Orientation.Vertical)
        {
            _extent = new Size(cross, axis);
            SetViewport(CoerceViewport(availableSize));
            SetComputedOffset(CoerceOffset(_requestedOffset));
            return new Size(cross, Math.Min(axis, availableSize.Height));
        }

        _extent = new Size(axis, cross);
        SetViewport(CoerceViewport(availableSize));
        SetComputedOffset(CoerceOffset(_requestedOffset));
        return new Size(Math.Min(axis, availableSize.Width), cross);
    }

    private Size ArrangeNonVirtualized(Size finalSize)
    {
        var spacing = EffectiveSpacing;
        var offset = -_computedOffset;
        bool sawVisible = false;
        foreach (UIElement child in Children.EnumerateStruct())
        {
            if (sawVisible) offset += spacing;
            var axisExtent = GetAxisSize(child.DesiredSize);
            if (Orientation == Orientation.Vertical)
            {
                child.Arrange(new Rect(0, offset, finalSize.Width, axisExtent));
            }
            else
            {
                child.Arrange(new Rect(offset, 0, axisExtent, finalSize.Height));
            }

            offset += axisExtent;
            sawVisible = true;
        }

        return finalSize;
    }

    #endregion

    #region Property Changed

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VirtualizingStackPanel panel)
        {
            panel.InvalidateMeasure();
        }
    }

    #endregion
}

// VirtualizationMode and ScrollUnit enums are defined in VirtualizingPanel.cs.
