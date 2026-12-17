using System.Runtime.InteropServices;
using Jalium.UI.Input;
using Jalium.UI.Input.StylusPlugIns;
using Jalium.UI.Media;
using Jalium.UI.Threading;

namespace Jalium.UI.Controls;

/// <summary>
/// Unified input dispatcher that handles all input event processing for a Window.
/// Both the Win32 WndProc path and the cross-platform OnPlatformEvent path
/// translate their platform-specific data into normalized calls on this class,
/// ensuring identical behavior across all platforms.
/// </summary>
internal sealed partial class WindowInputDispatcher
{
    private readonly IInputDispatcherHost _host;
    private readonly MouseWheelGestureRouting _wheelGestureRouting = new();

    // ── Mouse state ──
    private UIElement? _lastMouseOverElement;
    private Point _lastCursorPosition;
    private bool _hasCursorPosition;
    // Keep the ancestor snapshot captured while the element was still attached.
    // Content replacement severs VisualParent before Window gets its callback, so
    // walking the old leaf at teardown time can no longer reach the Window-side
    // ancestors whose IsMouseOver state also has to be cleared.
    private List<UIElement> _mouseOverChain = [];
    private List<UIElement>? _spareMouseOverChain;
    private HashSet<UIElement>? _spareMouseLeaveElements;
    // Disabled elements keep IsMouseOver false, but still need paired physical
    // enter/leave notifications (for example ToolTipService.ShowOnDisabled).
    private readonly HashSet<UIElement> _mouseEnteredElements = [];
    private long _mouseOverGeneration;
    private readonly List<UIElement> _mousePressedChain = [];
    private MouseButton? _suppressMouseUpButton;
    private readonly Dictionary<MouseButton, long?> _suppressedMousePointerReleases = [];
    private long? _mousePointerPressEpoch;
    private long _mouseInputGeneration;
    private TitleBarButton? _hoveredTitleBarButton;
    private TitleBarButton? _pressedTitleBarButton;
    private bool _isClientMouseLeaveTracking;
    private nint _clientMouseLeaveTrackingHandle;
    private int _clientMouseLeaveTrackingGeneration;

    // ── Keyboard state ──
    private readonly List<UIElement> _keyboardPressedChain = [];
    private readonly KeyboardPressedState _ownKeyboardPressedState = new();
    private KeyboardPressedState KeyboardPressState => _host.NativeKeyboardPressedState ?? _ownKeyboardPressedState;
    private long _suppressEscapeUntilTick;
    private const int EscapeReactivateSuppressionMs = 250;

    // ── Pointer/Touch state ──
    internal const uint MousePointerId = 1;
    private readonly Dictionary<uint, UIElement?> _activePointerTargets = [];
    private readonly Dictionary<uint, PointerPoint> _lastPointerPoints = [];
    private readonly Dictionary<uint, StylusDevice> _activeStylusDevices = [];
    private readonly Dictionary<uint, PointerManipulationSession> _activeManipulationSessions = [];
    private readonly Dictionary<uint, UIElement> _lastTouchOverDirect = [];
    private readonly Dictionary<uint, List<UIElement>> _touchOverChains = [];
    private readonly Dictionary<uint, long> _pointerSessionTokens = [];
    private readonly Dictionary<uint, (long Token, UIElement Target)> _pendingStylusTargets = [];
    private readonly List<InertialManipulationRegistration> _inertialManipulations = [];
    private long _nextPointerSessionToken;
    private uint? _primaryTouchPointerId;
    private long? _touchMousePress;

    // ── Gesture (Tap/DoubleTap/Flick/TwoFingerTap) tracking ──
    // System-gesture (Tap/Drag/HoldEnter/HoldLeave) is already produced by
    // RaiseStylusExtendedEvents; this state extends recognition with:
    //   • Flick: emitted on Up when |velocity| at lift exceeds threshold.
    //   • DoubleTap: emitted on Down when two short taps land close in time + space.
    //   • TwoFingerTap: emitted on Up when a second touch lifts shortly after the first.
    private sealed class PointerGestureTracker
    {
        public long DownTimestampMs;
        public Point DownPosition;
        public Point LastPosition;
        public long LastSampleTimestampMs;
        public double LastSpeedDipsPerMs;
        public PointerDeviceType DeviceType;
    }
    private readonly Dictionary<uint, PointerGestureTracker> _gestureTrackers = [];
    private readonly Dictionary<PointerDeviceType, (long ticks, Point pos)> _lastTapByDevice = [];
    private long _firstTouchUpTicks;
    private Point _firstTouchUpPosition;

    private const double FlickVelocityThresholdDipsPerMs = 0.5;
    private const double DoubleTapDistanceThresholdDips = 16.0;
    private const long DoubleTapTimeoutMs = 500;
    private const long TwoFingerTapTimeoutMs = 300;
    private const double TwoFingerTapDistanceDips = 60.0;
    private const long ShortTapMaxDurationMs = 250;

    /// <summary>
    /// When true, mouse event handlers skip the mouse→pointer promotion step.
    /// Set by the cross-platform path when synthesizing mouse events from touch,
    /// because pointer events are already dispatched directly from the touch pipeline.
    /// </summary>
    internal bool SuppressMouseToPointerPromotion;

    public WindowInputDispatcher(IInputDispatcherHost host)
    {
        _host = host;
    }

    // ── Public state accessors ──

    internal UIElement? LastMouseOverElement => _lastMouseOverElement;
    internal TitleBarButton? HoveredTitleBarButton => _hoveredTitleBarButton;
    internal TitleBarButton? PressedTitleBarButton => _pressedTitleBarButton;
    internal TitleBarButton? PressedTitleBarButtonField { get => _pressedTitleBarButton; set => _pressedTitleBarButton = value; }
    internal MouseButton? SuppressMouseUpButton => _suppressMouseUpButton;
    internal Dictionary<uint, UIElement?> ActivePointerTargets => _activePointerTargets;
    internal Dictionary<uint, PointerPoint> LastPointerPoints => _lastPointerPoints;
    internal Dictionary<uint, StylusDevice> ActiveStylusDevices => _activeStylusDevices;

    // ══════════════════════════════════════════════════════════════
    //  Mouse Events
    // ══════════════════════════════════════════════════════════════

    /// <summary>Handles mouse move from both Win32 and cross-platform paths.</summary>
    public void HandleMouseMove(Point position, MouseButtonStates buttons, ModifierKeys modifiers, int timestamp)
    {
        long packet = OperatingSystem.IsMacOS() ? unchecked(++_mouseInputGeneration) : _mouseInputGeneration;
        Func<bool>? packetLifetime = OperatingSystem.IsMacOS() ? () => packet == _mouseInputGeneration : null;
        var physicalModifiers = modifiers;
        modifiers = MouseInputModifiers.ToLogical(modifiers);
        _lastCursorPosition = position;
        _hasCursorPosition = true;
        Mouse.UpdateState(position, UIElement.MouseDirectlyOverElement, buttons);

        // Allow subclass to intercept
        if (_host.OnPreviewWindowMouseMove(position))
            return;
        if (packetLifetime?.Invoke() == false) return;

        // A popup promoted to its own top-level window cannot hold the subtree mouse
        // capture that keeps content under an in-window popup inert, so the parent
        // keeps receiving its own WM_MOUSEMOVE and everything underneath would go on
        // lighting up while the menu is open. Reproduce the WPF end state explicitly:
        // no hover, no cursor change, no move events for the window's own content until
        // the popup is dismissed. Overlay-hosted popups already block pass-through in
        // OverlayLayer.HitTestCore, and an active capture still outranks all of this.
        // 例外：指针落在覆盖层的某个弹窗里（典型是从外飞弹窗里级联出来、又落回主窗口覆盖层的
        // 子弹窗）——它是弹窗链的一部分，不是「弹窗底下的窗口内容」，悬停照常。
        if (Mouse.Captured == null
            && HasBlockingExternalPopup()
            && _host.OverlayLayer.FindPopupRootAt(position) == null)
        {
            UpdateTitleBarButtonHover(null);
            ClearContentMouseOver(timestamp);
            Mouse.UpdateState(position, null, buttons);
            ApplyPopupBlockedCursor();
            return;
        }

        // Check for title bar button hover (for custom title bar)
        if (_host.IsTitleBarVisible())
        {
            var titleBarButton = _host.GetTitleBarButtonAtPoint(position);
            UpdateTitleBarButtonHover(titleBarButton);
            EnsureClientMouseLeaveTracking();
        }

        // A Thumb owns direct capture for the whole drag. Hit testing here used to force every
        // pending virtualized layout synchronously (EnsureLayoutValidForInput) before the move
        // could reach the Thumb, multiplying one layout per physical mouse sample. Preserve the
        // last hover target while captured and route directly; the first move after release
        // refreshes hover normally.
        var capturedThumb = Mouse.Captured as Primitives.Thumb;
        UIElement? hitElement = capturedThumb != null
            ? _lastMouseOverElement ?? UIElement.MouseDirectlyOverElement
            : _host.HitTestElement(position, "mouse-move");
        if (capturedThumb == null && hitElement == _host.OverlayLayer && _host.OverlayLayer.HasLightDismissPopups)
        {
            var topLevelMenuItem = HitTopLevelMenuItemBehindOverlay(position);
            if (topLevelMenuItem != null)
            {
                hitElement = topLevelMenuItem;
            }
        }
        // InputBlocked subtree (designer host etc.): redirect hit to the blocked ancestor itself,
        // so descendant controls never receive routed input events.
        if (capturedThumb == null)
        {
            hitElement = RedirectInputBlocked(hitElement);
        }
        Mouse.UpdateState(position, hitElement, buttons);
        var target = (UIElement?)capturedThumb ?? Mouse.GetMouseTarget(hitElement) ?? _host.Self;
        var commandInput = OperatingSystem.IsMacOS() ? _host.CaptureNativeMouseCommandInput(target, packetLifetime) : null;
        // Raw movement also covers disabled content and modal backdrops. Keep
        // its physical route without imposing command-eligibility checks.
        Func<bool>? inputLifetime = commandInput == null ? packetLifetime :
            () => commandInput.IsHostCurrent() && target.IsVisible && !Jalium.UI.Styling.CssDisplayProperties.IsExitInert(target);
        if (inputLifetime?.Invoke() == false) return;

        // Track mouse over state and raise MouseEnter/MouseLeave events
        if (capturedThumb == null)
            UpdateMouseOverState(hitElement, timestamp);
        if (inputLifetime?.Invoke() == false) return;

        // Raise tunnel event (PreviewMouseMove)
        MouseEventArgs tunnelArgs = new(
            UIElement.PreviewMouseMoveEvent, position,
            buttons.Left, buttons.Middle, buttons.Right,
            buttons.XButton1, buttons.XButton2, modifiers, timestamp) { PhysicalModifiers = physicalModifiers };
        InputRoute.Raise(target, tunnelArgs, inputLifetime);
        if (inputLifetime?.Invoke() == false) return;

        bool sourceHandled = tunnelArgs.Handled;
        bool sourceCanceled = tunnelArgs.Cancel;

        // Raise bubble event (MouseMove) if not handled
        if (!tunnelArgs.Handled)
        {
            MouseEventArgs bubbleArgs = new(
                UIElement.MouseMoveEvent, position,
                buttons.Left, buttons.Middle, buttons.Right,
                buttons.XButton1, buttons.XButton2, modifiers, timestamp) { PhysicalModifiers = physicalModifiers };
            InputRoute.Raise(target, bubbleArgs, inputLifetime);
            sourceHandled = sourceHandled || bubbleArgs.Handled;
            sourceCanceled = sourceCanceled || bubbleArgs.Cancel;
        }
        if (inputLifetime?.Invoke() == false) return;

        if (!SuppressMouseToPointerPromotion)
        {
            PointerPoint pointerPoint = CreateMousePointerPoint(
                position, buttons, modifiers, timestamp, PointerUpdateKind.Other);
            _activePointerTargets[MousePointerId] = target;
            _lastPointerPoints[MousePointerId] = pointerPoint;

            if (sourceCanceled)
                RaisePointerCancelPipeline(target, pointerPoint, modifiers, timestamp, inputLifetime);
            else if (!sourceHandled)
                RaisePointerMovePipeline(target, pointerPoint, modifiers, timestamp, inputLifetime: inputLifetime);
        }
        if (inputLifetime?.Invoke() == false) return;

        ApplyCursor(position, capturedThumb ?? hitElement);
    }

    /// <summary>Refreshes chrome feedback when compositor constraints change without pointer motion.</summary>
    internal void RefreshCursor()
    {
        if (!_hasCursorPosition) return;
        if (Mouse.Captured == null && HasBlockingExternalPopup() &&
            _host.OverlayLayer.FindPopupRootAt(_lastCursorPosition) == null)
        {
            ApplyPopupBlockedCursor();
            return;
        }
        ApplyCursor(_lastCursorPosition, Mouse.Captured as Primitives.Thumb ?? _lastMouseOverElement);
    }

    private void ApplyCursor(Point position, UIElement? hitElement)
    {
        // Update cursor based on hit element. A disabled element shows the
        // standard arrow — its Cursor (including any inherited cursor) must not
        // apply, mirroring how disabled controls drop hover/pressed visuals.
        if (Mouse.OverrideCursor is { } overrideCursor)
        {
            Mouse.SetCursor(overrideCursor);
            _host.SetPlatformCursor((int)overrideCursor.CursorType);
        }
        else
        {
            // 没有任何祖先设过 Cursor 时 ResolveEffectiveCursor 返回 null —— 这时必须**显式落回箭头**，
            // 不能什么都不做：什么都不做的话，上一个元素设过的光标会一直留在屏幕上（鼠标从一个
            // Cursor="Hand" 的按钮移到没设光标的空白区，光标仍是手型，直到碰到下一个设了光标的元素）。
            // WPF 的契约是「无人指定即箭头」，框架里另外两条路径（Window.ResolveCursor 的注释、
            // Mouse.UpdateCursor 的 `cursor ?? Cursors.Arrow`）也都是这么兜的，唯独这里漏了。
            var target2 = hitElement;
            var cursor = Mouse.Captured == null ? _host.GetWindowChromeCursor(position) : null;
            cursor ??= target2 is FrameworkElement fe && fe.IsEnabled
                ? FrameworkElement.ResolveEffectiveCursor(fe) ?? Jalium.UI.Input.Cursors.Arrow
                : Jalium.UI.Input.Cursors.Arrow;
            Mouse.SetCursor(cursor);
            _host.SetPlatformCursor((int)cursor.CursorType);
        }
    }

    /// <summary>
    /// True when a light-dismiss popup is hosted in its own top-level window. Such a
    /// popup cannot capture the parent window's pointer input, so the parent has to
    /// stop reacting to it on its own.
    /// </summary>
    private bool HasBlockingExternalPopup()
    {
        var popups = _host.BlockingExternalPopups;
        for (int i = 0; i < popups.Count; i++)
        {
            if (!popups[i].StaysOpen)
                return true;
        }

        return false;
    }

    /// <summary>Drops the window's hover chain without attributing it to a new element.</summary>
    private void ClearContentMouseOver(int timestamp)
    {
        UpdateMouseOverState(null, timestamp);
    }

    private void ApplyPopupBlockedCursor()
    {
        var cursor = Mouse.OverrideCursor ?? Jalium.UI.Input.Cursors.Arrow;
        Mouse.SetCursor(cursor);
        _host.SetPlatformCursor((int)cursor.CursorType);
    }

    /// <summary>Handles mouse button down.</summary>
    private bool HandleMouseDownCore(MouseButton button, Point position, MouseButtonStates buttons,
        ModifierKeys modifiers, int clickCount, int timestamp)
    {
        long packet = unchecked(++_mouseInputGeneration);
        long press = Mouse.PressEpoch;
        if (SuppressMouseToPointerPromotion && _primaryTouchPointerId != null)
            _touchMousePress = press;
        Func<bool>? packetLifetime = OperatingSystem.IsMacOS() ?
            () => packet == _mouseInputGeneration && press == Mouse.PressEpoch : null;
        var physicalModifiers = modifiers;
        modifiers = MouseInputModifiers.ToLogical(modifiers);
        Mouse.UpdateState(position, UIElement.MouseDirectlyOverElement, buttons);

        // Allow subclass to intercept
        if (_host.OnPreviewWindowMouseDown(button, position, clickCount))
            return false;
        if (packetLifetime?.Invoke() == false) return false;

        var topLevelMenuItemBehindOverlay = _host.OverlayLayer.HasLightDismissPopups
            ? HitTopLevelMenuItemBehindOverlay(position)
            : null;

        // 按下点落在覆盖层的哪个弹窗里（没有则 null）。下面两段 light dismiss 都要用它：
        // 落在弹窗里的按下不是「点到外面」，既不关它的祖先、也不吞掉点击。
        var hitOverlayRoot = _host.OverlayLayer.FindPopupRootAt(position) ?? _host.HostedPopupRoot;

        // A system Back swipe can cancel the primary touch after Down.
        bool deferTouchDismiss = OperatingSystem.IsAndroid() && button == MouseButton.Left &&
            SuppressMouseToPointerPromotion && _primaryTouchPointerId != null;
        bool dismissed = topLevelMenuItemBehindOverlay == null
            && _host.OverlayLayer.TryHandleLightDismiss(position, deferTouchDismiss ? press : null);

        // Light dismiss for external popup windows (rendered outside the parent window).
        // 与覆盖层那一段同一次按下里一起判：点在所有弹窗之外时两种宿主形态一起关（和非客户区按下、
        // 窗口失活走的 CloseAllLightDismissPopups 一致），不再是先关覆盖层、外飞的留到下一次点击。
        if (_host.MouseDismissPopups.Count > 0)
        {
            // 链感知：按下落在覆盖层的某个弹窗里时（典型是外飞菜单里级联出来、又落回主窗口覆盖层的
            // 子菜单/下拉），它的祖先外飞弹窗不算「被点到外面」——保持打开，点击照常派发给弹窗内容；
            // 只有与按下点无关的外飞弹窗才关。否则父菜单被关、点击被吞、子菜单却留着还能继续点。
            var popupsToClose = _host.MouseDismissPopups
                .Where(p => !p.StaysOpen
                            && !p.HasPointerCaptureWithin
                            && (hitOverlayRoot == null || !ReferenceEquals(p, hitOverlayRoot.OwnerPopup) &&
                                !p.IsAncestorOfPopupRoot(hitOverlayRoot)))
                .ToList();
            foreach (var popup in popupsToClose)
                popup.IsOpen = false;
            if (popupsToClose.Count > 0 && hitOverlayRoot == null)
                dismissed = true;
        }

        if (packetLifetime?.Invoke() == false) return false;
        if (dismissed)
        {
            _suppressMouseUpButton = button;
            return false;
        }

        // Handle title bar button press (for custom title bar)
        if (_host.IsTitleBarVisible() && button == MouseButton.Left)
        {
            var titleBarButton = _host.GetTitleBarButtonAtPoint(position);
            if (titleBarButton != null)
            {
                ClearMousePressedChain();
                _pressedTitleBarButton = titleBarButton;
                titleBarButton.SetIsPressed(true);
                return false;
            }
        }

        // If an element has captured the mouse, it receives all mouse events
        // Otherwise, find the target element via hit testing
        var hitElement = topLevelMenuItemBehindOverlay ?? _host.HitTestElement(position, "mouse-down");
        if (packetLifetime?.Invoke() == false) return false;
        hitElement = RedirectInputBlocked(hitElement);
        UpdateMouseOverState(hitElement, timestamp);
        if (packetLifetime?.Invoke() == false) return false;
        Mouse.UpdateState(position, hitElement, buttons);
        Mouse.RaiseOutsideCapturedElementEvent(
            true,
            hitElement,
            position,
            button,
            MouseButtonState.Pressed,
            clickCount,
            buttons,
            modifiers,
            timestamp,
            physicalModifiers);
        if (packetLifetime?.Invoke() == false) return false;
        var target = Mouse.GetMouseTarget(hitElement) ?? _host.Self;

        var commandInput = _host.CaptureNativeMouseCommandInput(target, packetLifetime);
        Func<bool>? pressLifetime = commandInput == null ? packetLifetime : commandInput.IsCurrent;
        if (button == MouseButton.Left)
        {
            ActivateMousePressedChain(target, pressLifetime);
            if (pressLifetime?.Invoke() == false) return false;

            // Activate the DockTabPanel that contains the click target
            UIElement? walk = target;
            while (walk != null)
            {
                if (walk is DockTabPanel dockPanel)
                {
                    DockManager.SetActivePanel(dockPanel);
                    break;
                }
                walk = walk.VisualParent as UIElement;
            }
        }

        var currentState = MouseButtonState.Pressed;

        if (pressLifetime?.Invoke() == false) return false;

        // Raise tunnel event (PreviewMouseDown)
        MouseButtonEventArgs tunnelArgs = new(
            UIElement.PreviewMouseDownEvent, position, button, currentState, clickCount,
            buttons.Left, buttons.Middle, buttons.Right,
            buttons.XButton1, buttons.XButton2, modifiers, timestamp) { PhysicalModifiers = physicalModifiers };
        MouseCommandInput.Raise(target, tunnelArgs, commandInput);

        bool sourceHandled = tunnelArgs.Handled;
        bool sourceCanceled = tunnelArgs.Cancel;

        // Raise bubble event (MouseDown) if not handled
        if (!tunnelArgs.Handled && commandInput?.IsCurrent() != false)
        {
            MouseButtonEventArgs bubbleArgs = new(
                UIElement.MouseDownEvent, position, button, currentState, clickCount,
                buttons.Left, buttons.Middle, buttons.Right,
                buttons.XButton1, buttons.XButton2, modifiers, timestamp) { PhysicalModifiers = physicalModifiers };
            MouseCommandInput.Raise(target, bubbleArgs, commandInput);
            sourceHandled = sourceHandled || bubbleArgs.Handled;
            sourceCanceled = sourceCanceled || bubbleArgs.Cancel;
        }

        if (pressLifetime?.Invoke() == false) return false;

        // A handled mouse press never started a pointer session. In particular,
        // a command may have detached or closed this target during dispatch.
        if (sourceHandled && !sourceCanceled)
        {
            SuppressMousePointerRelease(button);
            return true;
        }

        if (!SuppressMouseToPointerPromotion)
        {
            PointerPoint pointerPoint = CreateMousePointerPoint(
                position, buttons, modifiers, timestamp,
                MapMouseButtonToPointerUpdateKind(button, isPressed: true));
            _mousePointerPressEpoch = _mousePressEpoch;
            _activePointerTargets[MousePointerId] = target;
            _lastPointerPoints[MousePointerId] = pointerPoint;

            if (sourceCanceled)
            {
                SuppressMousePointerRelease(button, _mousePointerPressEpoch);
                RaisePointerCancelPipeline(target, pointerPoint, modifiers, timestamp, packetLifetime);
            }
            else if (!sourceHandled)
            {
                // Until PointerDown starts, a nested physical Up has no matching
                // pointer press. Only this packet can remove its suppression.
                _suppressedMousePointerReleases.Remove(button);
                RaisePointerDownPipeline(target, pointerPoint, modifiers, timestamp, inputLifetime: pressLifetime);
            }
        }
        return pressLifetime?.Invoke() != false;
    }

    /// <summary>Handles mouse button up.</summary>
    private bool HandleMouseUpCore(MouseButton button, Point position, MouseButtonStates buttons,
        ModifierKeys modifiers, int timestamp)
    {
        long packet = unchecked(++_mouseInputGeneration);
        long pressEpoch = Mouse.PressEpoch;
        Func<bool>? packetLifetime = OperatingSystem.IsMacOS() ?
            () => packet == _mouseInputGeneration && pressEpoch == Mouse.PressEpoch : null;
        var physicalModifiers = modifiers;
        modifiers = MouseInputModifiers.ToLogical(modifiers);
        bool suppressPointerRelease = _suppressedMousePointerReleases.Remove(button, out long? suppressedPointerPress);
        Mouse.UpdateState(position, UIElement.MouseDirectlyOverElement, buttons);

        if (_suppressMouseUpButton == button)
        {
            _suppressMouseUpButton = null;
            if (button == MouseButton.Left)
            {
                ClearMousePressedChain();
                if (OperatingSystem.IsAndroid() && SuppressMouseToPointerPromotion && _primaryTouchPointerId != null)
                    _host.OverlayLayer.FinishTouchLightDismiss(pressEpoch, canceled: false);
            }
            return false;
        }

        // Allow subclass to intercept
        if (_host.OnPreviewWindowMouseUp(button, position))
            return false;
        if (packetLifetime?.Invoke() == false) return false;

        // Handle title bar button release (for custom title bar)
        if (_host.IsTitleBarVisible() && button == MouseButton.Left && _pressedTitleBarButton != null)
        {
            var titleBarButton = _host.GetTitleBarButtonAtPoint(position);
            _pressedTitleBarButton.SetIsPressed(false);

            if (titleBarButton == _pressedTitleBarButton)
            {
                switch (_pressedTitleBarButton.Kind)
                {
                    case TitleBarButtonKind.Minimize:
                        _host.TitleBar?.RaiseMinimizeClicked();
                        break;
                    case TitleBarButtonKind.Maximize:
                    case TitleBarButtonKind.Restore:
                        _host.TitleBar?.RaiseMaximizeRestoreClicked();
                        break;
                    case TitleBarButtonKind.Close:
                        _host.TitleBar?.RaiseCloseClicked();
                        break;
                }
            }

            if (packetLifetime?.Invoke() == false) return false;
            _pressedTitleBarButton = null;
            ClearMousePressedChain();
            return false;
        }

        // Release must reach a captured Thumb without first forcing an outstanding layout. That
        // guarantees capture is dropped promptly even when the dragged viewport still has work
        // queued, so the next click cannot appear to be ignored.
        var capturedThumb = Mouse.Captured as Primitives.Thumb;
        var hitElement = capturedThumb != null
            ? _lastMouseOverElement ?? UIElement.MouseDirectlyOverElement
            : RedirectInputBlocked(_host.HitTestElement(position, "mouse-up"));
        if (packetLifetime?.Invoke() == false) return false;
        if (capturedThumb == null)
        {
            UpdateMouseOverState(hitElement, timestamp);
        }
        if (packetLifetime?.Invoke() == false) return false;
        Mouse.UpdateState(position, hitElement, buttons);
        if (capturedThumb == null)
        {
            Mouse.RaiseOutsideCapturedElementEvent(
                false,
                hitElement,
                position,
                button,
                MouseButtonState.Released,
                1,
                buttons,
                modifiers,
                timestamp,
                physicalModifiers);
        }
        var target = (UIElement?)capturedThumb ?? Mouse.GetMouseTarget(hitElement) ?? _host.Self;
        if (packetLifetime?.Invoke() == false) return false;
        var buttonInput = _host.CaptureNativeMouseCommandInput(target, packetLifetime);
        Func<bool>? inputLifetime = buttonInput == null ? packetLifetime : buttonInput.IsHostCurrent;

        var currentState = MouseButtonState.Released;

        MouseButtonEventArgs tunnelArgs = new(
            UIElement.PreviewMouseUpEvent, position, button, currentState, clickCount: 1,
            buttons.Left, buttons.Middle, buttons.Right,
            buttons.XButton1, buttons.XButton2, modifiers, timestamp) { PhysicalModifiers = physicalModifiers };
        InputRoute.Raise(target, tunnelArgs, inputLifetime);

        bool sourceHandled = tunnelArgs.Handled;
        bool sourceCanceled = tunnelArgs.Cancel;

        if (!tunnelArgs.Handled && inputLifetime?.Invoke() != false)
        {
            MouseButtonEventArgs bubbleArgs = new(
                UIElement.MouseUpEvent, position, button, currentState, clickCount: 1,
                buttons.Left, buttons.Middle, buttons.Right,
                buttons.XButton1, buttons.XButton2, modifiers, timestamp) { PhysicalModifiers = physicalModifiers };
            InputRoute.Raise(target, bubbleArgs, inputLifetime);
            sourceHandled = sourceHandled || bubbleArgs.Handled;
            sourceCanceled = sourceCanceled || bubbleArgs.Cancel;
        }

        if (inputLifetime?.Invoke() == false) return false;
        // A suppressed release may clear hover-only state (no press owner),
        // or the contact created by its canceled press. It cannot clear a
        // later press or a contact whose additional button was handled.
        if (suppressPointerRelease && _mousePointerPressEpoch == suppressedPointerPress)
            CleanupPointerSession(MousePointerId);
        if (!SuppressMouseToPointerPromotion && !suppressPointerRelease)
        {
            PointerPoint pointerPoint = CreateMousePointerPoint(
                position, buttons, modifiers, timestamp,
                MapMouseButtonToPointerUpdateKind(button, isPressed: false));
            _lastPointerPoints[MousePointerId] = pointerPoint;

            if (sourceCanceled)
                RaisePointerCancelPipeline(target, pointerPoint, modifiers, timestamp, inputLifetime);
            else if (!sourceHandled)
                RaisePointerUpPipeline(target, pointerPoint, modifiers, timestamp, inputLifetime: inputLifetime);

            if (inputLifetime?.Invoke() == false) return false;
            _activePointerTargets.Remove(MousePointerId);
            _mousePointerPressEpoch = null;
        }

        if (button == MouseButton.Left)
        {
            ClearMousePressedChain();

            // 不变式：左键抬起后若没有任何托管元素持有捕获，窗口就不该还扣着 Win32 捕获。
            // 托管捕获可能被 WM_CAPTURECHANGED 清成 null（那条路径按契约不碰原生捕获），
            // 此后 ReleaseMouseCapture 的 `_mouseCaptured == this` 判断也不再成立，
            // 原生捕获就成了没人认领的孤儿 —— 系统随即停发 WM_SETCURSOR、也不再做标题栏命中，
            // 用户看到的是「光标卡在上一个形状」和「窗口拖不动」。
            if (Mouse.Captured == null)
                _host.Self.ReleaseNativeCaptureIfOwned();
        }
        return true;
    }

    /// <summary>Handles mouse wheel.</summary>
    public void HandleMouseWheel(Point position, int delta, MouseButtonStates buttons,
        ModifierKeys modifiers, int timestamp)
        => HandleMouseWheel(position, 0, delta, false, buttons, modifiers, timestamp);

    /// <summary>Handles two-axis wheel input, retaining precise device deltas.</summary>
    public void HandleMouseWheel(Point position, double horizontalDelta, double verticalDelta,
        bool hasPreciseScrollingDeltas, MouseButtonStates buttons, ModifierKeys modifiers, int timestamp,
        MouseWheelPhase phase = MouseWheelPhase.None, MouseWheelPhase momentumPhase = MouseWheelPhase.None)
    {
        long packet = OperatingSystem.IsMacOS() ? unchecked(++_mouseInputGeneration) : _mouseInputGeneration;
        Func<bool>? packetLifetime = OperatingSystem.IsMacOS() ? () => packet == _mouseInputGeneration : null;
        var physicalModifiers = modifiers;
        modifiers = MouseInputModifiers.ToLogical(modifiers);
        int delta = MouseWheelEventArgs.ToLegacyDelta(verticalDelta);
        Mouse.UpdateState(position, UIElement.MouseDirectlyOverElement, buttons);

        // Allow subclass to intercept
        if (_host.OnPreviewWindowMouseWheel(delta, position))
            return;
        if (packetLifetime?.Invoke() == false) return;

        // Once a precise gesture owns its route, the hover hit can use the
        // arranged tree while thumb positions are pending.
        bool canDeferSlotLayout = hasPreciseScrollingDeltas &&
            _wheelGestureRouting.UsesEstablishedRoute(phase, momentumPhase);
        var hitElement = RedirectInputBlocked(_host.HitTestWheelElement(position, canDeferSlotLayout));
        if (packetLifetime?.Invoke() == false) return;
        Mouse.UpdateState(position, hitElement, buttons);
        var target = Mouse.GetMouseTarget(hitElement) ?? _host.Self;

        target = _wheelGestureRouting.ResolveTarget(target, _host.Self, phase, momentumPhase);
        if (target == null) return;
        if (packetLifetime?.Invoke() == false) return;
        var commandInput = _host.CaptureNativeMouseCommandInput(target, packetLifetime);

        // Raise tunnel event (PreviewMouseWheel)
        MouseWheelEventArgs tunnelArgs = new(
            UIElement.PreviewMouseWheelEvent, position, horizontalDelta, verticalDelta, hasPreciseScrollingDeltas,
            buttons.Left, buttons.Middle, buttons.Right,
            buttons.XButton1, buttons.XButton2, modifiers, timestamp, phase, momentumPhase) { PhysicalModifiers = physicalModifiers };
        MouseCommandInput.Raise(target, tunnelArgs, commandInput);
        if (packetLifetime?.Invoke() == false) return;

        bool sourceHandled = tunnelArgs.Handled;
        bool sourceCanceled = tunnelArgs.Cancel;

        if (!tunnelArgs.Handled && commandInput?.IsCurrent() != false)
        {
            MouseWheelEventArgs bubbleArgs = new(
                UIElement.MouseWheelEvent, position, horizontalDelta, verticalDelta, hasPreciseScrollingDeltas,
                buttons.Left, buttons.Middle, buttons.Right,
                buttons.XButton1, buttons.XButton2, modifiers, timestamp, phase, momentumPhase)
            {
                PhysicalModifiers = physicalModifiers,
                IsHorizontalDeltaHandled = tunnelArgs.IsHorizontalDeltaHandled,
                IsVerticalDeltaHandled = tunnelArgs.IsVerticalDeltaHandled
            };
            MouseCommandInput.Raise(target, bubbleArgs, commandInput);
            sourceHandled = sourceHandled || bubbleArgs.Handled;
            sourceCanceled = sourceCanceled || bubbleArgs.Cancel;
        }

        if (commandInput?.IsCurrent() == false) return;
        if (!SuppressMouseToPointerPromotion)
        {
            PointerPoint pointerPoint = CreateMousePointerPoint(
                position, buttons, modifiers, timestamp,
                PointerUpdateKind.Other, mouseWheelDelta: delta);
            _lastPointerPoints[MousePointerId] = pointerPoint;

            if (sourceCanceled)
                RaisePointerCancelPipeline(target, pointerPoint, modifiers, timestamp,
                    inputLifetime: commandInput == null ? packetLifetime : commandInput.IsCurrent);
            else if (!sourceHandled)
                RaisePointerWheelPipeline(target, pointerPoint, modifiers, timestamp,
                    inputLifetime: commandInput == null ? packetLifetime : commandInput.IsCurrent);
        }
    }

    /// <summary>Cancels mouse input when the platform device disappears.</summary>
    public void HandleMouseCancel()
    {
        if (OperatingSystem.IsAndroid())
            _host.OverlayLayer.FinishTouchLightDismiss(Mouse.PressEpoch, canceled: true);
        _wheelGestureRouting.Cancel();
        _suppressMouseUpButton = null;
        Mouse.UpdateState(Mouse.Position, null, default);
        HandleNativeCaptureChanged(nint.Zero, nint.Zero);
        HandleMouseLeave();
    }

    /// <summary>Handles mouse leaving the window.</summary>
    public void HandleMouseLeave()
    {
        _hasCursorPosition = false;
        ResetClientMouseLeaveTracking();
        Mouse.OnMouseLeaveWindow();

        if (_host.TitleBarStyle == WindowTitleBarStyle.Custom)
            ClearTitleBarInteractionState();

        ClearMousePressedChain();

        ClearContentMouseOver(Environment.TickCount);
    }

    // ══════════════════════════════════════════════════════════════
    //  Keyboard Events
    // ══════════════════════════════════════════════════════════════

    /// <summary>Handles key down. Returns true if handled.</summary>
    public bool HandleKeyDown(Key key, ModifierKeys modifiers, bool isRepeat, int timestamp)
        => HandleKeyDownCore(key, modifiers, isRepeat, timestamp, null);

    public bool HandlePlatformKeyDown(Key key, ModifierKeys modifiers, bool isRepeat, int timestamp,
        ModifierKeys physicalModifiers, Func<bool>? packetLifetime = null)
        => HandleKeyDownCore(key, modifiers, isRepeat, timestamp, physicalModifiers, packetLifetime);

    private bool HandleKeyDownCore(Key key, ModifierKeys modifiers, bool isRepeat, int timestamp,
        ModifierKeys? physicalModifiers, Func<bool>? packetLifetime = null)
    {
        bool nativeMac = OperatingSystem.IsMacOS() && physicalModifiers.HasValue;
        if (nativeMac) packetLifetime ??= _host.BeginNativeKeyboardInput();
        UIElement? nativeTarget = nativeMac ? _host.GetKeyboardEventTarget() : null;
        Func<bool>? inputLifetime = nativeMac ? CaptureKeyboardInputLifetime(nativeTarget!, false, packetLifetime) : null;
        var pressedState = KeyboardPressState;
        long pressedRevision = pressedState.Revision;
        if (inputLifetime?.Invoke() == false) return true;
        if (ShouldSuppressReactivatedEscape(key, isKeyDown: true))
            return true;

        // Allow subclass to intercept before any processing
        if (_host.OnPreviewWindowKeyDown(key, modifiers, isRepeat))
            return true;
        if (inputLifetime?.Invoke() == false) return true;

        // F3 toggles debug HUD — silently ignored unless the app opted in via
        // app.UseDebugHud(). Treat as unhandled so other handlers can claim F3.
        if (key == Key.F3 && !isRepeat && _host.CanToggleDebugHud)
        {
            _host.DebugHudEnabled = !_host.DebugHudEnabled;
            _host.DebugHudOverlayVisibility = _host.DebugHudEnabled ? Visibility.Visible : Visibility.Collapsed;
            _host.RequestFullInvalidation();
            _host.InvalidateWindow();
            return true;
        }

        // F12 opens DevTools
        if (key == Key.F12 && !isRepeat && _host.CanOpenDevTools)
        {
            _host.ToggleDevTools();
            return true;
        }

        // Ctrl+Shift+C activates element picker
        if (key == Key.C && !isRepeat && _host.CanOpenDevTools &&
            (modifiers & ModifierKeys.Control) != 0 && (modifiers & ModifierKeys.Shift) != 0)
        {
            _host.OpenDevTools();
            _host.ActivateDevToolsPicker();
            return true;
        }

        var target = _host.GetKeyboardEventTarget();
        if (!nativeMac && physicalModifiers.HasValue)
            inputLifetime = _host.CaptureNativeInputLifetime(target, textInput: false);
        if (inputLifetime?.Invoke() == false) return true;

        if (!isRepeat && (key == Key.Space || key == Key.Enter))
            pressedRevision = ActivateKeyboardPressedChainCore(target, pressedState, inputLifetime);

        // Raise tunnel event (PreviewKeyDown)
        KeyEventArgs tunnelArgs = new(UIElement.PreviewKeyDownEvent, key, modifiers, isDown: true, isRepeat, timestamp)
            { PhysicalModifiers = physicalModifiers };
        RaiseNativeInput(target, tunnelArgs, inputLifetime);
        if (inputLifetime?.Invoke() == false)
        { ClearKeyboardPressedChainIfCurrent(pressedState, pressedRevision); return true; }

        // Raise bubble event (KeyDown) if not handled
        if (!tunnelArgs.Handled)
        {
            KeyEventArgs bubbleArgs = new(UIElement.KeyDownEvent, key, modifiers, isDown: true, isRepeat, timestamp)
                { PhysicalModifiers = physicalModifiers };
            RaiseNativeInput(target, bubbleArgs, inputLifetime);
            if (inputLifetime?.Invoke() == false)
            { ClearKeyboardPressedChainIfCurrent(pressedState, pressedRevision); return true; }

            // Auto Tab/Shift+Tab focus navigation
            if (!bubbleArgs.Handled && key == Key.Tab)
            {
                var reverse = (modifiers & ModifierKeys.Shift) != 0;
                if (target is UIElement targetElement)
                {
                    KeyboardNavigation.MoveFocus(targetElement, reverse);
                    bubbleArgs.Handled = true;
                }
            }

            // Auto arrow-key focus navigation
            if (!bubbleArgs.Handled &&
                modifiers == ModifierKeys.None &&
                target is UIElement directionalTarget)
            {
                var direction = key switch
                {
                    Key.Left => FocusNavigationDirection.Left,
                    Key.Right => FocusNavigationDirection.Right,
                    Key.Up => FocusNavigationDirection.Up,
                    Key.Down => FocusNavigationDirection.Down,
                    _ => (FocusNavigationDirection?)null
                };

                if (direction.HasValue && KeyboardNavigation.MoveFocus(directionalTarget, direction.Value))
                    bubbleArgs.Handled = true;
            }

            // IsDefault (Enter) / IsCancel (Escape) button handling
            if (!bubbleArgs.Handled && !isRepeat)
            {
                if (key == Key.Enter)
                {
                    var defaultButton = _host.FindDefaultOrCancelButton(cancel: false);
                    if (defaultButton != null)
                    {
                        defaultButton.PerformClick();
                        bubbleArgs.Handled = true;
                    }
                }
                else if (key == Key.Escape)
                {
                    if (_host.TryDismissPopupOnEscape(target))
                    {
                        bubbleArgs.Handled = true;
                        return true;
                    }
                    var cancelButton = _host.FindDefaultOrCancelButton(cancel: true);
                    if (cancelButton != null)
                    {
                        cancelButton.PerformClick();
                        bubbleArgs.Handled = true;
                    }
                }
            }

            return bubbleArgs.Handled;
        }

        return true;
    }

    /// <summary>Handles key up. Returns true if handled.</summary>
    public bool HandleKeyUp(Key key, ModifierKeys modifiers, int timestamp)
        => HandleKeyUpCore(key, modifiers, timestamp, null);

    public bool HandlePlatformKeyUp(Key key, ModifierKeys modifiers, int timestamp,
        ModifierKeys physicalModifiers)
        => HandleKeyUpCore(key, modifiers, timestamp, physicalModifiers);

    private bool HandleKeyUpCore(Key key, ModifierKeys modifiers, int timestamp,
        ModifierKeys? physicalModifiers)
    {
        bool nativeMac = OperatingSystem.IsMacOS() && physicalModifiers.HasValue;
        var packetLifetime = nativeMac ? _host.BeginNativeKeyboardInput() : null;
        UIElement? nativeTarget = nativeMac ? _host.GetKeyboardEventTarget() : null;
        Func<bool>? inputLifetime = nativeMac ? CaptureKeyboardInputLifetime(nativeTarget!, false, packetLifetime) : null;
        var pressedState = KeyboardPressState;
        long pressedRevision = pressedState.Revision;
        if (ShouldSuppressReactivatedEscape(key, isKeyDown: false))
            return true;

        if (inputLifetime?.Invoke() == false)
        {
            if (key is Key.Space or Key.Enter) ClearKeyboardPressedChainIfCurrent(pressedState, pressedRevision);
            return true;
        }
        bool previewHandled = _host.OnPreviewWindowKeyUp(key, modifiers);
        if (previewHandled || inputLifetime?.Invoke() == false)
        {
            // A window hook may consume this release or pump newer input. Only
            // release the old chain; a newer Enter/Space press owns its revision.
            if (key is Key.Space or Key.Enter) ClearKeyboardPressedChainIfCurrent(pressedState, pressedRevision);
            return true;
        }

        var target = OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()
            ? _host.GetKeyboardEventTarget()
            : Keyboard.FocusedElement as UIElement ?? _host.Self;
        if (!nativeMac && physicalModifiers.HasValue)
            inputLifetime = _host.CaptureNativeInputLifetime(target, textInput: false);
        if (inputLifetime?.Invoke() == false)
        {
            if (key is Key.Space or Key.Enter) ClearKeyboardPressedChainIfCurrent(pressedState, pressedRevision);
            return true;
        }

        KeyEventArgs tunnelArgs = new(UIElement.PreviewKeyUpEvent, key, modifiers, isDown: false, isRepeat: false, timestamp)
            { PhysicalModifiers = physicalModifiers };
        RaiseNativeInput(target, tunnelArgs, inputLifetime);
        bool handled = tunnelArgs.Handled;

        if (!handled && inputLifetime?.Invoke() != false)
        {
            KeyEventArgs bubbleArgs = new(UIElement.KeyUpEvent, key, modifiers, isDown: false, isRepeat: false, timestamp)
                { PhysicalModifiers = physicalModifiers };
            RaiseNativeInput(target, bubbleArgs, inputLifetime);
            handled = bubbleArgs.Handled;
        }

        if (key == Key.Space || key == Key.Enter)
            ClearKeyboardPressedChainIfCurrent(pressedState, pressedRevision);

        return handled || inputLifetime?.Invoke() == false;
    }

    /// <summary>Handles character input (WM_CHAR or PlatformEvent.CharInput).</summary>
    public void HandleCharInput(string text, int timestamp)
    {
        var packetLifetime = OperatingSystem.IsMacOS() ? _host.BeginNativeKeyboardInput() : null;
        // Tab is already handled by KeyDown, either as focus navigation or as
        // editor indentation. Its subsequent WM_CHAR must not reach the newly
        // focused control or insert a second tab in an AcceptsTab editor.
        if (text == "\t")
            return;

        var target = _host.GetTextInputTarget();
        if (target == null)
            return;
        var inputLifetime = CaptureKeyboardInputLifetime(target, true, packetLifetime);
        if (inputLifetime?.Invoke() == false) return;

        TextCompositionEventArgs tunnelArgs = new(UIElement.PreviewTextInputEvent, text, timestamp);
        RaiseNativeInput(target, tunnelArgs, inputLifetime);

        if (!tunnelArgs.Handled && inputLifetime?.Invoke() != false)
        {
            TextCompositionEventArgs bubbleArgs = new(UIElement.TextInputEvent, text, timestamp);
            RaiseNativeInput(target, bubbleArgs, inputLifetime);
        }
    }

    private static void RaiseNativeInput(UIElement target, RoutedEventArgs args, Func<bool>? inputLifetime)
        => InputRoute.Raise(target, args, inputLifetime);

    private Func<bool>? CaptureKeyboardInputLifetime(UIElement target, bool textInput, Func<bool>? packetLifetime)
    {
        var hostLifetime = _host.CaptureNativeInputLifetime(target, textInput);
        return hostLifetime == null && packetLifetime == null ? null :
            () => packetLifetime?.Invoke() != false && hostLifetime?.Invoke() != false;
    }

    private bool ShouldSuppressReactivatedEscape(Key key, bool isKeyDown)
    {
        if (key != Key.Escape)
            return false;

        if (_suppressEscapeUntilTick == 0)
            return false;

        if (Environment.TickCount64 > _suppressEscapeUntilTick)
        {
            _suppressEscapeUntilTick = 0;
            return false;
        }

        if (!isKeyDown)
            _suppressEscapeUntilTick = 0;

        return true;
    }

    // ══════════════════════════════════════════════════════════════
    //  Window Lifecycle (affecting input state)
    // ══════════════════════════════════════════════════════════════

    /// <summary>
    /// WM_CAPTURECHANGED：<paramref name="newCaptureWindow"/> 是**即将拿到**捕获的那个窗口。
    ///
    /// <para>
    /// 它等于本窗口时说明捕获压根没易主 —— 同一个窗口内换捕获元素（按钮按下先 CaptureMouse，
    /// 祖先随后接管拖拽再 CaptureMouse）会再调一次 <c>SetCapture(自己)</c>，Win32 会**同步**回一条
    /// WM_CAPTURECHANGED。此时若照常清掉托管捕获，接管者刚拿到的捕获就在 <see cref="UIElement.CaptureMouse"/>
    /// 返回前被清成 null（调用方毫无察觉，返回值仍是 true），之后的鼠标事件不再路由给它 ——
    /// 表现就是「拖拽刚起步就断、元素不跟手」。
    /// </para>
    /// </summary>
    public void HandleNativeCaptureChanged(nint newCaptureWindow, nint selfWindow) =>
        HandleNativeCaptureChangedCore(newCaptureWindow, selfWindow, null);

    internal void HandleNativeCaptureChangedIfCurrent(nint newCaptureWindow, nint selfWindow, Func<bool> current) =>
        HandleNativeCaptureChangedCore(newCaptureWindow, selfWindow, current);

    private void HandleNativeCaptureChangedCore(nint newCaptureWindow, nint selfWindow, Func<bool>? current)
    {
        if (current?.Invoke() == false) return;
        if (newCaptureWindow != nint.Zero && newCaptureWindow == selfWindow)
            return;

        ResetClientMouseLeaveTracking();
        UIElement.OnNativeCaptureChanged();
        if (current?.Invoke() == false) return;
        ClearMousePressedChain();
    }

    /// <summary>Window was deactivated — reset transient input state.</summary>
    public void HandleWindowDeactivated(nint newForegroundWindow, bool clearKeyboardFocus)
    {
        unchecked { _mouseInputGeneration++; }
        CloseLightDismissPopupsOnDeactivate(newForegroundWindow);
        ResetTransientInputStateOnDeactivate();

        if (clearKeyboardFocus)
            Keyboard.ClearFocus();

        _host.UpdateInputMethodAssociation();
        _host.WakeRenderPipeline();
    }

    // Called only for native macOS activation, whose notifications can reenter
    // synchronously through focus, popup, capture and dependency-property handlers.
    internal Action PrepareMacOSWindowDeactivation()
    {
        long generation = unchecked(++_mouseInputGeneration);
        UIElement[] mousePressed = DetachPressedChain(_mousePressedChain);
        UIElement[] keyboardPressed = DetachPressedChain(_keyboardPressedChain);
        UIElement? capture = UIElement.MouseCapturedElement is { } captured &&
            (IsDescendantOf(captured, _host.Self) || captured.GetWindowHostOrNull() == null)
            ? captured : null;
        UIElement? wheelTarget = _wheelGestureRouting.DetachCancellationTarget();
        TitleBarButton? hovered = _hoveredTitleBarButton, pressed = _pressedTitleBarButton;
        _hoveredTitleBarButton = _pressedTitleBarButton = null;
        ResetClientMouseLeaveTracking();
        _suppressMouseUpButton = null;
        _suppressedMousePointerReleases.Clear();
        return () =>
        {
            Exception? notificationFailure = null;
            void RecordFailure(Exception error) => notificationFailure ??= error;
            void Notify(Action notification)
            {
                try { notification(); }
                catch (Exception error) { RecordFailure(error); }
            }
            // Finish the old scroll before capture/pressed/property callbacks
            // can start another gesture on this route. Nested input also ends
            // the cancellation's remaining routed handlers.
            if (wheelTarget != null)
                Notify(() => MouseWheelGestureRouting.RaiseCancellation(wheelTarget, () => generation == _mouseInputGeneration));
            if (capture != null && generation == _mouseInputGeneration &&
                ReferenceEquals(capture, UIElement.MouseCapturedElement)) Notify(() => capture.ReleaseMouseCapture());
            ClearDetachedPressedChain(mousePressed, _mousePressedChain, _keyboardPressedChain, RecordFailure);
            ClearDetachedPressedChain(keyboardPressed, _keyboardPressedChain, _mousePressedChain, RecordFailure);
            if (hovered != null && !ReferenceEquals(hovered, _hoveredTitleBarButton)) Notify(() => hovered.SetIsMouseOver(false));
            if (pressed != null && !ReferenceEquals(pressed, _pressedTitleBarButton) &&
                !_mousePressedChain.Contains(pressed) && !_keyboardPressedChain.Contains(pressed)) Notify(() => pressed.SetIsPressed(false));
            if (notificationFailure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(notificationFailure).Throw();
        };
    }

    internal void CompleteMacOSWindowDeactivation(Func<bool> isCurrent)
    {
        CloseLightDismissPopupsOnDeactivate(nint.Zero, isCurrent);
        if (isCurrent()) _host.Self.CloseMacOSPopupGroupOnDeactivate(isCurrent);
        if (isCurrent()) _host.WakeRenderPipeline();
    }

    /// <summary>WM_CANCELMODE — cancel all modal input state.</summary>
    public void HandleCancelMode()
    {
        HandleWindowDeactivated(nint.Zero, clearKeyboardFocus: false);
    }

    /// <summary>Window set focus — update IME association.</summary>
    public void HandleSetFocus()
    {
        _host.UpdateInputMethodAssociation();
        _host.WakeRenderPipeline();
    }

    /// <summary>Arms escape key suppression after window reactivation.</summary>
    public void ArmEscapeSuppressionIfNeeded()
    {
        _suppressEscapeUntilTick = _host.IsVirtualKeyDown(0x1B) // VK_ESCAPE
            ? Environment.TickCount64 + EscapeReactivateSuppressionMs
            : 0;
    }

    private void CloseLightDismissPopupsOnDeactivate(nint newForegroundWindow, Func<bool>? isCurrent = null)
    {
        if (_host.IsPopupWindow(newForegroundWindow))
            return;

        _ = _host.OverlayLayer.CloseLightDismissPopups(isCurrent);

        if (_host.ActiveExternalPopups.Count == 0)
            return;

        var popupsToClose = _host.ActiveExternalPopups
            .Where(p => !p.StaysOpen)
            .ToList();
        foreach (var popup in popupsToClose)
        {
            if (isCurrent?.Invoke() == false) break;
            popup.IsOpen = false;
        }
    }

    private void ResetTransientInputStateOnDeactivate()
    {
        _wheelGestureRouting.Cancel();
        ResetClientMouseLeaveTracking();
        UIElement.ForceReleaseMouseCapture();
        ClearPressedChains();
        _suppressMouseUpButton = null;
        _suppressedMousePointerReleases.Clear();

        if (_host.TitleBarStyle == WindowTitleBarStyle.Custom)
            ClearTitleBarInteractionState();
    }

    /// <summary>
    /// Ends input sessions that still reference <paramref name="root"/> after that
    /// subtree has left this window or stopped accepting pointer input. State is detached before routed notifications
    /// are raised so a handler may synchronously establish input on the replacement
    /// tree (including reusing the same pointer id) without the old cleanup erasing it.
    /// </summary>
    internal void HandleSubtreeDetached(UIElement root, bool preserveKeyboardPressedState = false, Func<bool>? isCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        Exception? notificationFailure = null;
        void Notify(Action action)
        {
            try { action(); }
            catch (Exception error) when (preserveKeyboardPressedState) { notificationFailure ??= error; }
        }
        Notify(() => _wheelGestureRouting.OnSubtreeDetached(root, _host.Self));
        if (isCurrent?.Invoke() == false)
        {
            if (notificationFailure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(notificationFailure).Throw();
            return;
        }

        int timestamp = Environment.TickCount;
        bool detachingWholeWindow = ReferenceEquals(root, _host.Self);

        // Snapshot hover while the dispatcher still has the ancestor chain captured
        // at hit-test time. VisualParent on the old content root is already null here.
        UIElement? detachedMouseOver = null;
        UIElement[] detachedMouseOverChain = [];
        if (_lastMouseOverElement is { } lastMouseOver && IsDescendantOf(lastMouseOver, root))
        {
            detachedMouseOver = lastMouseOver;
            detachedMouseOverChain = _mouseOverChain.Count == 0
                ? CaptureAncestorChain(lastMouseOver)
                : _mouseOverChain.ToArray();
            _lastMouseOverElement = null;
            _mouseOverChain.Clear();
            unchecked { _mouseOverGeneration++; }
        }
        else if (UIElement.MouseDirectlyOverElement is { } directlyOver
                 && IsDescendantOf(directlyOver, root))
        {
            detachedMouseOver = directlyOver;
            detachedMouseOverChain = CaptureAncestorChain(directlyOver);
        }

        UIElement[] detachedMousePressedChain = ChainIntersectsSubtree(_mousePressedChain, root)
            ? DetachPressedChain(_mousePressedChain)
            : [];
        UIElement[] detachedKeyboardPressedChain = !preserveKeyboardPressedState && ChainIntersectsSubtree(_keyboardPressedChain, root)
            ? DetachPressedChain(_keyboardPressedChain)
            : [];

        UIElement? detachedMouseCapture = UIElement.MouseCapturedElement is { } mouseCapture
            && IsDescendantOf(mouseCapture, root)
                ? mouseCapture
                : null;
        UIElement? detachedStylusCapture = UIElement.StylusCapturedElement is { } stylusCapture
            && IsDescendantOf(stylusCapture, root)
                ? stylusCapture
                : null;

        TitleBarButton? detachedHoveredTitleBarButton =
            _hoveredTitleBarButton is { } hoveredTitleBarButton
            && IsDescendantOf(hoveredTitleBarButton, root)
                ? hoveredTitleBarButton
                : null;
        TitleBarButton? detachedPressedTitleBarButton =
            _pressedTitleBarButton is { } pressedTitleBarButton
            && IsDescendantOf(pressedTitleBarButton, root)
                ? pressedTitleBarButton
                : null;
        if (detachedHoveredTitleBarButton != null)
            _hoveredTitleBarButton = null;
        if (detachedPressedTitleBarButton != null)
            _pressedTitleBarButton = null;

        HashSet<uint> detachedPointerIds = CollectDetachedPointerIds(root);
        List<DetachedPointerState> detachedPointers = new(detachedPointerIds.Count);
        HashSet<PointerManipulationSession> detachedManipulations = [];
        HashSet<PointerManipulationSession> detachedInertialManipulations = [];

        foreach (uint pointerId in detachedPointerIds)
        {
            _activePointerTargets.TryGetValue(pointerId, out UIElement? activeTarget);
            _lastPointerPoints.TryGetValue(pointerId, out PointerPoint? point);
            _lastTouchOverDirect.TryGetValue(pointerId, out UIElement? touchOver);
            _touchOverChains.TryGetValue(pointerId, out List<UIElement>? touchOverChain);
            _activeStylusDevices.TryGetValue(pointerId, out StylusDevice? stylusDevice);
            _activeManipulationSessions.TryGetValue(pointerId, out PointerManipulationSession? manipulation);
            TouchDevice? registeredTouchDevice = Touch.GetDevice(unchecked((int)pointerId));
            TouchDevice? touchDevice = registeredTouchDevice != null
                && (IsWithinSubtree(registeredTouchDevice.DirectlyOver, root)
                    || IsWithinSubtree(registeredTouchDevice.Captured, root)
                    || (registeredTouchDevice.DirectlyOver == null
                        && registeredTouchDevice.Captured == null
                        && (IsWithinSubtree(activeTarget, root) || IsWithinSubtree(touchOver, root))))
                    ? registeredTouchDevice
                    : FindTouchDevice(touchOver, pointerId);
            bool hasRegisteredTouchState = ReferenceEquals(registeredTouchDevice, touchDevice);

            UIElement? cancelTarget = IsWithinSubtree(activeTarget, root)
                ? activeTarget
                : IsWithinSubtree(point?.SourceElement, root)
                    ? point!.SourceElement
                    : hasRegisteredTouchState && IsWithinSubtree(touchOver, root)
                        ? touchOver
                        : hasRegisteredTouchState && IsWithinSubtree(touchDevice?.DirectlyOver, root)
                            ? (UIElement?)touchDevice!.DirectlyOver
                            : IsWithinSubtree(stylusDevice?.DirectlyOver, root)
                                ? (UIElement?)stylusDevice!.DirectlyOver
                                : null;

            if (manipulation != null && IsDescendantOf(manipulation.Target, root))
            {
                detachedManipulations.Add(manipulation);
                if (manipulation.InertiaProcessor?.IsRunning == true)
                    detachedInertialManipulations.Add(manipulation);
            }

            detachedPointers.Add(new DetachedPointerState(
                pointerId,
                cancelTarget,
                point,
                touchOverChain?.ToArray() ?? (touchOver != null ? CaptureAncestorChain(touchOver) : []),
                touchDevice,
                stylusDevice,
                IsWithinSubtree(stylusDevice?.DirectlyOver, root)
                    ? (UIElement?)stylusDevice!.DirectlyOver
                    : null));

            // Remove every id-owned slot before any LostCapture/Leave/Cancel callback.
            if (pointerId == MousePointerId) _mousePointerPressEpoch = null;
            _activePointerTargets.Remove(pointerId);
            _lastPointerPoints.Remove(pointerId);
            _lastTouchOverDirect.Remove(pointerId);
            _touchOverChains.Remove(pointerId);
            _activeStylusDevices.Remove(pointerId);
            _gestureTrackers.Remove(pointerId);
            _activeManipulationSessions.Remove(pointerId);
            InvalidatePointerSession(pointerId);
            _host.RealTimeStylus.CancelSession(pointerId);

            if (_primaryTouchPointerId == pointerId)
            {
                _primaryTouchPointerId = null;
                _pendingEditorPress = null;
            }
        }

        List<ManipulationInertiaProcessor> detachedInertiaProcessors = [];
        PruneInertialManipulations();
        for (int i = _inertialManipulations.Count - 1; i >= 0; i--)
        {
            InertialManipulationRegistration registration = _inertialManipulations[i];
            if (!IsDescendantOf(registration.Target, root))
            {
                continue;
            }

            _inertialManipulations.RemoveAt(i);
            registration.Detach();
            detachedManipulations.Add(registration.Session);
            detachedInertialManipulations.Add(registration.Session);
            detachedInertiaProcessors.Add(registration.Processor);
        }

        // Stop timers before user code runs. A detached target must not receive an
        // inertia tick while another cancellation callback is replacing the page.
        foreach (ManipulationInertiaProcessor processor in detachedInertiaProcessors)
            processor.Cancel();

        if (detachedMousePressedChain.Length > 0 || detachedMouseCapture != null || detachedMouseOver != null
            || detachedPointerIds.Contains(MousePointerId))
        {
            _suppressMouseUpButton = null;
        }

        if (detachingWholeWindow)
        {
            _suppressedMousePointerReleases.Clear();
            ResetClientMouseLeaveTracking();
            if (!preserveKeyboardPressedState) _suppressEscapeUntilTick = 0;
        }

        // Remove each old touch device from the global id registry before its
        // LostTouchCapture notification can re-enter and register a replacement
        // device with the same id. Later cleanup only uses the old device snapshot.
        foreach (DetachedPointerState state in detachedPointers)
        {
            TouchDevice? touchDevice = state.TouchDevice;
            if (touchDevice == null)
                continue;

            touchDevice.SetDirectlyOver(null);
            if (ReferenceEquals(Touch.GetDevice(unchecked((int)state.PointerId)), touchDevice))
            {
                Touch.UnregisterTouchPoint(unchecked((int)state.PointerId));
            }
            else if (IsWithinSubtree(touchDevice.Captured, root))
            {
                touchDevice.Capture(null);
            }
        }

        if (detachedMouseOver != null
            && UIElement.MouseDirectlyOverElement is { } currentDirectlyOver
            && IsDescendantOf(currentDirectlyOver, root))
        {
            Mouse.OnMouseLeaveWindow();
        }

        // From here on every old state slot has been relinquished. Routed handlers
        // are free to create replacement state; all remaining work is snapshot-only.
        if (detachedMouseCapture != null)
        {
            Notify(() => detachedMouseCapture.ReleaseMouseCapture());
            if (Mouse.Captured == null)
                Notify(() => _host.Self.ReleaseNativeCaptureIfOwned());
        }

        if (detachedStylusCapture != null)
            Notify(() => detachedStylusCapture.ReleaseStylusCapture());

        if (preserveKeyboardPressedState)
            Notify(() => ClearDetachedPressedChain(detachedMousePressedChain, _mousePressedChain, _keyboardPressedChain));
        else
            Notify(() => ClearDetachedPressedChain(detachedMousePressedChain, _mousePressedChain));
        Notify(() => ClearDetachedPressedChain(detachedKeyboardPressedChain, _keyboardPressedChain));

        if (detachedHoveredTitleBarButton != null
            && !ReferenceEquals(_hoveredTitleBarButton, detachedHoveredTitleBarButton))
        {
            Notify(() => detachedHoveredTitleBarButton.SetIsMouseOver(false));
        }
        if (detachedPressedTitleBarButton != null
            && !ReferenceEquals(_pressedTitleBarButton, detachedPressedTitleBarButton))
        {
            Notify(() => detachedPressedTitleBarButton.SetIsPressed(false));
        }

        if (detachedMouseOver != null)
            Notify(() => RaiseDetachedMouseLeaveChain(detachedMouseOverChain));

        foreach (DetachedPointerState state in detachedPointers)
        {
            TouchDevice? touchDevice = state.TouchDevice;
            if (touchDevice != null)
            {
                if (state.TouchOverChain.Length > 0)
                    Notify(() => RaiseDetachedTouchLeaveChain(state.TouchOverChain, touchDevice, timestamp));
            }

            StylusDevice? stylusDevice = state.StylusDevice;
            if (stylusDevice != null)
            {
                if (IsWithinSubtree(stylusDevice.DirectlyOver, root))
                {
                    stylusDevice.DirectlyOver = null;
                    if (ReferenceEquals(Tablet.CurrentStylusDevice, stylusDevice))
                        Notify(() => stylusDevice.Synchronize());
                }

                if (state.StylusOver != null)
                    Notify(() => RaiseStylusSimpleEvent(state.StylusOver, stylusDevice, timestamp, UIElement.StylusLeaveEvent));

                if (ReferenceEquals(Tablet.CurrentStylusDevice, stylusDevice))
                {
                    if (IsWithinSubtree(stylusDevice.Captured, root))
                        Notify(() => stylusDevice.Capture(null));

                    // A LostStylusCapture handler may have re-captured this device to
                    // the replacement tree. Preserve that new capture/current device.
                    if (ReferenceEquals(Tablet.CurrentStylusDevice, stylusDevice)
                        && stylusDevice.Captured == null
                        && stylusDevice.DirectlyOver == null)
                    {
                        Tablet.CurrentStylusDevice = null;
                    }
                }
            }
        }

        foreach (PointerManipulationSession session in detachedManipulations)
        {
            Notify(() => TerminateManipulationSession(
                session,
                isInertial: detachedInertialManipulations.Contains(session),
                timestamp));
        }

        foreach (DetachedPointerState state in detachedPointers)
        {
            if (state.CancelTarget == null)
                continue;

            PointerDeviceType deviceType = state.PointerId == MousePointerId
                ? PointerDeviceType.Mouse
                : state.TouchDevice != null || state.TouchOverChain.Length > 0
                    ? PointerDeviceType.Touch
                    : PointerDeviceType.Pen;
            PointerPoint point = state.Point
                ?? CreateCanceledPointerPoint(state.PointerId, deviceType, timestamp);
            Notify(() => RaisePointerCancelPipeline(state.CancelTarget, point, ModifierKeys.None, timestamp));
        }
        if (notificationFailure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(notificationFailure).Throw();
    }

    internal bool HasInputStateInSubtree(UIElement root)
    {
        if (IsWithinSubtree(_lastMouseOverElement, root) ||
            IsWithinSubtree(_hoveredTitleBarButton, root) ||
            IsWithinSubtree(_pressedTitleBarButton, root) ||
            IsWithinSubtree(UIElement.MouseCapturedElement, root) ||
            IsWithinSubtree(UIElement.StylusCapturedElement, root) ||
            root.AreAnyTouchesCapturedWithin ||
            _wheelGestureRouting.HasTargetInSubtree(root) ||
            ChainIntersectsSubtree(_mousePressedChain, root) ||
            ChainIntersectsSubtree(_keyboardPressedChain, root))
            return true;
        foreach (var target in _activePointerTargets.Values)
            if (IsWithinSubtree(target, root)) return true;
        foreach (var point in _lastPointerPoints.Values)
            if (IsWithinSubtree(point.SourceElement, root)) return true;
        foreach (var target in _lastTouchOverDirect.Values)
            if (IsWithinSubtree(target, root)) return true;
        foreach (var session in _activeManipulationSessions.Values)
            if (IsWithinSubtree(session.Target, root)) return true;
        foreach (var pending in _pendingStylusTargets.Values)
            if (IsWithinSubtree(pending.Target, root)) return true;
        foreach (var registration in _inertialManipulations)
            if (IsWithinSubtree(registration.Target, root)) return true;
        return false;
    }

    /// <summary>
    /// Arms client-area leave tracking once per native handle. TrackMouseEvent keeps
    /// the registration active until WM_MOUSELEAVE, so repeating it for every raw move
    /// is redundant. Failed registrations remain unarmed and are retried by the next
    /// move. The generation check protects against a re-entrant leave/deactivation
    /// delivered while the native registration call is in progress.
    /// </summary>
    private void EnsureClientMouseLeaveTracking()
    {
        var handle = _host.Handle;
        if (_isClientMouseLeaveTracking && _clientMouseLeaveTrackingHandle == handle)
            return;

        var generation = _clientMouseLeaveTrackingGeneration;
        var registered = _host.RequestTrackMouseLeave();

        if (generation != _clientMouseLeaveTrackingGeneration || _host.Handle != handle)
            return;

        _isClientMouseLeaveTracking = registered;
        _clientMouseLeaveTrackingHandle = registered ? handle : nint.Zero;
    }

    private void ResetClientMouseLeaveTracking()
    {
        _clientMouseLeaveTrackingGeneration++;
        _isClientMouseLeaveTracking = false;
        _clientMouseLeaveTrackingHandle = nint.Zero;
    }

    // ══════════════════════════════════════════════════════════════
    //  Title Bar Button State (NC messages delegate here)
    // ══════════════════════════════════════════════════════════════

    /// <summary>Updates title bar button hover state.</summary>
    public void UpdateTitleBarButtonHover(TitleBarButton? newHoveredButton)
    {
        if (_hoveredTitleBarButton == newHoveredButton)
            return;

        _hoveredTitleBarButton?.SetIsMouseOver(false);
        _hoveredTitleBarButton = newHoveredButton;
        _hoveredTitleBarButton?.SetIsMouseOver(true);
    }

    /// <summary>Clears all title bar interaction state.</summary>
    public void ClearTitleBarInteractionState()
    {
        UpdateTitleBarButtonHover(null);
        if (_pressedTitleBarButton != null)
        {
            _pressedTitleBarButton.SetIsPressed(false);
            _pressedTitleBarButton = null;
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  Mouse Enter/Leave Chain
    // ══════════════════════════════════════════════════════════════

    internal void UpdateMouseOverState(UIElement? newMouseOverElement, int timestamp)
    {
        // Style changes can rebuild a hovered button's template. The old hit leaf
        // then has no path back to the button, or the same Content is already in the
        // replacement template. Compare against the recorded ancestors in both cases;
        // walking the old leaf here loses the controls that still need MouseLeave.
        if (ReferenceEquals(newMouseOverElement, _lastMouseOverElement)
            && MatchesMouseOverChain(newMouseOverElement))
            return;

        var previousChain = _mouseOverChain;
        var nextChain = _spareMouseOverChain ?? new List<UIElement>();
        _spareMouseOverChain = null;
        CaptureAncestorChain(newMouseOverElement, nextChain);
        long generation = unchecked(++_mouseOverGeneration);

        // Publish ownership before property/routed callbacks. A handler may replace
        // the template or start another hover transition; the outer operation must
        // finish clearing its old snapshot without overwriting that newer state.
        _lastMouseOverElement = newMouseOverElement;
        _mouseOverChain = nextChain;
        try
        {
            UIElement.SetMouseDirectlyOverElement(newMouseOverElement);
            RaiseDetachedMouseLeaveChain(CollectionsMarshal.AsSpan(previousChain));

            for (int i = nextChain.Count - 1; i >= 0; i--)
            {
                if (generation != _mouseOverGeneration)
                    return;

                UIElement element = nextChain[i];
                if (!element.IsMouseOver)
                    element.SetIsMouseOver(true);
                if (generation != _mouseOverGeneration)
                    return;
                if (!_mouseEnteredElements.Add(element))
                    continue;

                MouseEventArgs args = new(UIElement.MouseEnterEvent) { Source = element };
                element.RaiseEvent(args);
            }
        }
        finally
        {
            // The detached chain stays private until the callbacks finish. A nested
            // transition can only publish or recycle its own detached chain.
            previousChain.Clear();
            _spareMouseOverChain ??= previousChain;
        }
    }

    // No allocations for repeated moves over an unchanged leaf/ancestor chain.
    private bool MatchesMouseOverChain(UIElement? element)
    {
        int index = 0;
        while (element != null)
        {
            if (index >= _mouseOverChain.Count || !ReferenceEquals(element, _mouseOverChain[index]))
                return false;
            index++;
            element = element.VisualParent as UIElement;
        }
        return index == _mouseOverChain.Count;
    }

    // ══════════════════════════════════════════════════════════════
    //  Pressed Chain Management
    // ══════════════════════════════════════════════════════════════

    internal void ActivateMousePressedChain(UIElement target, Func<bool>? inputLifetime = null)
    {
        ClearMousePressedChain();
        if (inputLifetime?.Invoke() == false) return;
        BuildAncestorChain(target, _mousePressedChain);
        if (inputLifetime is null) { ApplyPressedState(_mousePressedChain, true); return; }
        // A property observer may replace this whole chain with a newer press.
        foreach (UIElement element in _mousePressedChain.ToArray())
        {
            if (!inputLifetime()) return;
            element.SetIsPressed(true);
        }
    }

    internal void ClearMousePressedChain()
    {
        ClearPressedChain(_mousePressedChain);
    }

    internal void ActivateKeyboardPressedChain(UIElement target)
        => ActivateKeyboardPressedChainCore(target, KeyboardPressState, null);

    private long ActivateKeyboardPressedChainCore(UIElement target, KeyboardPressedState state, Func<bool>? inputLifetime)
    {
        long revision = unchecked(++state.Revision);
        var previous = state.CurrentChain == null ? Array.Empty<UIElement>() : DetachPressedChain(state.CurrentChain);
        state.CurrentChain = null;
        if (_keyboardPressedChain.Count != 0)
            previous = previous.Concat(DetachPressedChain(_keyboardPressedChain)).Distinct().ToArray();
        ClearDetachedPressedChain(previous, _keyboardPressedChain, _mousePressedChain);
        if (revision != state.Revision || inputLifetime?.Invoke() == false) return revision;
        BuildAncestorChain(target, _keyboardPressedChain);
        state.CurrentChain = _keyboardPressedChain;
        foreach (var element in _keyboardPressedChain.ToArray())
        {
            if (revision != state.Revision || inputLifetime?.Invoke() == false) break;
            element.SetIsPressed(true);
        }
        return revision;
    }

    private void ClearKeyboardPressedChainIfCurrent(KeyboardPressedState state, long revision)
    {
        if (ReferenceEquals(state, KeyboardPressState) && revision == state.Revision)
            ClearKeyboardPressedChain();
    }

    internal void ClearKeyboardPressedChain()
    {
        var state = KeyboardPressState;
        if (ReferenceEquals(state.CurrentChain, _keyboardPressedChain))
        {
            state.Revision++;
            state.CurrentChain = null;
        }
        var previous = DetachPressedChain(_keyboardPressedChain);
        ClearDetachedPressedChain(previous, _keyboardPressedChain, _mousePressedChain);
    }

    internal void ClearPressedChains()
    {
        ClearMousePressedChain();
        ClearKeyboardPressedChain();
    }

    private static void BuildAncestorChain(UIElement start, List<UIElement> chain)
        => CaptureAncestorChain(start, chain);

    private static void CaptureAncestorChain(UIElement? start, List<UIElement> chain)
    {
        chain.Clear();
        UIElement? current = start;
        while (current != null)
        {
            chain.Add(current);
            current = current.VisualParent as UIElement;
        }
    }

    private static UIElement[] CaptureAncestorChain(UIElement start)
    {
        List<UIElement> chain = [];
        CaptureAncestorChain(start, chain);
        return chain.ToArray();
    }

    private static void ApplyPressedState(List<UIElement> chain, bool isPressed)
    {
        for (int i = 0; i < chain.Count; i++)
            chain[i].SetIsPressed(isPressed);
    }

    private void ClearPressedChain(List<UIElement> chain)
    {
        if (chain.Count == 0)
            return;

        // Relinquish ownership before notifying dependency-property observers.
        // A callback may synchronously start a new press; entries adopted by that
        // new chain must stay pressed when the old snapshot finishes unwinding.
        UIElement[] previous = DetachPressedChain(chain);
        Exception? failure = null;
        ClearDetachedPressedChain(previous, chain, recordFailure: error => failure ??= error);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static UIElement[] DetachPressedChain(List<UIElement> chain)
    {
        UIElement[] previous = chain.ToArray();
        chain.Clear();
        return previous;
    }

    private void ClearDetachedPressedChain(
        UIElement[] previous,
        List<UIElement> currentChain,
        List<UIElement>? additionalChain = null, Action<Exception>? recordFailure = null)
    {
        foreach (UIElement element in previous)
        {
            if (!currentChain.Contains(element) && additionalChain?.Contains(element) != true &&
                KeyboardPressState.CurrentChain?.Contains(element) != true &&
                (!OperatingSystem.IsMacOS() || Window.GetMacOSPhysicalWindow(element)?.OwnsPressedState(element) != true))
            {
                try { element.SetIsPressed(false); }
                catch (Exception error) when (recordFailure is not null) { recordFailure(error); }
            }
        }
    }

    private static bool ChainIntersectsSubtree(List<UIElement> chain, UIElement root)
    {
        foreach (UIElement element in chain)
        {
            if (IsDescendantOf(element, root))
                return true;
        }

        return false;
    }

    // ══════════════════════════════════════════════════════════════
    //  InputBlocked subtree redirect
    // ══════════════════════════════════════════════════════════════
    //
    //  If hit test lands inside a subtree marked with InputManager.InputBlocked,
    //  rewrite the input target to that blocked element itself — descendant
    //  controls never receive routed input events. This is the framework-level
    //  hook designer / preview hosts use to make their content "look real but
    //  inert" without disabling individual controls.

    private static UIElement? RedirectInputBlocked(UIElement? hit)
    {
        if (hit == null) return null;
        var blocked = InputManager.FindInputBlockedAncestor(hit);
        return blocked ?? hit;
    }

    // ══════════════════════════════════════════════════════════════
    //  Menu Mode Hit Testing
    // ══════════════════════════════════════════════════════════════

    private MenuItem? HitTopLevelMenuItemBehindOverlay(Point windowPosition)
    {
        var hitElement = _host.HitIgnoringOverlay(windowPosition)?.VisualHit as UIElement;
        return FindTopLevelMenuItemAncestor(hitElement);
    }

    private static MenuItem? FindTopLevelMenuItemAncestor(UIElement? element)
    {
        var current = element;
        while (current != null)
        {
            if (current is MenuItem menuItem
                && menuItem.VisualParent is Panel panel
                && panel.VisualParent is Menu)
            {
                return menuItem;
            }
            current = current.VisualParent as UIElement;
        }
        return null;
    }

    // ══════════════════════════════════════════════════════════════
    //  Pointer Pipeline Methods
    // ══════════════════════════════════════════════════════════════

    internal void RaisePointerMovePipeline(UIElement target, PointerPoint point, ModifierKeys modifiers, int timestamp,
        StylusPointCollection? stylusPoints = null, Func<bool>? inputLifetime = null)
    {
        modifiers = MouseInputModifiers.ToLogical(modifiers);
        point.SourceElement = target;
        PointerMoveEventArgs previewArgs = new(point, modifiers, timestamp) { RoutedEvent = UIElement.PreviewPointerMoveEvent, StylusPoints = stylusPoints };
        InputRoute.Raise(target, previewArgs, inputLifetime);
        if (inputLifetime?.Invoke() == false) return;
        if (previewArgs.Cancel)
        {
            RaisePointerCancelPipeline(target, point, modifiers, timestamp, inputLifetime);
            return;
        }

        bool handled = previewArgs.Handled;
        if (!previewArgs.Handled)
        {
            PointerMoveEventArgs bubbleArgs = new(point, modifiers, timestamp) { RoutedEvent = UIElement.PointerMoveEvent, StylusPoints = stylusPoints };
            InputRoute.Raise(target, bubbleArgs, inputLifetime);
            if (inputLifetime?.Invoke() == false) return;
            handled = handled || bubbleArgs.Handled || bubbleArgs.Cancel;
            if (bubbleArgs.Cancel)
            {
                RaisePointerCancelPipeline(target, point, modifiers, timestamp, inputLifetime);
                return;
            }
        }

        if (!handled)
        {
            PointerMovedEventArgs legacyArgs = new(point, modifiers, timestamp) { RoutedEvent = UIElement.PointerMovedEvent, StylusPoints = stylusPoints };
            InputRoute.Raise(target, legacyArgs, inputLifetime);
            if (inputLifetime?.Invoke() == false) return;
            if (legacyArgs.Cancel)
                RaisePointerCancelPipeline(target, point, modifiers, timestamp, inputLifetime);
        }
    }

    internal void RaisePointerCancelPipeline(UIElement target, PointerPoint point, ModifierKeys modifiers, int timestamp,
        Func<bool>? inputLifetime = null)
    {
        modifiers = MouseInputModifiers.ToLogical(modifiers);
        point.SourceElement = target;
        PointerCancelEventArgs previewArgs = new(point, modifiers, timestamp) { RoutedEvent = UIElement.PreviewPointerCancelEvent };
        InputRoute.Raise(target, previewArgs, inputLifetime);
        if (!previewArgs.Handled && inputLifetime?.Invoke() != false)
        {
            PointerCancelEventArgs bubbleArgs = new(point, modifiers, timestamp) { RoutedEvent = UIElement.PointerCancelEvent };
            InputRoute.Raise(target, bubbleArgs, inputLifetime);
        }
    }

    internal void RaisePointerDownPipeline(UIElement target, PointerPoint point, ModifierKeys modifiers, int timestamp,
        StylusPointCollection? stylusPoints = null, Func<bool>? inputLifetime = null)
    {
        modifiers = MouseInputModifiers.ToLogical(modifiers);
        point.SourceElement = target;
        PointerDownEventArgs previewArgs = new(point, modifiers, timestamp) { RoutedEvent = UIElement.PreviewPointerDownEvent, StylusPoints = stylusPoints };
        InputRoute.Raise(target, previewArgs, inputLifetime);
        if (inputLifetime?.Invoke() == false) return;
        if (previewArgs.Cancel)
        {
            RaisePointerCancelPipeline(target, point, modifiers, timestamp, inputLifetime);
            return;
        }

        bool handled = previewArgs.Handled;
        if (!previewArgs.Handled)
        {
            PointerDownEventArgs bubbleArgs = new(point, modifiers, timestamp) { RoutedEvent = UIElement.PointerDownEvent, StylusPoints = stylusPoints };
            InputRoute.Raise(target, bubbleArgs, inputLifetime);
            if (inputLifetime?.Invoke() == false) return;
            handled = handled || bubbleArgs.Handled || bubbleArgs.Cancel;
            if (bubbleArgs.Cancel)
            {
                RaisePointerCancelPipeline(target, point, modifiers, timestamp, inputLifetime);
                return;
            }
        }

        if (!handled)
        {
            PointerPressedEventArgs legacyArgs = new(point, modifiers, timestamp) { RoutedEvent = UIElement.PointerPressedEvent, StylusPoints = stylusPoints };
            InputRoute.Raise(target, legacyArgs, inputLifetime);
            if (legacyArgs.Cancel)
                RaisePointerCancelPipeline(target, point, modifiers, timestamp, inputLifetime);
        }
    }

    internal void RaisePointerUpPipeline(UIElement target, PointerPoint point, ModifierKeys modifiers, int timestamp,
        StylusPointCollection? stylusPoints = null, Func<bool>? inputLifetime = null)
    {
        modifiers = MouseInputModifiers.ToLogical(modifiers);
        point.SourceElement = target;
        PointerUpEventArgs previewArgs = new(point, modifiers, timestamp) { RoutedEvent = UIElement.PreviewPointerUpEvent, StylusPoints = stylusPoints };
        InputRoute.Raise(target, previewArgs, inputLifetime);
        if (inputLifetime?.Invoke() == false) return;
        if (previewArgs.Cancel)
        {
            RaisePointerCancelPipeline(target, point, modifiers, timestamp, inputLifetime);
            return;
        }

        bool handled = previewArgs.Handled;
        if (!previewArgs.Handled)
        {
            PointerUpEventArgs bubbleArgs = new(point, modifiers, timestamp) { RoutedEvent = UIElement.PointerUpEvent, StylusPoints = stylusPoints };
            InputRoute.Raise(target, bubbleArgs, inputLifetime);
            if (inputLifetime?.Invoke() == false) return;
            handled = handled || bubbleArgs.Handled || bubbleArgs.Cancel;
            if (bubbleArgs.Cancel)
            {
                RaisePointerCancelPipeline(target, point, modifiers, timestamp, inputLifetime);
                return;
            }
        }

        if (!handled)
        {
            PointerReleasedEventArgs legacyArgs = new(point, modifiers, timestamp) { RoutedEvent = UIElement.PointerReleasedEvent, StylusPoints = stylusPoints };
            InputRoute.Raise(target, legacyArgs, inputLifetime);
            if (legacyArgs.Cancel)
                RaisePointerCancelPipeline(target, point, modifiers, timestamp, inputLifetime);
        }
    }

    internal static void RaisePointerWheelPipeline(UIElement target, PointerPoint point, ModifierKeys modifiers, int timestamp,
        Func<bool>? inputLifetime = null)
    {
        modifiers = MouseInputModifiers.ToLogical(modifiers);
        PointerWheelChangedEventArgs args = new(point, modifiers, timestamp) { RoutedEvent = PointerEvents.PointerWheelChangedEvent };
        InputRoute.Raise(target, args, inputLifetime);
    }

    // ══════════════════════════════════════════════════════════════
    //  Helper Methods
    // ══════════════════════════════════════════════════════════════

    internal static PointerPoint CreateMousePointerPoint(
        Point position, MouseButtonStates buttons, ModifierKeys modifiers,
        int timestamp, PointerUpdateKind updateKind, int mouseWheelDelta = 0)
    {
        PointerPointProperties properties = new()
        {
            IsLeftButtonPressed = buttons.Left == MouseButtonState.Pressed,
            IsMiddleButtonPressed = buttons.Middle == MouseButtonState.Pressed,
            IsRightButtonPressed = buttons.Right == MouseButtonState.Pressed,
            IsXButton1Pressed = buttons.XButton1 == MouseButtonState.Pressed,
            IsXButton2Pressed = buttons.XButton2 == MouseButtonState.Pressed,
            MouseWheelDelta = mouseWheelDelta,
            PointerUpdateKind = updateKind,
            IsPrimary = true
        };

        bool isInContact = properties.IsLeftButtonPressed ||
                           properties.IsMiddleButtonPressed ||
                           properties.IsRightButtonPressed ||
                           properties.IsXButton1Pressed ||
                           properties.IsXButton2Pressed;

        return new PointerPoint(
            MousePointerId,
            position,
            PointerDeviceType.Mouse,
            isInContact,
            properties,
            (ulong)timestamp,
            0);
    }

    internal static PointerUpdateKind MapMouseButtonToPointerUpdateKind(MouseButton button, bool isPressed)
    {
        return (button, isPressed) switch
        {
            (MouseButton.Left, true) => PointerUpdateKind.LeftButtonPressed,
            (MouseButton.Left, false) => PointerUpdateKind.LeftButtonReleased,
            (MouseButton.Right, true) => PointerUpdateKind.RightButtonPressed,
            (MouseButton.Right, false) => PointerUpdateKind.RightButtonReleased,
            (MouseButton.Middle, true) => PointerUpdateKind.MiddleButtonPressed,
            (MouseButton.Middle, false) => PointerUpdateKind.MiddleButtonReleased,
            (MouseButton.XButton1, true) => PointerUpdateKind.XButton1Pressed,
            (MouseButton.XButton1, false) => PointerUpdateKind.XButton1Released,
            (MouseButton.XButton2, true) => PointerUpdateKind.XButton2Pressed,
            (MouseButton.XButton2, false) => PointerUpdateKind.XButton2Released,
            _ => PointerUpdateKind.Other
        };
    }

    internal static bool IsDescendantOf(UIElement descendant, UIElement ancestor)
    {
        int depthGuard = 0;
        for (Visual? current = descendant; current != null && depthGuard++ < 4096; current = current.VisualParent)
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }
        return false;
    }

    private static bool IsWithinSubtree(IInputElement? candidate, UIElement root) =>
        candidate is UIElement element && IsDescendantOf(element, root);

    private static TouchDevice? FindTouchDevice(UIElement? directlyOver, uint pointerId)
    {
        if (directlyOver == null)
            return null;

        int deviceId = unchecked((int)pointerId);
        return directlyOver.TouchesDirectlyOver.FirstOrDefault(device => device.Id == deviceId)
            ?? directlyOver.TouchesOver.FirstOrDefault(device => device.Id == deviceId);
    }

    private HashSet<uint> CollectDetachedPointerIds(UIElement root)
    {
        HashSet<uint> result = [];

        foreach (var pair in _activePointerTargets)
        {
            if (IsWithinSubtree(pair.Value, root))
                result.Add(pair.Key);
        }

        foreach (var pair in _lastPointerPoints)
        {
            if (IsWithinSubtree(pair.Value.SourceElement, root))
                result.Add(pair.Key);
        }

        foreach (var pair in _lastTouchOverDirect)
        {
            if (IsDescendantOf(pair.Value, root))
                result.Add(pair.Key);
        }

        foreach (var pair in _activeStylusDevices)
        {
            if (IsWithinSubtree(pair.Value.DirectlyOver, root)
                || IsWithinSubtree(pair.Value.Captured, root))
            {
                result.Add(pair.Key);
            }
        }

        foreach (var pair in _activeManipulationSessions)
        {
            if (IsDescendantOf(pair.Value.Target, root))
                result.Add(pair.Key);
        }

        foreach (var pair in _pendingStylusTargets)
        {
            if (IsDescendantOf(pair.Value.Target, root))
                result.Add(pair.Key);
        }

        foreach (TouchDevice device in Touch.ActiveDevices)
        {
            if (IsWithinSubtree(device.DirectlyOver, root)
                || IsWithinSubtree(device.Captured, root))
            {
                result.Add(unchecked((uint)device.Id));
            }
        }

        return result;
    }

    private void RaiseDetachedMouseLeaveChain(ReadOnlySpan<UIElement> oldChain)
    {
        if (oldChain.IsEmpty)
            return;

        var raised = _spareMouseLeaveElements ?? new HashSet<UIElement>();
        _spareMouseLeaveElements = null;
        try
        {
            foreach (UIElement element in oldChain)
            {
                if (!raised.Add(element) || _mouseOverChain.Contains(element) || !_mouseEnteredElements.Contains(element))
                    continue;

                element.SetIsMouseOver(false);
                if (_mouseOverChain.Contains(element) || !_mouseEnteredElements.Remove(element))
                    continue;
                MouseEventArgs args = new(UIElement.MouseLeaveEvent) { Source = element };
                element.RaiseEvent(args);
            }
        }
        finally
        {
            raised.Clear();
            _spareMouseLeaveElements ??= raised;
        }
    }

    private static PointerPoint CreateCanceledPointerPoint(
        uint pointerId,
        PointerDeviceType deviceType,
        int timestamp)
    {
        return new PointerPoint(
            pointerId,
            new Point(0, 0),
            deviceType,
            false,
            new PointerPointProperties(),
            (ulong)timestamp);
    }

    private long GetPointerSessionToken(uint pointerId, bool startNewSession)
    {
        if (startNewSession || !_pointerSessionTokens.TryGetValue(pointerId, out long token))
        {
            token = unchecked(++_nextPointerSessionToken);
            if (token == 0)
                token = unchecked(++_nextPointerSessionToken);
            _pointerSessionTokens[pointerId] = token;
        }

        return token;
    }

    private bool IsPointerSessionCurrent(uint pointerId, long token) =>
        _pointerSessionTokens.TryGetValue(pointerId, out long current) && current == token;

    private void InvalidatePointerSession(uint pointerId)
    {
        _pointerSessionTokens.Remove(pointerId);
        _pendingStylusTargets.Remove(pointerId);
    }

    private void CompletePointerSession(uint pointerId, long token)
    {
        if (IsPointerSessionCurrent(pointerId, token))
        {
            _pointerSessionTokens.Remove(pointerId);
            if (_pendingStylusTargets.TryGetValue(pointerId, out var pending)
                && pending.Token == token)
            {
                _pendingStylusTargets.Remove(pointerId);
            }
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  Pointer/Touch/Stylus Input Pipeline
    // ══════════════════════════════════════════════════════════════

    /// <summary>
    /// Unified entry point for pointer input (touch, pen) from both Win32 and cross-platform paths.
    /// Routes through the full Touch → Stylus → Manipulation → Pointer pipeline.
    /// </summary>
    public void HandlePointerInput(PointerInputData pointerData, bool isDown, bool isUp, int timestamp)
    {
        // Mouse pointer type: route through existing mouse handlers
        if (pointerData.Kind == PointerInputKind.Mouse)
        {
            var buttons = MouseButtonStates.AllReleased;
            if (isDown)
            {
                buttons = buttons.WithButton(MouseButton.Left, MouseButtonState.Pressed);
                HandleMouseDown(MouseButton.Left, pointerData.Position, buttons, pointerData.Modifiers, clickCount: 1, timestamp);
            }
            else if (isUp)
            {
                HandleMouseUp(MouseButton.Left, pointerData.Position, buttons, pointerData.Modifiers, timestamp);
            }
            else
            {
                HandleMouseMove(pointerData.Position, buttons, pointerData.Modifiers, timestamp);
            }
            return;
        }

        bool isTouch = pointerData.Kind == PointerInputKind.Touch;

        // Track primary touch pointer for mouse synthesis
        if (isTouch && isDown && _primaryTouchPointerId == null)
        {
            _primaryTouchPointerId = pointerData.PointerId;
            _touchMousePress = null;
        }
        // Hit test and target resolution
        var captured = UIElement.MouseCapturedElement;
        var hitTarget = _host.HitTestElement(pointerData.Position, "pointer-route");
        // Touch-mode fallback: when the strict hit landed on the window itself
        // (i.e. nothing precise was hit), widen the hit-test region for touch
        // and pen contacts and retry. Mouse never gets the expanded hit area —
        // it has a pixel-accurate cursor.
        if (hitTarget == _host.Self
            && Jalium.UI.Hosting.TouchModeOptions.Current.Enabled
            && pointerData.Kind != PointerInputKind.Mouse)
        {
            hitTarget = HitTestWithTouchMargin(pointerData.Position) ?? hitTarget;
        }
        hitTarget = RedirectInputBlocked(hitTarget);
        var fallbackTarget = captured ?? hitTarget ?? _host.Self;
        var target = isDown
            ? fallbackTarget
            : (_activePointerTargets.TryGetValue(pointerData.PointerId, out var existingTarget)
                ? existingTarget ?? fallbackTarget : fallbackTarget);
        _activePointerTargets[pointerData.PointerId] = target;
        _lastPointerPoints[pointerData.PointerId] = pointerData.Point;

        // Dispatch source-level events (Touch or Stylus)
        bool sourceHandled = false;
        bool sourceCanceled = pointerData.IsCanceled;

        if (pointerData.Kind == PointerInputKind.Touch)
            DispatchTouchSourcePipeline(target, pointerData, isDown, isUp, timestamp, ref sourceHandled, ref sourceCanceled);
        else if (pointerData.Kind == PointerInputKind.Pen)
            DispatchStylusSourcePipeline(target, pointerData, isDown, isUp, timestamp, ref sourceHandled, ref sourceCanceled);
        if (sourceCanceled)
        {
            CancelManipulationSession(pointerData.PointerId, timestamp);
            RaisePointerCancelPipeline(target, pointerData.Point, pointerData.Modifiers, timestamp);
            CleanupPointerSession(pointerData.PointerId);
            FinishTouchPromotion(pointerData, cancelMouse: true);
            return;
        }

        // Manipulation pipeline
        DispatchManipulationPipeline(target, pointerData, isDown, isUp, sourceHandled, timestamp);

        // Pointer events — always raise so ancestors like ScrollViewer can run
        // their PointerDown/Move/Up panning gate even when a descendant Button
        // marked the TouchDown handled. Per-element Handled on the pointer
        // routed events still suppresses duplicate handlers naturally.
        if (isDown)
            RaisePointerDownPipeline(target, pointerData.Point, pointerData.Modifiers, timestamp, pointerData.StylusPoints);
        else if (isUp)
            RaisePointerUpPipeline(target, pointerData.Point, pointerData.Modifiers, timestamp, pointerData.StylusPoints);
        else
            RaisePointerMovePipeline(target, pointerData.Point, pointerData.Modifiers, timestamp, pointerData.StylusPoints);

        // Synthesize mouse events for the primary touch pointer
        bool willSynthesize = isTouch && _primaryTouchPointerId == pointerData.PointerId && !sourceHandled &&
            (_touchMousePress == null || _touchMousePress == Mouse.PressEpoch);
        if (OperatingSystem.IsAndroid() && isTouch)
        {
            if (_pendingEditorPress != null && (isDown || (sourceHandled && _primaryTouchPointerId == pointerData.PointerId)))
                _pendingEditorPress.Cancel();
            if (willSynthesize)
                willSynthesize = ShouldPromoteAndroidEditorTouch(pointerData, hitTarget, isDown, isUp, timestamp);
        }
        if (willSynthesize)
            SynthesizeMouseFromTouch(pointerData.Position, pointerData.Modifiers, isDown, isUp, timestamp);

        if (isUp)
        {
            CleanupPointerSession(pointerData.PointerId);
            FinishTouchPromotion(pointerData, cancelMouse: sourceHandled);
        }
    }

    private void FinishTouchPromotion(PointerInputData data, bool cancelMouse)
    {
        if (data.Kind != PointerInputKind.Touch || _primaryTouchPointerId != data.PointerId)
            return;

        _primaryTouchPointerId = null;
        _pendingEditorPress = null;
        long? press = _touchMousePress;
        _touchMousePress = null;
        if (press != Mouse.PressEpoch || (Mouse.Captured != null && !IsWithinSubtree(Mouse.Captured, _host.Self)))
            return;

        // A consumed TouchUp must release the promoted press without clicking.
        // Android fingers leave range on Up. No later hover packet will dismiss
        // the old control's hover state or its pending tooltip.
        if (cancelMouse)
            HandleMouseCancel();
        else if (!data.IsInRange)
            HandleMouseLeave();
    }

    /// <summary>Handles pointer wheel (touch/pen wheel events).</summary>
    public void HandlePointerWheel(PointerInputData pointerData, int timestamp)
    {
        if (pointerData.Kind == PointerInputKind.Mouse)
            return;

        var target = _activePointerTargets.TryGetValue(pointerData.PointerId, out var existingTarget)
            ? existingTarget ?? _host.Self
            : (RedirectInputBlocked(_host.HitTestElement(pointerData.Position, "pointer-wheel")) ?? _host.Self);

        if (pointerData.IsCanceled)
        {
            RaisePointerCancelPipeline(target, pointerData.Point, pointerData.Modifiers, timestamp);
            CleanupPointerSession(pointerData.PointerId);
            return;
        }

        RaisePointerWheelPipeline(target, pointerData.Point, pointerData.Modifiers, timestamp);
    }

    /// <summary>Handles pointer capture changed (Win32 WM_POINTERCAPTURECHANGED).</summary>
    public void HandlePointerCaptureChanged(uint pointerId, int timestamp)
    {
        if (_activePointerTargets.TryGetValue(pointerId, out var target) && target != null)
        {
            if (!_lastPointerPoints.TryGetValue(pointerId, out var point))
            {
                point = new PointerPoint(
                    pointerId, new Point(0, 0), PointerDeviceType.Touch, false,
                    new PointerPointProperties(), (ulong)timestamp);
            }

            CancelManipulationSession(pointerId, timestamp);
            RaisePointerCancelPipeline(target, point, ModifierKeys.None, timestamp);
        }

        CleanupPointerSession(pointerId);
    }

    /// <summary>Handles pointer cancel from cross-platform path.</summary>
    public void HandlePointerCancel(PointerInputData pointerData, int timestamp)
    {
        if (pointerData.Kind == PointerInputKind.Touch)
        {
            CancelTouchContact(pointerData, timestamp);
            return;
        }

        if (_activePointerTargets.TryGetValue(pointerData.PointerId, out var target) && target != null)
        {
            if (!_lastPointerPoints.TryGetValue(pointerData.PointerId, out var point))
                point = pointerData.Point;

            InvalidatePointerSession(pointerData.PointerId);
            _gestureTrackers.Remove(pointerData.PointerId);
            CancelManipulationSession(pointerData.PointerId, timestamp);
            RaisePointerCancelPipeline(target, point, pointerData.Modifiers, timestamp);
        }

        CleanupPointerSession(pointerData.PointerId);
    }

    private void CancelTouchContact(PointerInputData data, int timestamp)
    {
        uint id = data.PointerId;
        if (!_activePointerTargets.Remove(id, out var target))
            return;

        // Android may reuse an id immediately, including during LostTouchCapture.
        // Detach the old slots before notifying handlers. There is no later Up
        // to retire the gesture tracker or delayed stylus plug-in callbacks.
        _lastPointerPoints.Remove(id, out var point);
        _lastTouchOverDirect.Remove(id, out var over);
        _touchOverChains.Remove(id, out var chain);
        _activeStylusDevices.Remove(id);
        _activeManipulationSessions.Remove(id, out var manipulation);
        _gestureTrackers.Remove(id);
        InvalidatePointerSession(id);
        _host.RealTimeStylus.CancelSession(id);

        long? mousePress = null;
        if (_primaryTouchPointerId == id)
        {
            _primaryTouchPointerId = null;
            _pendingEditorPress = null;
            mousePress = _touchMousePress;
            _touchMousePress = null;
        }

        if (FindTouchDevice(over, id) is { } device)
        {
            device.SetDirectlyOver(null);
            int touchId = unchecked((int)id);
            if (ReferenceEquals(Touch.GetDevice(touchId), device))
                Touch.UnregisterTouchPoint(touchId);
            if (chain != null)
                RaiseDetachedTouchLeaveChain(chain.ToArray(), device, timestamp);
        }

        if (mousePress == Mouse.PressEpoch && _primaryTouchPointerId == null &&
            (Mouse.Captured == null || IsWithinSubtree(Mouse.Captured, _host.Self)))
            HandleMouseCancel();

        if (manipulation != null)
            CancelManipulationSessionByInstance(manipulation, raiseBoundary: true, timestamp);
        if (target != null && !_activePointerTargets.ContainsKey(id))
            RaisePointerCancelPipeline(target, point ?? data.Point, data.Modifiers, timestamp,
                () => !_activePointerTargets.ContainsKey(id));
    }

    // ── Touch Source Pipeline ──

    private void DispatchTouchSourcePipeline(
        UIElement target, PointerInputData pointerData,
        bool isDown, bool isUp, int timestamp,
        ref bool sourceHandled, ref bool sourceCanceled)
    {
        int touchId = (int)pointerData.PointerId;
        TouchAction action = sourceCanceled ? TouchAction.Cancel
            : (isDown ? TouchAction.Down : (isUp ? TouchAction.Up : TouchAction.Move));
        // The visual target captured for this contact, if any. Capture wins over hit-test.
        UIElement? captured = UIElement.GetTouchCapture(touchId);
        UIElement effectiveTarget = captured ?? target;

        // Acquire or create the TouchDevice keyed on this pointer.
        TouchDevice touchDevice = isDown
            ? Touch.RegisterTouchPoint(touchId, pointerData.Position, effectiveTarget)
            : Touch.GetDevice(touchId) ?? Touch.RegisterTouchPoint(touchId, pointerData.Position, effectiveTarget);

        touchDevice.RetargetTo(effectiveTarget);
        touchDevice.UpdatePosition(pointerData.Position);
        touchDevice.SetDirectlyOver(target); // raw hit, ignoring capture
        touchDevice.RecordFrame(pointerData.StylusPoints, pointerData.Point.Properties.ContactRect, action, timestamp);

        // ── TouchEnter / TouchLeave routing (Direct, walking ancestor chains) ──
        _lastTouchOverDirect.TryGetValue(pointerData.PointerId, out UIElement? previousOver);
        if (!ReferenceEquals(previousOver, target))
        {
            if (previousOver != null)
                RaiseTouchLeaveChain(previousOver, target, touchDevice, timestamp);
            if (target != null)
                RaiseTouchEnterChain(target, previousOver, touchDevice, timestamp);
            if (target == null)
            {
                _lastTouchOverDirect.Remove(pointerData.PointerId);
                _touchOverChains.Remove(pointerData.PointerId);
            }
            else
            {
                _lastTouchOverDirect[pointerData.PointerId] = target;
                CaptureTouchOverChain(pointerData.PointerId, target);
            }
        }

        // Touch → Stylus promotion (InkCanvas, RealTimeStylus).
        PromoteTouchToStylus(effectiveTarget, pointerData, isDown, isUp, timestamp);

        RoutedEvent previewEvent = isDown ? UIElement.PreviewTouchDownEvent
            : (isUp ? UIElement.PreviewTouchUpEvent : UIElement.PreviewTouchMoveEvent);
        RoutedEvent bubbleEvent = isDown ? UIElement.TouchDownEvent
            : (isUp ? UIElement.TouchUpEvent : UIElement.TouchMoveEvent);

        TouchEventArgs previewArgs = new(touchDevice, timestamp) { RoutedEvent = previewEvent };
        effectiveTarget.RaiseEvent(previewArgs);
        sourceHandled |= previewArgs.Handled;
        sourceCanceled |= previewArgs.Cancel;

        if (!previewArgs.Handled)
        {
            TouchEventArgs bubbleArgs = new(touchDevice, timestamp) { RoutedEvent = bubbleEvent };
            effectiveTarget.RaiseEvent(bubbleArgs);
            sourceHandled |= bubbleArgs.Handled;
            sourceCanceled |= bubbleArgs.Cancel;
        }

        if (isUp || sourceCanceled)
        {
            // Force-release any captured contact so handlers see LostTouchCapture
            // before the device is torn down.
            UIElement? captureOwner = UIElement.GetTouchCapture(touchId);
            captureOwner?.ReleaseTouchCapture(touchDevice);

            // Mirror the leave chain for any remaining over-elements.
            if (_lastTouchOverDirect.TryGetValue(pointerData.PointerId, out var residual))
            {
                RaiseTouchLeaveChain(residual, null, touchDevice, timestamp);
                _lastTouchOverDirect.Remove(pointerData.PointerId);
                _touchOverChains.Remove(pointerData.PointerId);
            }

            touchDevice.DeactivateForManager();
            Touch.UnregisterTouchPoint(touchId);
            _activeStylusDevices.Remove(pointerData.PointerId);
        }
    }

    private static void RaiseTouchLeaveChain(UIElement oldElement, UIElement? newElement, TouchDevice device, int timestamp)
    {
        HashSet<UIElement> newAncestors = [];
        Visual? current = newElement;
        while (current != null)
        {
            if (current is UIElement uiElement)
                _ = newAncestors.Add(uiElement);
            current = current.VisualParent;
        }

        bool isDirect = true;
        current = oldElement;
        while (current != null)
        {
            if (current is UIElement uiElement)
            {
                if (newAncestors.Contains(uiElement))
                    break;
                uiElement.RemoveOverTouchInternal(device);
                if (isDirect)
                {
                    uiElement.RemoveDirectlyOverTouchInternal(device);
                    isDirect = false;
                }
                TouchEventArgs args = new(device, timestamp) { RoutedEvent = UIElement.TouchLeaveEvent, Source = uiElement };
                uiElement.RaiseEvent(args);
            }
            current = current.VisualParent;
        }
    }

    private static void RaiseTouchEnterChain(UIElement newElement, UIElement? oldElement, TouchDevice device, int timestamp)
    {
        HashSet<UIElement> oldAncestors = [];
        Visual? current = oldElement;
        while (current != null)
        {
            if (current is UIElement uiElement)
                _ = oldAncestors.Add(uiElement);
            current = current.VisualParent;
        }

        List<UIElement> enterElements = [];
        current = newElement;
        while (current != null)
        {
            if (current is UIElement uiElement)
            {
                if (oldAncestors.Contains(uiElement))
                    break;
                enterElements.Add(uiElement);
            }
            current = current.VisualParent;
        }

        // Walk root → leaf so parent enter fires before child enter (matching MouseEnter semantics).
        for (int i = enterElements.Count - 1; i >= 0; i--)
        {
            UIElement uiElement = enterElements[i];
            uiElement.AddOverTouchInternal(device);
            if (i == 0)
                uiElement.AddDirectlyOverTouchInternal(device);
            TouchEventArgs args = new(device, timestamp) { RoutedEvent = UIElement.TouchEnterEvent, Source = uiElement };
            uiElement.RaiseEvent(args);
        }
    }

    private void PromoteTouchToStylus(
        UIElement target, PointerInputData pointerData,
        bool isDown, bool isUp, int timestamp)
    {
        if (!_activeStylusDevices.TryGetValue(pointerData.PointerId, out var stylusDevice))
        {
            stylusDevice = StylusDevice.ForTouch(pointerData.PointerId);
            _activeStylusDevices[pointerData.PointerId] = stylusDevice;
        }

        stylusDevice.UpdateState(
            pointerData.Position, pointerData.StylusPoints,
            inAir: !pointerData.Point.IsInContact,
            inverted: false, inRange: pointerData.IsInRange,
            barrelPressed: false, eraserPressed: false,
            directlyOver: target);

        StylusInputAction inputAction = ResolveStylusInputAction(isDown, isUp, pointerData.Point.IsInContact);

        // Gesture tracking + DoubleTap detection on the UI thread (synchronous):
        // these need to observe the live packet timing before the RTS thread
        // potentially mutates / delays anything. Touch handlers see the same
        // sequence they always have; only the Stylus* routed events are
        // marshalled to fire after the RTS-thread plug-ins complete.
        if (isDown)
        {
            TrackGestureDown(pointerData, timestamp);
            TryEmitDoubleTap(target, stylusDevice, pointerData, timestamp);
        }
        else if (!isUp)
        {
            TrackGestureMove(pointerData, timestamp);
        }

        // Snapshot locals so the continuation does not depend on dispatcher
        // mutation that may have happened between enqueueing and the UI
        // dispatcher picking up the callback.
        var deviceCopy = stylusDevice;
        var targetCopy = target;
        var pointerDataCopy = pointerData;
        bool isDownCopy = isDown, isUpCopy = isUp;
        int timestampCopy = timestamp;
        long sessionToken = GetPointerSessionToken(pointerData.PointerId, isDown);
        _pendingStylusTargets[pointerData.PointerId] = (sessionToken, target);

        _host.RealTimeStylus.BeginProcess(
            pointerData.PointerId, target, inputAction,
            stylusDevice.GetStylusPoints(target), timestamp,
            inAir: !pointerData.Point.IsInContact,
            inRange: pointerData.IsInRange,
            barrelButtonPressed: false, eraserPressed: false,
            inverted: false, pointerCanceled: pointerData.IsCanceled,
            onCompleted: processResult =>
            {
                if (!IsPointerSessionCurrent(pointerDataCopy.PointerId, sessionToken))
                    return;

                // Re-apply mutated points + raise StylusXxx routed events on the UI thread.
                deviceCopy.UpdateState(
                    pointerDataCopy.Position, processResult.RawStylusInput.GetStylusPoints(),
                    inAir: !pointerDataCopy.Point.IsInContact,
                    inverted: false, inRange: pointerDataCopy.IsInRange,
                    barrelPressed: false, eraserPressed: false,
                    directlyOver: targetCopy);

                RaiseStylusExtendedEvents(targetCopy, deviceCopy, timestampCopy,
                    ResolveStylusInputAction(isDownCopy, isUpCopy, pointerDataCopy.Point.IsInContact),
                    processResult);
                if (isUpCopy)
                {
                    TrackGestureUpAndEmit(targetCopy, deviceCopy, pointerDataCopy, timestampCopy);
                }

                RoutedEvent previewEvent = isDownCopy ? UIElement.PreviewStylusDownEvent
                    : (isUpCopy ? UIElement.PreviewStylusUpEvent : UIElement.PreviewStylusMoveEvent);
                RoutedEvent bubbleEvent = isDownCopy ? UIElement.StylusDownEvent
                    : (isUpCopy ? UIElement.StylusUpEvent : UIElement.StylusMoveEvent);

                StylusEventArgs previewArgs = CreateStylusEventArgs(deviceCopy, timestampCopy, previewEvent, isDownCopy);
                targetCopy.RaiseEvent(previewArgs);

                if (!previewArgs.Handled && !processResult.Canceled)
                {
                    StylusEventArgs bubbleArgs = CreateStylusEventArgs(deviceCopy, timestampCopy, bubbleEvent, isDownCopy);
                    targetCopy.RaiseEvent(bubbleArgs);
                }

                QueueProcessedStylusCallbacks(
                    processResult,
                    pointerDataCopy.PointerId,
                    sessionToken,
                    completeSession: isUpCopy || processResult.Canceled || processResult.SessionEnded);
            });
    }

    // ── Stylus (Pen) Source Pipeline ──

    private void DispatchStylusSourcePipeline(
        UIElement target, PointerInputData pointerData,
        bool isDown, bool isUp, int timestamp,
        ref bool sourceHandled, ref bool sourceCanceled)
    {
        if (!_activeStylusDevices.TryGetValue(pointerData.PointerId, out var stylusDevice))
        {
            stylusDevice = new StylusDevice((int)pointerData.PointerId);
            _activeStylusDevices[pointerData.PointerId] = stylusDevice;
        }

        Tablet.CurrentStylusDevice = stylusDevice;

        var properties = pointerData.Point.Properties;
        stylusDevice.UpdateState(
            pointerData.Position, pointerData.StylusPoints,
            inAir: !pointerData.Point.IsInContact,
            inverted: properties.IsInverted,
            inRange: pointerData.IsInRange,
            barrelPressed: properties.IsBarrelButtonPressed,
            eraserPressed: properties.IsEraser,
            directlyOver: target);

        StylusInputAction inputAction = ResolveStylusInputAction(isDown, isUp, pointerData.Point.IsInContact);

        // UI-thread synchronous bookkeeping: gesture tracker + double-tap.
        if (isDown)
        {
            TrackGestureDown(pointerData, timestamp);
            TryEmitDoubleTap(target, stylusDevice, pointerData, timestamp);
        }
        else if (!isUp)
        {
            TrackGestureMove(pointerData, timestamp);
        }

        // Snapshot locals — see PromoteTouchToStylus for rationale.
        var deviceCopy = stylusDevice;
        var targetCopy = target;
        var pointerDataCopy = pointerData;
        var propertiesCopy = properties;
        bool isDownCopy = isDown, isUpCopy = isUp;
        int timestampCopy = timestamp;
        StylusInputAction actionCopy = inputAction;
        long sessionToken = GetPointerSessionToken(pointerData.PointerId, isDown);
        _pendingStylusTargets[pointerData.PointerId] = (sessionToken, target);

        _host.RealTimeStylus.BeginProcess(
            pointerData.PointerId, target, inputAction,
            stylusDevice.GetStylusPoints(target), timestamp,
            inAir: !pointerData.Point.IsInContact,
            inRange: pointerData.IsInRange,
            barrelButtonPressed: properties.IsBarrelButtonPressed,
            eraserPressed: properties.IsEraser,
            inverted: properties.IsInverted,
            pointerCanceled: pointerData.IsCanceled,
            onCompleted: processResult =>
            {
                if (!IsPointerSessionCurrent(pointerDataCopy.PointerId, sessionToken))
                    return;

                deviceCopy.UpdateState(
                    pointerDataCopy.Position, processResult.RawStylusInput.GetStylusPoints(),
                    inAir: !pointerDataCopy.Point.IsInContact,
                    inverted: propertiesCopy.IsInverted,
                    inRange: pointerDataCopy.IsInRange,
                    barrelPressed: propertiesCopy.IsBarrelButtonPressed,
                    eraserPressed: propertiesCopy.IsEraser,
                    directlyOver: targetCopy);

                RaiseStylusExtendedEvents(targetCopy, deviceCopy, timestampCopy, actionCopy, processResult);
                if (isUpCopy)
                {
                    TrackGestureUpAndEmit(targetCopy, deviceCopy, pointerDataCopy, timestampCopy);
                }

                RoutedEvent previewEvent = isDownCopy ? UIElement.PreviewStylusDownEvent
                    : (isUpCopy ? UIElement.PreviewStylusUpEvent : UIElement.PreviewStylusMoveEvent);
                RoutedEvent bubbleEvent = isDownCopy ? UIElement.StylusDownEvent
                    : (isUpCopy ? UIElement.StylusUpEvent : UIElement.StylusMoveEvent);

                StylusEventArgs previewArgs = CreateStylusEventArgs(deviceCopy, timestampCopy, previewEvent, isDownCopy);
                targetCopy.RaiseEvent(previewArgs);
                if (!previewArgs.Handled && !processResult.Canceled)
                {
                    StylusEventArgs bubbleArgs = CreateStylusEventArgs(deviceCopy, timestampCopy, bubbleEvent, isDownCopy);
                    targetCopy.RaiseEvent(bubbleArgs);
                }
                bool completesSession = isUpCopy || processResult.Canceled || processResult.SessionEnded;
                QueueProcessedStylusCallbacks(
                    processResult,
                    pointerDataCopy.PointerId,
                    sessionToken,
                    completeSession: completesSession);

                if (completesSession)
                {
                    if (_activeStylusDevices.TryGetValue(pointerDataCopy.PointerId, out var activeDevice)
                        && ReferenceEquals(activeDevice, deviceCopy))
                    {
                        _activeStylusDevices.Remove(pointerDataCopy.PointerId);
                    }
                    if (ReferenceEquals(Tablet.CurrentStylusDevice, deviceCopy))
                        Tablet.CurrentStylusDevice = null;
                }
            });

        // sourceHandled / sourceCanceled stay as the caller set them — the
        // Stylus* routed events fire asynchronously and intentionally do not
        // gate the main-thread Pointer / mouse-synthesis pipeline (matches
        // WPF, where stylus and pointer pipelines are independent).
    }

    // ── Stylus Helper Methods ──

    private static StylusInputAction ResolveStylusInputAction(bool isDown, bool isUp, bool isInContact)
    {
        if (isDown) return StylusInputAction.Down;
        if (isUp) return StylusInputAction.Up;
        return isInContact ? StylusInputAction.Move : StylusInputAction.InAirMove;
    }

    private static StylusEventArgs CreateStylusEventArgs(StylusDevice stylusDevice, int timestamp, RoutedEvent routedEvent, bool isDown)
    {
        StylusEventArgs args = isDown
            ? new StylusDownEventArgs(stylusDevice, timestamp)
            : new StylusEventArgs(stylusDevice, timestamp);
        args.RoutedEvent = routedEvent;
        return args;
    }

    private void QueueProcessedStylusCallbacks(
        RealTimeStylusProcessResult processResult,
        uint pointerId,
        long sessionToken,
        bool completeSession)
    {
        IReadOnlyList<RawStylusInput.ProcessedCallback> callbacks =
            processResult.RawStylusInput.DrainProcessedCallbacks();
        Dispatcher dispatcher = _host.Self.Dispatcher;

        foreach (RawStylusInput.ProcessedCallback callback in callbacks)
        {
            RawStylusInput.ProcessedCallback pending = callback;
            dispatcher.BeginInvoke(() =>
            {
                if (!IsPointerSessionCurrent(pointerId, sessionToken))
                    return;

                try
                {
                    UIElement? plugInElement = pending.PlugIn.Element;
                    bool targetVerified = plugInElement != null
                        && IsDescendantOf(processResult.RawStylusInput.Target, plugInElement);
                    pending.PlugIn.InvokeProcessed(
                        pending.Action,
                        pending.CallbackData,
                        targetVerified);
                }
                catch
                {
                    // Processed-stage failures must not escape the input loop.
                }
            });
        }

        if (completeSession)
        {
            // Always retire on a later dispatcher turn. Earlier packets in this
            // session may already have processed callbacks queued, and FIFO order
            // lets them run before this final retirement. A re-entrant new Down gets
            // a fresh token and is therefore not removed by this old completion.
            dispatcher.BeginInvoke(() => CompletePointerSession(pointerId, sessionToken));
        }
    }

    private void CaptureTouchOverChain(uint pointerId, UIElement target)
    {
        if (!_touchOverChains.TryGetValue(pointerId, out List<UIElement>? chain))
        {
            chain = [];
            _touchOverChains[pointerId] = chain;
        }

        CaptureAncestorChain(target, chain);
    }

    private static void RaiseDetachedTouchLeaveChain(
        UIElement[] oldChain,
        TouchDevice device,
        int timestamp)
    {
        bool isDirect = true;
        HashSet<UIElement> raised = [];
        foreach (UIElement element in oldChain)
        {
            if (!raised.Add(element))
                continue;

            element.RemoveOverTouchInternal(device);
            if (isDirect)
            {
                element.RemoveDirectlyOverTouchInternal(device);
                isDirect = false;
            }

            TouchEventArgs args = new(device, timestamp)
            {
                RoutedEvent = UIElement.TouchLeaveEvent,
                Source = element,
            };
            element.RaiseEvent(args);
        }
    }

    private static StylusButton? GetBarrelButton(StylusDevice stylusDevice)
    {
        foreach (var button in stylusDevice.StylusButtons)
        {
            if (button.Name.Equals("Barrel", StringComparison.OrdinalIgnoreCase))
                return button;
        }
        return stylusDevice.StylusButtons.Count > 0 ? stylusDevice.StylusButtons[0] : null;
    }

    private static void RaiseStylusSimpleEvent(UIElement target, StylusDevice stylusDevice, int timestamp,
        RoutedEvent routedEvent, Func<bool>? inputLifetime = null)
    {
        if (inputLifetime?.Invoke() == false) return;
        var args = new StylusEventArgs(stylusDevice, timestamp) { RoutedEvent = routedEvent };
        InputRoute.Raise(target, args, inputLifetime);
    }

    private static bool RaiseStylusSimpleEventPair(UIElement target, StylusDevice stylusDevice, int timestamp,
        RoutedEvent previewEvent, RoutedEvent bubbleEvent, Func<bool>? inputLifetime = null)
    {
        if (inputLifetime?.Invoke() == false) return false;
        var previewArgs = new StylusEventArgs(stylusDevice, timestamp) { RoutedEvent = previewEvent };
        InputRoute.Raise(target, previewArgs, inputLifetime);
        if (previewArgs.Handled || inputLifetime?.Invoke() == false) return previewArgs.Handled;
        var bubbleArgs = new StylusEventArgs(stylusDevice, timestamp) { RoutedEvent = bubbleEvent };
        InputRoute.Raise(target, bubbleArgs, inputLifetime);
        return bubbleArgs.Handled;
    }

    private static void RaiseStylusSystemGestureEvent(UIElement target, StylusDevice stylusDevice, int timestamp,
        SystemGesture gesture, Func<bool>? inputLifetime = null)
    {
        if (inputLifetime?.Invoke() == false) return;
        var previewArgs = new StylusSystemGestureEventArgs(stylusDevice, timestamp, gesture)
        { RoutedEvent = UIElement.PreviewStylusSystemGestureEvent };
        InputRoute.Raise(target, previewArgs, inputLifetime);
        if (previewArgs.Handled || inputLifetime?.Invoke() == false) return;
        var bubbleArgs = new StylusSystemGestureEventArgs(stylusDevice, timestamp, gesture)
        { RoutedEvent = UIElement.StylusSystemGestureEvent };
        InputRoute.Raise(target, bubbleArgs, inputLifetime);
    }

    // ── Touch-mode hit-test fallback ──

    /// <summary>
    /// When strict hit-test misses, scan 8 cardinal/diagonal probes inside the
    /// configured touch-target radius and return the first non-window element.
    /// Honours Z-order naturally because each probe runs through the same hit-
    /// test stack.
    /// </summary>
    private UIElement? HitTestWithTouchMargin(Point center)
    {
        double radius = Jalium.UI.Hosting.TouchModeOptions.Current.MinHitTargetSize / 2.0;
        if (radius <= 0) return null;
        // Inner ring first (75% of radius) so we prefer near-hits; then the outer ring.
        double r1 = radius * 0.5;
        ReadOnlySpan<(double dx, double dy)> directions = stackalloc (double, double)[]
        {
            (1, 0), (-1, 0), (0, 1), (0, -1),
            (0.707, 0.707), (-0.707, 0.707), (0.707, -0.707), (-0.707, -0.707)
        };
        for (int ring = 0; ring < 2; ring++)
        {
            double r = ring == 0 ? r1 : radius;
            for (int i = 0; i < directions.Length; i++)
            {
                var (dx, dy) = directions[i];
                var probe = new Point(center.X + dx * r, center.Y + dy * r);
                var hit = _host.HitTestElement(probe, "touch-margin");
                if (hit != null && !ReferenceEquals(hit, _host.Self))
                {
                    return hit;
                }
            }
        }
        return null;
    }

    // ── Gesture tracker entry points (Tap/Flick/DoubleTap/TwoFingerTap) ──

    private void TrackGestureDown(PointerInputData data, int timestamp)
    {
        _gestureTrackers[data.PointerId] = new PointerGestureTracker
        {
            DownTimestampMs = timestamp,
            DownPosition = data.Position,
            LastPosition = data.Position,
            LastSampleTimestampMs = timestamp,
            LastSpeedDipsPerMs = 0,
            DeviceType = data.Point.PointerDeviceType
        };
    }

    private void TrackGestureMove(PointerInputData data, int timestamp)
    {
        if (!_gestureTrackers.TryGetValue(data.PointerId, out var tracker)) return;
        long dt = Math.Max(1, unchecked(timestamp - (int)tracker.LastSampleTimestampMs));
        Vector delta = data.Position - tracker.LastPosition;
        tracker.LastSpeedDipsPerMs = delta.Length / dt;
        tracker.LastPosition = data.Position;
        tracker.LastSampleTimestampMs = timestamp;
    }

    /// <summary>
    /// Returns the additional system gestures to fire on Up (Flick, TwoFingerTap).
    /// Always clears the per-pointer tracker.
    /// </summary>
    private void TrackGestureUpAndEmit(UIElement target, StylusDevice stylusDevice, PointerInputData data, int timestamp, Func<bool>? inputLifetime = null)
    {
        if (!_gestureTrackers.TryGetValue(data.PointerId, out var tracker)) return;
        // A release can contain the final coalesced motion. A stationary pause
        // must age out the preceding speed instead of reusing an old flick.
        if (data.Position != tracker.LastPosition)
            TrackGestureMove(data, timestamp);
        double releaseWeight = Math.Max(0, 1 - Math.Max(0,
            unchecked(timestamp - (int)tracker.LastSampleTimestampMs)) / 100.0);
        _gestureTrackers.Remove(data.PointerId);

        long duration = unchecked(timestamp - (int)tracker.DownTimestampMs);
        bool isShortTap = duration <= ShortTapMaxDurationMs
                          && (tracker.LastPosition - tracker.DownPosition).Length <= DoubleTapDistanceThresholdDips;

        // Flick: lift velocity exceeds threshold, regardless of tap classification.
        if (tracker.LastSpeedDipsPerMs * releaseWeight > FlickVelocityThresholdDipsPerMs)
        {
            RaiseStylusSystemGestureEvent(target, stylusDevice, timestamp, SystemGesture.Flick, inputLifetime);
            if (inputLifetime?.Invoke() == false) return;
        }

        // TwoFingerTap: two touch contacts that lifted within TwoFingerTapTimeoutMs of one another.
        if (isShortTap && tracker.DeviceType == PointerDeviceType.Touch)
        {
            if (_firstTouchUpTicks > 0
                && (timestamp - _firstTouchUpTicks) <= TwoFingerTapTimeoutMs
                && (tracker.LastPosition - _firstTouchUpPosition).Length <= TwoFingerTapDistanceDips)
            {
                RaiseStylusSystemGestureEvent(target, stylusDevice, timestamp, SystemGesture.TwoFingerTap, inputLifetime);
                if (inputLifetime?.Invoke() == false) return;
                _firstTouchUpTicks = 0;
            }
            else
            {
                _firstTouchUpTicks = timestamp;
                _firstTouchUpPosition = tracker.LastPosition;
            }
        }

        // DoubleTap: short tap whose down was within DoubleTapTimeoutMs of the previous tap's up.
        // We record the *up* timestamp here so the *next* Down can detect a double-tap.
        if (isShortTap)
        {
            _lastTapByDevice[tracker.DeviceType] = (timestamp, tracker.LastPosition);
        }
        else
        {
            _lastTapByDevice.Remove(tracker.DeviceType);
        }
    }

    /// <summary>
    /// Called from Down handlers to detect a paired tap → emit DoubleTap and clear the previous-tap latch.
    /// </summary>
    private bool TryEmitDoubleTap(UIElement target, StylusDevice stylusDevice, PointerInputData data, int timestamp, Func<bool>? inputLifetime = null)
    {
        if (!_lastTapByDevice.TryGetValue(data.Point.PointerDeviceType, out var prev)) return false;
        if (timestamp - prev.ticks > DoubleTapTimeoutMs) { _lastTapByDevice.Remove(data.Point.PointerDeviceType); return false; }
        if ((prev.pos - data.Position).Length > DoubleTapDistanceThresholdDips) return false;
        _lastTapByDevice.Remove(data.Point.PointerDeviceType);
        RaiseStylusSystemGestureEvent(target, stylusDevice, timestamp, SystemGesture.DoubleTap, inputLifetime);
        return true;
    }

    private static bool RaiseStylusButtonEvent(UIElement target, StylusDevice stylusDevice, int timestamp,
        RoutedEvent previewEvent, RoutedEvent bubbleEvent, Func<bool>? inputLifetime = null)
    {
        if (inputLifetime?.Invoke() == false) return false;
        StylusButton? button = GetBarrelButton(stylusDevice);
        if (button == null) return false;
        var previewArgs = new StylusButtonEventArgs(stylusDevice, timestamp, button) { RoutedEvent = previewEvent };
        InputRoute.Raise(target, previewArgs, inputLifetime);
        if (previewArgs.Handled || inputLifetime?.Invoke() == false) return previewArgs.Handled;
        var bubbleArgs = new StylusButtonEventArgs(stylusDevice, timestamp, button) { RoutedEvent = bubbleEvent };
        InputRoute.Raise(target, bubbleArgs, inputLifetime);
        return bubbleArgs.Handled;
    }

    private static bool RaiseStylusExtendedEvents(UIElement target, StylusDevice stylusDevice, int timestamp,
        StylusInputAction inputAction, RealTimeStylusProcessResult processResult,
        UIElement? rangeExitTarget = null, Func<bool>? inputLifetime = null)
    {
        bool handled = false;
        if (inputLifetime?.Invoke() == false) return handled;
        if (processResult.LeftElement && processResult.PreviousTarget != null)
            RaiseStylusSimpleEvent(processResult.PreviousTarget, stylusDevice, timestamp, UIElement.StylusLeaveEvent, inputLifetime);
        if (processResult.EnteredElement)
            RaiseStylusSimpleEvent(target, stylusDevice, timestamp, UIElement.StylusEnterEvent, inputLifetime);
        if (processResult.EnteredRange)
        {
            RaiseStylusSimpleEventPair(target, stylusDevice, timestamp,
                UIElement.PreviewStylusInRangeEvent, UIElement.StylusInRangeEvent, inputLifetime);
            RaiseStylusSystemGestureEvent(target, stylusDevice, timestamp, SystemGesture.HoverEnter, inputLifetime);
        }
        if (processResult.ExitedRange)
        {
            UIElement rangeTarget = rangeExitTarget ?? processResult.PreviousTarget ?? target;
            RaiseStylusSimpleEventPair(rangeTarget, stylusDevice, timestamp,
                UIElement.PreviewStylusOutOfRangeEvent, UIElement.StylusOutOfRangeEvent, inputLifetime);
            RaiseStylusSystemGestureEvent(rangeTarget, stylusDevice, timestamp, SystemGesture.HoverLeave, inputLifetime);
        }
        if (processResult.BarrelButtonDown)
            handled |= RaiseStylusButtonEvent(target, stylusDevice, timestamp,
                UIElement.PreviewStylusButtonDownEvent, UIElement.StylusButtonDownEvent, inputLifetime);
        if (processResult.BarrelButtonUp)
            handled |= RaiseStylusButtonEvent(target, stylusDevice, timestamp,
                UIElement.PreviewStylusButtonUpEvent, UIElement.StylusButtonUpEvent, inputLifetime);
        if (inputLifetime?.Invoke() == false) return handled;
        switch (inputAction)
        {
            case StylusInputAction.Down:
                RaiseStylusSystemGestureEvent(target, stylusDevice, timestamp,
                    stylusDevice.StylusButtons.Count > 0 && stylusDevice.StylusButtons[0].StylusButtonState == StylusButtonState.Down
                        ? SystemGesture.RightTap : SystemGesture.Tap, inputLifetime);
                RaiseStylusSystemGestureEvent(target, stylusDevice, timestamp, SystemGesture.HoldEnter, inputLifetime);
                break;
            case StylusInputAction.Move:
                RaiseStylusSystemGestureEvent(target, stylusDevice, timestamp,
                    stylusDevice.StylusButtons.Count > 0 && stylusDevice.StylusButtons[0].StylusButtonState == StylusButtonState.Down
                        ? SystemGesture.RightDrag : SystemGesture.Drag, inputLifetime);
                break;
            case StylusInputAction.InAirMove:
                handled |= RaiseStylusSimpleEventPair(target, stylusDevice, timestamp,
                    UIElement.PreviewStylusInAirMoveEvent, UIElement.StylusInAirMoveEvent, inputLifetime);
                break;
            case StylusInputAction.Up:
                RaiseStylusSystemGestureEvent(target, stylusDevice, timestamp, SystemGesture.HoldLeave, inputLifetime);
                break;
        }
        return handled;
    }

    // ── Manipulation Pipeline ──
    //
    //  A session is per-target. Multiple pointer contacts hitting the same
    //  manipulation-enabled target join the same session and contribute to a
    //  multi-finger transform: translation (centroid motion), scale (spread
    //  ratio relative to centroid) and rotation (mean angle of pointers
    //  about the centroid). _activeManipulationSessions keys by pointer id
    //  for fast cleanup, but every pointer entry that belongs to one target
    //  points to the same PointerManipulationSession instance.

    private void DispatchManipulationPipeline(
        UIElement target, PointerInputData pointerData,
        bool isDown, bool isUp, bool sourceHandled, int timestamp)
    {
        if (isDown)
        {
            if (sourceHandled || !target.IsManipulationEnabled)
                return;

            // Try joining an existing session anchored on this target (or one of its
            // ancestors / descendants for nested manipulations — WPF anchors on the
            // first manipulation-enabled target; we keep it simple by anchoring on
            // `target` itself for new sessions and joining only when target matches).
            PointerManipulationSession? existing = FindActiveSessionFor(target);
            if (existing != null)
            {
                if (existing.IsSingleTouchEnabled)
                    return; // don't admit additional contacts in single-touch mode
                existing.AddPointer(pointerData.PointerId, pointerData.Point.Position, timestamp);
                _activeManipulationSessions[pointerData.PointerId] = existing;
                return;
            }

            ManipulationStartingEventArgs? startingArgs = RaiseManipulationStartingPipeline(target);
            if (startingArgs == null) return;

            UIElement container = startingArgs.ManipulationContainer as UIElement ?? target;
            var session = new PointerManipulationSession(
                container,
                pointerData.Point.Position,
                timestamp,
                startingArgs.Mode,
                startingArgs.IsSingleTouchEnabled,
                startingArgs.Pivot);
            session.AddPointer(pointerData.PointerId, pointerData.Point.Position, timestamp);
            _activeManipulationSessions[pointerData.PointerId] = session;

            RaiseManipulationStartedPipeline(container, pointerData.Point.Position, timestamp);
            return;
        }

        if (!_activeManipulationSessions.TryGetValue(pointerData.PointerId, out var activeSession))
            return;

        if (isUp)
        {
            if (activeSession.UpdatePointer(pointerData.PointerId, pointerData.Point.Position))
            {
                RaiseManipulationDeltaPipeline(activeSession, timestamp);
                if (!_activeManipulationSessions.TryGetValue(pointerData.PointerId, out var current) ||
                    !ReferenceEquals(current, activeSession))
                    return;
            }
            _activeManipulationSessions.Remove(pointerData.PointerId);
            activeSession.RemovePointer(pointerData.PointerId);
            if (activeSession.PointerCount == 0)
            {
                // All contacts have lifted: hand off to inertia (or terminate).
                activeSession.AgeReleaseVelocities(timestamp);
                StartManipulationInertiaOrComplete(activeSession, timestamp);
            }
            else
            {
                // Re-baseline so the next move doesn't see a jump from the removed pointer.
                activeSession.RebaselineAfterPointerRemoved(timestamp);
            }
            return;
        }

        if (sourceHandled)
            return;

        activeSession.UpdatePointer(pointerData.PointerId, pointerData.Point.Position);
        RaiseManipulationDeltaPipeline(activeSession, timestamp);
    }

    private PointerManipulationSession? FindActiveSessionFor(UIElement target)
    {
        foreach (var session in _activeManipulationSessions.Values)
        {
            if (ReferenceEquals(session.Target, target))
                return session;
        }
        return null;
    }

    /// <returns>The (possibly bubble-mutated) starting args if the manipulation should proceed; null when cancelled.</returns>
    private static ManipulationStartingEventArgs? RaiseManipulationStartingPipeline(UIElement target)
    {
        ManipulationStartingEventArgs previewArgs = new()
        {
            RoutedEvent = UIElement.PreviewManipulationStartingEvent,
            ManipulationContainer = target,
            Mode = ManipulationModes.All
        };
        target.RaiseEvent(previewArgs);
        if (previewArgs.CancelRequested) return null;

        if (previewArgs.Handled)
            return previewArgs;

        ManipulationStartingEventArgs bubbleArgs = new()
        {
            RoutedEvent = UIElement.ManipulationStartingEvent,
            ManipulationContainer = previewArgs.ManipulationContainer ?? target,
            Mode = previewArgs.Mode,
            Pivot = previewArgs.Pivot,
            IsSingleTouchEnabled = previewArgs.IsSingleTouchEnabled
        };
        target.RaiseEvent(bubbleArgs);
        if (bubbleArgs.CancelRequested) return null;
        return bubbleArgs;
    }

    private static void RaiseManipulationStartedPipeline(UIElement target, Point origin, int timestamp)
    {
        ManipulationStartedEventArgs previewArgs = new()
        {
            RoutedEvent = UIElement.PreviewManipulationStartedEvent,
            ManipulationContainer = target,
            ManipulationOrigin = origin
        };
        target.RaiseEvent(previewArgs);

        if (!previewArgs.Handled)
        {
            ManipulationStartedEventArgs bubbleArgs = new()
            {
                RoutedEvent = UIElement.ManipulationStartedEvent,
                ManipulationContainer = target,
                ManipulationOrigin = origin
            };
            target.RaiseEvent(bubbleArgs);
        }
    }

    private void RaiseManipulationDeltaPipeline(PointerManipulationSession session, int timestamp)
    {
        ManipulationFrameDelta frame = session.ComputeFrameDelta(timestamp);
        if (frame.Trivial && frame.DtMs > 0)
        {
            // Still emit something so handlers see live updates; but skip zero-delta frames entirely.
            return;
        }

        ManipulationDelta deltaThisFrame = new()
        {
            Translation = frame.DeltaTranslation,
            Rotation = frame.DeltaRotation,
            Expansion = frame.DeltaExpansion,
            Scale = frame.FrameScale
        };
        ManipulationDelta cumulative = new()
        {
            Translation = session.CumulativeTranslation,
            Rotation = session.CumulativeRotation,
            Expansion = session.CumulativeExpansion,
            Scale = session.CumulativeScale
        };
        ManipulationVelocities velocities = new()
        {
            LinearVelocity = session.LastLinearVelocity,
            AngularVelocity = session.LastAngularVelocity,
            ExpansionVelocity = session.LastExpansionVelocity
        };

        ManipulationDeltaEventArgs previewArgs = new()
        {
            RoutedEvent = UIElement.PreviewManipulationDeltaEvent,
            ManipulationContainer = session.Target,
            ManipulationOrigin = session.Origin,
            DeltaManipulation = deltaThisFrame,
            CumulativeManipulation = cumulative,
            Velocities = velocities,
            IsInertial = false
        };
        session.Target.RaiseEvent(previewArgs);

        ManipulationDeltaEventArgs bubbleArgs = previewArgs;
        if (!previewArgs.Handled)
        {
            bubbleArgs = new()
            {
                RoutedEvent = UIElement.ManipulationDeltaEvent,
                ManipulationContainer = session.Target,
                ManipulationOrigin = session.Origin,
                DeltaManipulation = deltaThisFrame,
                CumulativeManipulation = cumulative,
                Velocities = velocities,
                IsInertial = false
            };
            session.Target.RaiseEvent(bubbleArgs);
        }

        // Boundary feedback surfaced from handler.
        ManipulationDelta? unused = previewArgs.UnusedManipulation ?? bubbleArgs.UnusedManipulation;
        if (unused != null && DeltaHasContent(unused))
            RaiseBoundaryFeedback(session.Target, unused);

        // Honour Complete/Cancel/StartInertia requests.
        if (previewArgs.CancelRequested || bubbleArgs.CancelRequested)
        {
            CancelManipulationSessionByInstance(session, raiseBoundary: false, timestamp);
        }
        else if (previewArgs.CompleteRequested || bubbleArgs.CompleteRequested)
        {
            TerminateManipulationSession(session, isInertial: false, timestamp);
        }
        else if (previewArgs.StartInertiaRequested || bubbleArgs.StartInertiaRequested)
        {
            // Force an immediate inertia phase even while contacts remain.
            StartManipulationInertiaOrComplete(session, timestamp);
        }
    }

    private void StartManipulationInertiaOrComplete(PointerManipulationSession session, int timestamp)
    {
        // First raise the InertiaStarting event so handlers can supply behaviors.
        ManipulationVelocities velocities = new()
        {
            LinearVelocity = session.LastLinearVelocity,
            AngularVelocity = session.LastAngularVelocity,
            ExpansionVelocity = session.LastExpansionVelocity
        };

        ManipulationInertiaStartingEventArgs previewArgs = new()
        {
            RoutedEvent = UIElement.PreviewManipulationInertiaStartingEvent,
            ManipulationContainer = session.Target,
            ManipulationOrigin = session.Origin,
            InitialVelocities = velocities
        };
        session.Target.RaiseEvent(previewArgs);

        ManipulationInertiaStartingEventArgs bubbleArgs = previewArgs;
        if (!previewArgs.Handled)
        {
            bubbleArgs = new()
            {
                RoutedEvent = UIElement.ManipulationInertiaStartingEvent,
                ManipulationContainer = session.Target,
                ManipulationOrigin = session.Origin,
                InitialVelocities = velocities,
                TranslationBehavior = previewArgs.TranslationBehavior,
                RotationBehavior = previewArgs.RotationBehavior,
                ExpansionBehavior = previewArgs.ExpansionBehavior
            };
            session.Target.RaiseEvent(bubbleArgs);
        }

        if (previewArgs.CancelRequested || bubbleArgs.CancelRequested)
        {
            TerminateManipulationSession(session, isInertial: false, timestamp);
            return;
        }

        // Build the integrator and start.
        ManipulationDelta cumulative = new()
        {
            Translation = session.CumulativeTranslation,
            Rotation = session.CumulativeRotation,
            Expansion = session.CumulativeExpansion,
            Scale = session.CumulativeScale
        };

        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        var processor = new ManipulationInertiaProcessor(session.Target, session.Origin, cumulative, dispatcher);
        if (!processor.Start(
            session.LastLinearVelocity,
            session.LastAngularVelocity,
            session.LastExpansionVelocity,
            bubbleArgs.TranslationBehavior,
            bubbleArgs.RotationBehavior,
            bubbleArgs.ExpansionBehavior,
            session.Mode,
            session.ExpansionRadius))
        {
            // Velocity below stop threshold — go straight to Completed (non-inertial).
            TerminateManipulationSession(session, isInertial: false, timestamp);
            return;
        }

        session.InertiaProcessor = processor;
        TrackInertialManipulation(session, processor);
    }

    private void TerminateManipulationSession(PointerManipulationSession session, bool isInertial, int timestamp)
    {
        // Remove all pointers that point to this session.
        var keys = _activeManipulationSessions
            .Where(kv => ReferenceEquals(kv.Value, session))
            .Select(kv => kv.Key)
            .ToArray();
        foreach (var key in keys)
            _activeManipulationSessions.Remove(key);

        session.InertiaProcessor?.Cancel();
        RemoveInertialManipulation(session);
        session.InertiaProcessor = null;

        RaiseManipulationCompletedPipeline(session, isInertial, timestamp);
    }

    private static void RaiseManipulationCompletedPipeline(PointerManipulationSession session, bool isInertial, int timestamp)
    {
        ManipulationDelta total = new()
        {
            Translation = session.CumulativeTranslation,
            Rotation = session.CumulativeRotation,
            Expansion = session.CumulativeExpansion,
            Scale = session.CumulativeScale
        };
        ManipulationVelocities velocities = new()
        {
            LinearVelocity = session.LastLinearVelocity,
            AngularVelocity = session.LastAngularVelocity,
            ExpansionVelocity = session.LastExpansionVelocity
        };

        ManipulationCompletedEventArgs previewArgs = new()
        {
            RoutedEvent = UIElement.PreviewManipulationCompletedEvent,
            ManipulationContainer = session.Target,
            ManipulationOrigin = session.Origin,
            TotalManipulation = total,
            FinalVelocities = velocities,
            IsInertial = isInertial
        };
        session.Target.RaiseEvent(previewArgs);

        if (!previewArgs.Handled)
        {
            ManipulationCompletedEventArgs bubbleArgs = new()
            {
                RoutedEvent = UIElement.ManipulationCompletedEvent,
                ManipulationContainer = session.Target,
                ManipulationOrigin = session.Origin,
                TotalManipulation = total,
                FinalVelocities = velocities,
                IsInertial = isInertial
            };
            session.Target.RaiseEvent(bubbleArgs);
        }
    }

    private void CancelManipulationSession(uint pointerId, int timestamp)
    {
        if (!_activeManipulationSessions.TryGetValue(pointerId, out var session))
            return;
        CancelManipulationSessionByInstance(session, raiseBoundary: true, timestamp);
    }

    private void CancelManipulationSessionByInstance(PointerManipulationSession session, bool raiseBoundary, int timestamp)
    {
        if (raiseBoundary)
        {
            RaiseBoundaryFeedback(session.Target, new ManipulationDelta { Scale = new Vector(1, 1) });
        }
        TerminateManipulationSession(session, isInertial: false, timestamp);
    }

    private static void RaiseBoundaryFeedback(UIElement target, ManipulationDelta unused)
    {
        ManipulationBoundaryFeedbackEventArgs previewArgs = new()
        {
            RoutedEvent = UIElement.PreviewManipulationBoundaryFeedbackEvent,
            ManipulationContainer = target,
            BoundaryFeedback = unused
        };
        target.RaiseEvent(previewArgs);
        if (!previewArgs.Handled)
        {
            ManipulationBoundaryFeedbackEventArgs bubbleArgs = new()
            {
                RoutedEvent = UIElement.ManipulationBoundaryFeedbackEvent,
                ManipulationContainer = target,
                BoundaryFeedback = unused
            };
            target.RaiseEvent(bubbleArgs);
        }
    }

    private static bool DeltaHasContent(ManipulationDelta delta) =>
        delta.Translation.Length > 0.0001
        || Math.Abs(delta.Rotation) > 0.0001
        || delta.Expansion.Length > 0.0001
        || delta.Scale.X != 1.0 || delta.Scale.Y != 1.0;

    private void TrackInertialManipulation(
        PointerManipulationSession session,
        ManipulationInertiaProcessor processor)
    {
        PruneInertialManipulations();
        _inertialManipulations.Add(new InertialManipulationRegistration(this, session, processor));
    }

    private void RemoveInertialManipulation(PointerManipulationSession session)
    {
        for (int i = _inertialManipulations.Count - 1; i >= 0; i--)
        {
            InertialManipulationRegistration registration = _inertialManipulations[i];
            if (ReferenceEquals(registration.Session, session))
            {
                _inertialManipulations.RemoveAt(i);
                registration.Detach();
            }
        }
    }

    private void RemoveInertialManipulation(InertialManipulationRegistration registration)
    {
        if (_inertialManipulations.Remove(registration))
            registration.Detach();
    }

    private void PruneInertialManipulations()
    {
        for (int i = _inertialManipulations.Count - 1; i >= 0; i--)
        {
            InertialManipulationRegistration registration = _inertialManipulations[i];
            if (!registration.Processor.IsRunning)
            {
                _inertialManipulations.RemoveAt(i);
                registration.Detach();
            }
        }
    }

    private void SuppressMousePointerRelease(MouseButton button, long? pointerPress = null)
        => _suppressedMousePointerReleases[button] = pointerPress;

    // ── Session Cleanup ──

    internal void CleanupPointerSession(uint pointerId)
    {
        if (pointerId == MousePointerId) _mousePointerPressEpoch = null;
        _activePointerTargets.Remove(pointerId);
        _lastPointerPoints.Remove(pointerId);
        if (_activeStylusDevices.TryGetValue(pointerId, out var stylusDevice))
        {
            _activeStylusDevices.Remove(pointerId);
            if (ReferenceEquals(Tablet.CurrentStylusDevice, stylusDevice))
                Tablet.CurrentStylusDevice = null;
        }

        _host.RealTimeStylus.CancelSession(pointerId);
        _activeManipulationSessions.Remove(pointerId);

        TouchDevice? touchDevice = Touch.GetDevice((int)pointerId);
        if (touchDevice != null)
        {
            touchDevice.DeactivateForManager();
            Touch.UnregisterTouchPoint((int)pointerId);
        }
    }

    // ── Mouse Synthesis from Touch ──

    private void SynthesizeMouseFromTouch(
        Point position, ModifierKeys modifiers,
        bool isDown, bool isUp, int timestamp)
    {
        var buttons = new MouseButtonStates
        {
            Left = isUp ? MouseButtonState.Released : MouseButtonState.Pressed
        };

        SuppressMouseToPointerPromotion = true;
        try
        {
            if (isDown)
                HandleMouseDown(MouseButton.Left, position, buttons, modifiers, clickCount: 1, timestamp);
            else if (isUp)
                HandleMouseUp(MouseButton.Left, position, buttons, modifiers, timestamp);
            else
            {
                _touchMousePress ??= Mouse.PressEpoch;
                HandleMouseMove(position, buttons, modifiers, timestamp);
            }
        }
        finally
        {
            SuppressMouseToPointerPromotion = false;
        }
    }

    // ── PointerManipulationSession ──

    private sealed class DetachedPointerState
    {
        public DetachedPointerState(
            uint pointerId,
            UIElement? cancelTarget,
            PointerPoint? point,
            UIElement[] touchOverChain,
            TouchDevice? touchDevice,
            StylusDevice? stylusDevice,
            UIElement? stylusOver)
        {
            PointerId = pointerId;
            CancelTarget = cancelTarget;
            Point = point;
            TouchOverChain = touchOverChain;
            TouchDevice = touchDevice;
            StylusDevice = stylusDevice;
            StylusOver = stylusOver;
        }

        public uint PointerId { get; }
        public UIElement? CancelTarget { get; }
        public PointerPoint? Point { get; }
        public UIElement[] TouchOverChain { get; }
        public TouchDevice? TouchDevice { get; }
        public StylusDevice? StylusDevice { get; }
        public UIElement? StylusOver { get; }
    }

    private sealed class InertialManipulationRegistration
    {
        public InertialManipulationRegistration(
            WindowInputDispatcher owner,
            PointerManipulationSession session,
            ManipulationInertiaProcessor processor)
        {
            Session = session;
            Processor = processor;
            _completedHandler = (_, args) =>
            {
                if (args is ManipulationCompletedEventArgs { IsInertial: true })
                    owner.RemoveInertialManipulation(this);
            };
            Target.AddHandler(
                UIElement.PreviewManipulationCompletedEvent,
                _completedHandler,
                handledEventsToo: true);
        }

        private readonly RoutedEventHandler _completedHandler;
        private bool _isAttached = true;

        public PointerManipulationSession Session { get; }
        public ManipulationInertiaProcessor Processor { get; }
        public UIElement Target => Session.Target;

        public void Detach()
        {
            if (!_isAttached)
                return;

            _isAttached = false;
            Target.RemoveHandler(UIElement.PreviewManipulationCompletedEvent, _completedHandler);
        }
    }

    /// <summary>
    /// Aggregated per-frame motion computed from the current multi-touch pointer set.
    /// </summary>
    private readonly struct ManipulationFrameDelta
    {
        public ManipulationFrameDelta(Vector translation, double rotation, Vector expansion, Vector frameScale, double dtMs, bool trivial)
        {
            DeltaTranslation = translation;
            DeltaRotation = rotation;
            DeltaExpansion = expansion;
            FrameScale = frameScale;
            DtMs = dtMs;
            Trivial = trivial;
        }
        public Vector DeltaTranslation { get; }
        public double DeltaRotation { get; }   // degrees
        public Vector DeltaExpansion { get; }
        public Vector FrameScale { get; }      // multiplicative scale this frame
        public double DtMs { get; }
        public bool Trivial { get; }
    }

    private sealed class PointerManipulationSession
    {
        // current and initial pointer positions, keyed by pointer id
        private readonly Dictionary<uint, Point> _current = new();
        private readonly Dictionary<uint, Point> _initial = new();

        // last-frame centroid metrics; baselined whenever the pointer set changes
        private Point _baseCentroid;
        private double _baseSpread;          // avg distance from centroid to pointers
        private double _baseAngle;           // angle of first pointer to centroid (deg)
        private int _baseTimestamp;
        private int _velocityTimestamp;

        public PointerManipulationSession(
            UIElement target, Point origin, int timestamp,
            ManipulationModes mode, bool isSingleTouchEnabled, ManipulationPivot? pivot)
        {
            Target = target;
            Origin = origin;
            Mode = mode;
            IsSingleTouchEnabled = isSingleTouchEnabled;
            Pivot = pivot;
            _baseCentroid = origin;
            _baseTimestamp = timestamp;
            CumulativeScale = new Vector(1, 1);
        }

        public UIElement Target { get; }
        public Point Origin { get; }
        public ManipulationModes Mode { get; }
        public bool IsSingleTouchEnabled { get; }
        public ManipulationPivot? Pivot { get; }
        public int PointerCount => _current.Count;

        public Vector CumulativeTranslation { get; private set; } = Vector.Zero;
        public double CumulativeRotation { get; private set; }                   // degrees
        public Vector CumulativeExpansion { get; private set; } = Vector.Zero;   // DIPs
        public Vector CumulativeScale { get; private set; }                      // multiplicative

        public Vector LastLinearVelocity { get; private set; } = Vector.Zero;    // DIP / ms
        public double LastAngularVelocity { get; private set; }                  // deg / ms
        public Vector LastExpansionVelocity { get; private set; } = Vector.Zero; // DIP / ms
        public double ExpansionRadius { get; private set; } = 1;

        public ManipulationInertiaProcessor? InertiaProcessor { get; set; }

        public void AddPointer(uint id, Point position, int timestamp)
        {
            _current[id] = position;
            _initial[id] = position;
            Rebaseline(timestamp);
        }

        public void RemovePointer(uint id)
        {
            _current.Remove(id);
            _initial.Remove(id);
            // Caller may invoke Rebaseline if any pointers remain.
        }

        public bool UpdatePointer(uint id, Point position)
        {
            if (!_current.TryGetValue(id, out var previous) || previous == position)
                return false;
            _current[id] = position;
            return true;
        }

        public void AgeReleaseVelocities(int timestamp)
        {
            double weight = Math.Max(0, 1 - Math.Max(0, unchecked(timestamp - _velocityTimestamp)) / 100.0);
            LastLinearVelocity = new Vector(LastLinearVelocity.X * weight, LastLinearVelocity.Y * weight);
            LastAngularVelocity *= weight;
            LastExpansionVelocity = new Vector(LastExpansionVelocity.X * weight, LastExpansionVelocity.Y * weight);
        }

        public void Rebaseline(int timestamp)
            => Rebaseline(timestamp, preserveReleaseVelocity: false);

        public void RebaselineAfterPointerRemoved(int timestamp)
            => Rebaseline(timestamp, preserveReleaseVelocity: true);

        private void Rebaseline(int timestamp, bool preserveReleaseVelocity)
        {
            if (_current.Count == 0)
            {
                _baseSpread = 0;
                _baseAngle = 0;
                _baseTimestamp = timestamp;
                return;
            }
            _baseCentroid = ComputeCentroid(_current.Values);
            _baseSpread = ComputeSpread(_current.Values, _baseCentroid);
            if (_current.Count >= 2) ExpansionRadius = Math.Max(1, _baseSpread);
            _baseAngle = ComputeAngle(_current.Values, _baseCentroid);
            _baseTimestamp = timestamp;
            // Removing a contact changes the geometry, not the last motion.
            // Keep that sample until the remaining contact moves or releases;
            // final release ages it once using its original timestamp.
            if (!preserveReleaseVelocity)
            {
                LastLinearVelocity = Vector.Zero;
                LastAngularVelocity = 0;
                LastExpansionVelocity = Vector.Zero;
                _velocityTimestamp = timestamp;
            }
        }

        public ManipulationFrameDelta ComputeFrameDelta(int timestamp)
        {
            if (_current.Count == 0)
                return new ManipulationFrameDelta(Vector.Zero, 0, Vector.Zero, new Vector(1, 1), 0, trivial: true);

            Point centroidNow = ComputeCentroid(_current.Values);
            double spreadNow = ComputeSpread(_current.Values, centroidNow);
            if (_current.Count >= 2) ExpansionRadius = Math.Max(1, spreadNow);
            double angleNow = ComputeAngle(_current.Values, centroidNow);

            // Translation: centroid delta — gated by Mode.
            Vector deltaT = centroidNow - _baseCentroid;
            if ((Mode & ManipulationModes.TranslateX) == 0) deltaT = new Vector(0, deltaT.Y);
            if ((Mode & ManipulationModes.TranslateY) == 0) deltaT = new Vector(deltaT.X, 0);

            // Scale + Expansion: derived from spread ratio. Need ≥ 2 pointers.
            Vector frameScale = new(1, 1);
            Vector deltaExpansion = Vector.Zero;
            if (_current.Count >= 2 && _baseSpread > 0.0001 && (Mode & ManipulationModes.Scale) != 0)
            {
                double ratio = spreadNow / _baseSpread;
                frameScale = new Vector(ratio, ratio);
                deltaExpansion = new Vector(spreadNow - _baseSpread, spreadNow - _baseSpread);
            }

            // Rotation: angle delta (degrees), wrapped to (-180, 180]. Need ≥ 2 pointers.
            double deltaR = 0;
            if (_current.Count >= 2 && (Mode & ManipulationModes.Rotate) != 0)
            {
                deltaR = WrapAngle(angleNow - _baseAngle);
            }

            double dt = Math.Max(1.0, timestamp - _baseTimestamp);

            // Accumulate.
            CumulativeTranslation += deltaT;
            CumulativeRotation += deltaR;
            CumulativeExpansion += deltaExpansion;
            CumulativeScale = new Vector(CumulativeScale.X * frameScale.X, CumulativeScale.Y * frameScale.Y);

            // Velocities.
            LastLinearVelocity = new Vector(deltaT.X / dt, deltaT.Y / dt);
            LastAngularVelocity = deltaR / dt;
            LastExpansionVelocity = new Vector(deltaExpansion.X / dt, deltaExpansion.Y / dt);
            _velocityTimestamp = timestamp;

            // Re-baseline for next frame.
            _baseCentroid = centroidNow;
            _baseSpread = spreadNow;
            _baseAngle = angleNow;
            _baseTimestamp = timestamp;

            bool trivial = deltaT.Length < 0.001 && Math.Abs(deltaR) < 0.001 && deltaExpansion.Length < 0.001;
            return new ManipulationFrameDelta(deltaT, deltaR, deltaExpansion, frameScale, dt, trivial);
        }

        private static Point ComputeCentroid(IEnumerable<Point> points)
        {
            double sx = 0, sy = 0;
            int n = 0;
            foreach (var p in points) { sx += p.X; sy += p.Y; n++; }
            return n == 0 ? new Point(0, 0) : new Point(sx / n, sy / n);
        }

        private static double ComputeSpread(IEnumerable<Point> points, Point centroid)
        {
            double sum = 0;
            int n = 0;
            foreach (var p in points)
            {
                double dx = p.X - centroid.X;
                double dy = p.Y - centroid.Y;
                sum += Math.Sqrt(dx * dx + dy * dy);
                n++;
            }
            return n == 0 ? 0 : sum / n;
        }

        private static double ComputeAngle(IEnumerable<Point> points, Point centroid)
        {
            // Use the first pointer's angle relative to centroid as the reference.
            // For 2+ pointers this captures pinch rotation; for 1 pointer it's
            // arbitrary and unused (caller guards on count).
            foreach (var p in points)
            {
                return Math.Atan2(p.Y - centroid.Y, p.X - centroid.X) * (180.0 / Math.PI);
            }
            return 0;
        }

        private static double WrapAngle(double deg)
        {
            while (deg > 180) deg -= 360;
            while (deg <= -180) deg += 360;
            return deg;
        }
    }
}
