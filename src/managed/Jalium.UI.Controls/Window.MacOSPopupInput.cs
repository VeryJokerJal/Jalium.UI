using Jalium.UI.Controls.Primitives;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using System.Threading;

namespace Jalium.UI;

public partial class Window
{
    private long _macOSKeyboardPacketGeneration;
    private readonly KeyboardPressedState _macOSKeyboardPressedState = new();

    private Func<bool> BeginMacOSKeyboardInput()
    {
        var owner = MacOSInputOwner;
        long packet = Interlocked.Increment(ref owner._macOSKeyboardPacketGeneration);
        return () => packet == Volatile.Read(ref owner._macOSKeyboardPacketGeneration);
    }

    Func<bool>? IInputDispatcherHost.BeginNativeKeyboardInput() =>
        OperatingSystem.IsMacOS() ? BeginMacOSKeyboardInput() : null;

    KeyboardPressedState? IInputDispatcherHost.NativeKeyboardPressedState =>
        OperatingSystem.IsMacOS() ? MacOSInputOwner._macOSKeyboardPressedState : null;

    internal bool IsMacOSPopupInputOwnerAlive => !_isClosing && !_managedTeardownStarted && IsMacOSPopupHostCurrent;

    internal event Action<UIElement>? MacOSInputSubtreeDetached;
    internal event EventHandler? MacOSInputLayoutUpdated;

    internal void RestoreMacOSPopupInputFocus(UIElement? previous, UIElement anchor, UIElement retiredFocus)
    {
        bool CanRestore() => IsMacOSPopupInputOwnerAlive && IsEnabled && Visibility == Visibility.Visible &&
            ReferenceEquals(retiredFocus, Keyboard.FocusedElement);
        bool IsValid(UIElement element) => element.Focusable && IsMacOSInputTargetValid(element) &&
            InputRoute.IsWithin(element, ActiveContentDialog ?? (UIElement)this);
        if (!CanRestore()) return;
        if (previous != null && IsValid(previous))
        {
            if (previous.Focus() || !CanRestore()) return;
        }
        var route = InputRoute.Capture(anchor, this);
        if (route.Count == 0)
        {
            // Let the outer close operation restore its original focus after
            // a nested popup has removed its own focused subtree.
            int depth = 0;
            for (Visual? node = anchor; node != null && depth++ < 4096; node = InputRoute.GetParent(node))
                if (node is PopupRoot root && !root.OwnerPopup.IsOpen) return;
        }
        foreach (var node in route)
        {
            if (!CanRestore()) return;
            if (node is UIElement candidate && !ReferenceEquals(candidate, previous) && IsValid(candidate) && candidate.Focus()) return;
        }
        if (CanRestore()) Keyboard.ClearFocus();
    }

    private bool TryGetMacOSOwnedPopupInputTarget(out UIElement? target)
    {
        target = Keyboard.FocusedElement as UIElement;
        if (target == null || !IsMacOSInputTargetValid(target)) return false;
        bool inPopup = false;
        int depth = 0;
        for (Visual? current = target; current != null && depth++ < 4096; current = current.VisualParent)
            if (current is PopupRoot) { inPopup = true; break; }
        return inPopup && InputRoute.IsWithin(target, ActiveContentDialog ?? (UIElement)this);
    }

    Func<bool>? IInputDispatcherHost.CaptureNativeInputLifetime(UIElement target, bool textInput) =>
        OperatingSystem.IsMacOS() ? CaptureMacOSInputLifetime(target, textInput) : null;

    MouseCommandInput? IInputDispatcherHost.CaptureNativeMouseCommandInput(UIElement target, Func<bool>? isPacketCurrent) =>
        OperatingSystem.IsMacOS() ? CaptureMacOSMouseCommandInput(target, isPacketCurrent) : null;

    private MouseCommandInput CaptureMacOSMouseCommandInput(UIElement target, Func<bool>? isPacketCurrent)
    {
        var owner = MacOSInputOwner;
        var dialog = owner.ActiveContentDialog;
        var platform = _platformWindow;
        nint handle = Handle;
        int generation = Volatile.Read(ref _renderLifecycleGeneration);
        int activationGeneration = _macOSActivationGeneration;
        int nativeActivationGeneration = _macOSNativeActivationGeneration;
        int responderFocusEpoch = _macOSResponderFocusEpoch;
        // Ordinary input has the same physical and logical ancestors and
        // cannot encounter a popup policy. Only materialize the logical
        // route when a popup or an explicit route parent may supply one.
        bool capturePopups = _macOSHostedPopup != null || HasPopupInteractionRoute(target);
        (Popup Popup, long Revision)[] policies = capturePopups
            ? InputRoute.Capture(target, owner).OfType<Popup>()
                .Select(popup => (popup, popup.MacOSInteractionRevision)).ToArray()
            : [];
        Popup? sourcePopup = _macOSHostedPopup;
        if (sourcePopup == null && capturePopups)
        {
            int depth = 0;
            for (Visual? node = target; node != null && depth++ < 4096; node = node.VisualParent)
                if (node is PopupRoot root) { sourcePopup = root.OwnerPopup; break; }
        }
        long sourceRevision = sourcePopup?.MacOSInteractionRevision ?? 0;
        return new MouseCommandInput(target, this, dialog ?? (UIElement)owner, dialog,
            () => isPacketCurrent?.Invoke() != false && !_isClosing && !_managedTeardownStarted && IsMacOSPopupHostCurrent && IsEnabled && Visibility == Visibility.Visible &&
                generation == Volatile.Read(ref _renderLifecycleGeneration) && activationGeneration == _macOSActivationGeneration && nativeActivationGeneration == _macOSNativeActivationGeneration &&
                responderFocusEpoch == _macOSResponderFocusEpoch && ReferenceEquals(platform, _platformWindow) &&
                handle == Handle && ReferenceEquals(dialog, owner.ActiveContentDialog) &&
                (sourcePopup == null || sourcePopup.IsHitTestVisible && sourceRevision == sourcePopup.MacOSInteractionRevision) &&
                policies.All(policy => policy.Revision == policy.Popup.MacOSInteractionRevision));
    }

    private static bool HasPopupInteractionRoute(Visual target)
    {
        int depth = 0;
        for (Visual? node = target; node != null && depth++ < 4096; node = node.VisualParent)
            if (node is Popup or IInputRouteParentProvider)
                return true;
        return false;
    }

    private Func<bool> CaptureMacOSInputLifetime(UIElement target, bool textInput)
    {
        var route = InputRoute.Capture(target, MacOSInputOwner);
        var focus = Keyboard.FocusedElement;
        var owner = MacOSInputOwner;
        var dialog = owner.ActiveContentDialog;
        var platform = _platformWindow;
        nint handle = Handle;
        int generation = Volatile.Read(ref _renderLifecycleGeneration);
        int activationGeneration = _macOSActivationGeneration;
        int nativeActivationGeneration = _macOSNativeActivationGeneration;
        int responderFocusEpoch = _macOSResponderFocusEpoch;
        return () => !_isClosing && !_managedTeardownStarted && IsMacOSPopupHostCurrent && IsEnabled && Visibility == Visibility.Visible &&
            generation == Volatile.Read(ref _renderLifecycleGeneration) && activationGeneration == _macOSActivationGeneration && nativeActivationGeneration == _macOSNativeActivationGeneration &&
                responderFocusEpoch == _macOSResponderFocusEpoch && ReferenceEquals(platform, _platformWindow) &&
            handle == Handle && ReferenceEquals(focus, Keyboard.FocusedElement) && ReferenceEquals(dialog, owner.ActiveContentDialog) &&
            InputRoute.IsCurrent(route) && IsMacOSInputTargetValid(target) &&
            ReferenceEquals(target, textInput ? GetTextInputTarget() : GetKeyboardEventTarget());
    }
}
