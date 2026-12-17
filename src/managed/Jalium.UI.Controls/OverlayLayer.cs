using Jalium.UI.Controls.Primitives;

using Jalium.UI.Media;

namespace Jalium.UI.Controls;

/// <summary>
/// A special Canvas that lives at the top of Window's visual tree and hosts
/// popup overlay content. Elements in this layer render on top of all other
/// content and receive hit test priority.
/// </summary>
internal sealed class OverlayLayer : Canvas
{
    private readonly HashSet<PopupRoot> _popupRoots = [];
    private readonly HashSet<PopupRoot> _lightDismissRoots = [];
    private readonly HashSet<UIElement> _modalRoots = [];
    private long? _pendingTouchDismiss;

    /// <summary>
    /// Invoked before the first dynamic overlay visual is attached. Window uses
    /// this seam to leave its provisional empty Software renderer before popup,
    /// modal, drag, or developer content starts drawing.
    /// </summary>
    internal Action? RenderingDemanded { get; set; }

    public OverlayLayer()
    {
        // Overlay content should not be clipped — shadows can bleed beyond bounds
        ClipToBounds = false;
        IsHitTestVisible = true;
    }

    /// <summary>
    /// Returns true if any light-dismiss popups are currently open.
    /// </summary>
    public bool HasLightDismissPopups => _lightDismissRoots.Count > 0;

    /// <summary>
    /// Returns true if any popup roots are currently hosted in the overlay.
    /// </summary>
    public bool HasPopupRoots => _popupRoots.Count > 0;

    // The Android surface stays full-size behind the system bars and IME.
    // Keep popup coordinates window-relative but place the content in the
    // same usable area as its anchor, including when the IME disappears.
    internal Rect? AndroidPopupBounds { get; private set; }

    internal void UpdateAndroidPopupBounds(Rect bounds)
    {
        if (AndroidPopupBounds == bounds) return;
        AndroidPopupBounds = bounds;
        if (_popupRoots.Count == 0) return;

        // Window has arranged the anchors. Reposition in this pass, without
        // per-popup layout handlers. Re-measure can close or replace a root.
        foreach (var root in _popupRoots.ToArray())
            if (_popupRoots.Contains(root))
                root.OwnerPopup.UpdatePosition();
    }

    /// <summary>
    /// Returns true when any modal overlay content is currently open.
    /// </summary>
    public bool HasModalRoots => _modalRoots.Count > 0;

    /// <summary>
    /// Adds a PopupRoot to the overlay layer.
    /// </summary>
    public void AddPopupRoot(PopupRoot root)
    {
        RenderingDemanded?.Invoke();
        Children.Add(root);
        _popupRoots.Add(root);

        if (root.IsLightDismiss)
        {
            _lightDismissRoots.Add(root);
            OnLightDismissRootsChanged();
        }

        InvalidateMeasure();
        InvalidateVisual();
    }

    /// <summary>
    /// Removes a PopupRoot from the overlay layer.
    /// </summary>
    public void RemovePopupRoot(PopupRoot root)
    {
        _popupRoots.Remove(root);
        var wasLightDismiss = _lightDismissRoots.Remove(root);
        Children.Remove(root);
        if (wasLightDismiss) OnLightDismissRootsChanged();

        InvalidateMeasure();
        InvalidateVisual();
    }

    internal void RefreshPopupRootLightDismiss(PopupRoot root)
    {
        if (!_popupRoots.Contains(root)) return;
        if (root.IsLightDismiss ? _lightDismissRoots.Add(root) : _lightDismissRoots.Remove(root))
            OnLightDismissRootsChanged();
        InvalidateHitTestCache();
        InvalidateVisual();
    }

    private void OnLightDismissRootsChanged()
    {
        // An Up for an earlier popup must never dismiss a replacement.
        _pendingTouchDismiss = null;
        Platform.AndroidActivityBridge.RefreshBackNavigation();
    }

    internal bool TryDismissTopPopup()
    {
        if (!HasLightDismissPopups) return false;
        for (var i = Children.Count - 1; i >= 0; i--)
        {
            var child = Children[i];
            if (_modalRoots.Contains(child)) break;
            if (child is PopupRoot root && _lightDismissRoots.Contains(root) && root.OwnerPopup.IsOpen)
            {
                root.OwnerPopup.SetCurrentValue(Popup.IsOpenProperty, false);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Adds a modal root that blocks interaction with content behind it.
    /// </summary>
    public void AddModalRoot(UIElement root)
    {
        RenderingDemanded?.Invoke();
        if (_modalRoots.Add(root))
        {
            Children.Add(root);
            InvalidateMeasure();
            InvalidateArrange();
            InvalidateVisual();
        }
    }

    /// <summary>
    /// Removes a previously registered modal root.
    /// </summary>
    public void RemoveModalRoot(UIElement root)
    {
        if (_modalRoots.Remove(root))
        {
            Children.Remove(root);
            InvalidateMeasure();
            InvalidateArrange();
            InvalidateVisual();
        }
    }

    internal void AddOverlayChild(UIElement child)
    {
        ArgumentNullException.ThrowIfNull(child);
        RenderingDemanded?.Invoke();
        Children.Add(child);
    }

    /// <summary>
    /// Handles light dismiss logic. Called by Window on mouse down.
    /// Returns true if the click was consumed by light dismiss (i.e., clicked outside all popups).
    /// </summary>
    public bool TryHandleLightDismiss(Point windowPosition, long? deferForTouchPress = null)
    {
        if (_lightDismissRoots.Count == 0) return false;

        // A captured pointer belongs to an interaction that started inside popup content
        // (most commonly dragging a ScrollBar Thumb). Capture deliberately continues when
        // the pointer leaves the popup bounds, so an out-of-bounds sample is not a new
        // outside click and must not close the popup mid-gesture.
        if (_lightDismissRoots.Any(static root => root.HasPointerCaptureWithin))
            return false;

        // Check if click is inside any popup root
        foreach (var root in _lightDismissRoots)
        {
            if (GetPopupRootBounds(root).Contains(windowPosition))
                return false; // Click is inside a popup — don't dismiss
        }

        // Android sends Down before it knows whether the system will take
        // the stream for Back. Consume the outside press now, but leave the
        // popup in place until Up. Cancel can then hand off to system Back.
        if (deferForTouchPress.HasValue)
        {
            _pendingTouchDismiss = deferForTouchPress;
            return true;
        }

        return CloseLightDismissPopups() > 0;
    }

    internal void FinishTouchLightDismiss(long press, bool canceled)
    {
        if (_pendingTouchDismiss != press) return;
        _pendingTouchDismiss = null;
        if (!canceled && !_lightDismissRoots.Any(static root => root.HasPointerCaptureWithin))
            CloseLightDismissPopups();
    }

    /// <summary>
    /// 返回覆盖层里包含 <paramref name="windowPosition"/> 的弹窗根（任意弹窗，不限 light-dismiss）；
    /// 没有则为 <see langword="null"/>。后加入的画在上面，所以倒序找、取最上面那个。
    /// </summary>
    /// <remarks>
    /// 供输入分发器判断「这次按下是不是落在某个覆盖层弹窗里」：落在里面时，该弹窗的祖先外飞弹窗
    /// 不能按「点到外面」被 light dismiss，点击也要照常派发给弹窗内容。
    /// </remarks>
    internal PopupRoot? FindPopupRootAt(Point windowPosition)
    {
        if (_popupRoots.Count == 0) return null;

        for (int i = Children.Count - 1; i >= 0; i--)
        {
            if (Children[i] is PopupRoot root
                && _popupRoots.Contains(root)
                && GetPopupRootBounds(root).Contains(windowPosition))
            {
                return root;
            }
        }

        return null;
    }

    /// <summary>
    /// Popup root bounds in window space. Use Canvas.Left/Top + actual size for robust bounds
    /// calculation, falling back to VisualBounds if Canvas properties are not set.
    /// </summary>
    private static Rect GetPopupRootBounds(PopupRoot root)
    {
        var left = GetLeft(root);
        var top = GetTop(root);
        if (!double.IsNaN(left) && !double.IsNaN(top))
        {
            // Popup 打开时就把内容尺寸写进了 root.Width/Height；首个布局 pass 之前 ActualSize 与
            // DesiredSize 还都是 0，这时退回显式尺寸，别把弹窗当成空矩形。
            var w = root.ActualWidth > 0 ? root.ActualWidth
                : root.DesiredSize.Width > 0 ? root.DesiredSize.Width
                : ExplicitOrZero(root.Width);
            var h = root.ActualHeight > 0 ? root.ActualHeight
                : root.DesiredSize.Height > 0 ? root.DesiredSize.Height
                : ExplicitOrZero(root.Height);
            return new Rect(left, top, w, h);
        }

        return root.VisualBounds;
    }

    private static double ExplicitOrZero(double length)
        => double.IsNaN(length) || double.IsInfinity(length) || length < 0 ? 0 : length;

    internal int CloseLightDismissPopups(Func<bool>? isCurrent = null)
    {
        if (_lightDismissRoots.Count == 0)
        {
            return 0;
        }

        var popupsToClose = _lightDismissRoots
            .Select(root => (Root: root, Popup: root.OwnerPopup))
            .DistinctBy(item => item.Popup)
            .ToList();
        int closed = 0;
        foreach (var item in popupsToClose)
        {
            if (isCurrent?.Invoke() == false) break;
            if (!_lightDismissRoots.Contains(item.Root)) continue;
            item.Popup.IsOpen = false;
            closed++;
        }

        return closed;
    }

    /// <summary>
    /// Hit test override: returns null when no children exist at the point,
    /// allowing clicks to pass through to underlying content.
    /// </summary>
    protected override HitTestResult? HitTestCore(Point point)
    {
        if (Children.Count == 0) return null;

        // Delegate to base Canvas hit testing (checks children in reverse order)
        var result = base.HitTestCore(point);

        // If base returns this OverlayLayer itself (no child hit):
        // - when light-dismiss popups are open, block input passthrough so
        //   underlying controls cannot be interacted with behind the popup;
        // - otherwise keep passthrough behavior.
        if (result?.VisualHit == this)
        {
            if (HasLightDismissPopups || HasModalRoots)
            {
                return HitTestResult.GetReusable(this);
            }

            return null;
        }

        return result;
    }

    /// <summary>
    /// OverlayLayer does not consume layout space.
    /// </summary>
    protected override Size MeasureOverride(Size constraint)
    {
        // Popup roots position themselves absolutely and keep the Canvas contract of an
        // unbounded measure. A modal root is a different animal: it covers the whole host
        // viewport, so it is measured against this layer's own constraint — which Window
        // passes straight through from the live client size. Deriving the modal size from
        // the layout constraint is what keeps it exact across a maximize/restore; a modal
        // that copies Window.ActualWidth/ActualHeight instead reads the value from the
        // *previous* arrange pass and ends up one resize behind.
        foreach (UIElement child in Children.EnumerateStruct())
        {
            child.Measure(_modalRoots.Contains(child)
                ? constraint
                : new Size(double.PositiveInfinity, double.PositiveInfinity));
        }

        return default(Size);
    }

    /// <inheritdoc />
    protected override void ArrangeChild(FrameworkElement child, Size finalSize)
    {
        if (_modalRoots.Contains(child))
        {
            child.Arrange(new Rect(0, 0, finalSize.Width, finalSize.Height));
            return;
        }

        base.ArrangeChild(child, finalSize);
    }
}
