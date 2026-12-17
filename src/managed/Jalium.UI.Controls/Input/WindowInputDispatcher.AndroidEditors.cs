using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Media;

namespace Jalium.UI.Controls;

internal sealed partial class WindowInputDispatcher
{
    private AndroidEditorPress? _pendingEditorPress;

    // A promoted MouseDown focuses the editor, starts selection and shows
    // the IME. In a pannable form we do not know on finger-down whether the
    // user wants to type or scroll. Raw touch and pointer events still run.
    private bool ShouldPromoteAndroidEditorTouch(PointerInputData data, UIElement? hitTarget,
        bool isDown, bool isUp, int timestamp)
    {
        if (isDown)
        {
            if (_pendingEditorPress != null)
                return false;
            if (Mouse.Captured != null || _host.OverlayLayer.HasLightDismissPopups)
                return true;

            _pendingEditorPress = AndroidEditorPress.TryBegin(hitTarget, data, timestamp);
            return _pendingEditorPress == null;
        }

        if (_pendingEditorPress is not { } press)
            return true;

        if (!press.ShouldPress(data.Position, isUp))
            return false;

        // The visual may have been recycled, replaced or moved while held.
        // Do not send a click to a new control that now covers the old point.
        if (Mouse.Captured != null || Mouse.PressEpoch != press.Epoch ||
            !press.Matches(_host.HitTestElement(press.Origin, "editor-press")) ||
            (isUp && !press.Matches(hitTarget)))
        {
            press.Cancel();
            return false;
        }

        _pendingEditorPress = null;
        SynthesizeMouseFromTouch(press.Origin, press.Modifiers, true, false, press.Timestamp);
        return _primaryTouchPointerId == data.PointerId && _touchMousePress == Mouse.PressEpoch;
    }

    internal sealed class AndroidEditorPress
    {
        private readonly UIElement _editor;
        private readonly uint _pointerId;
        private bool _canceled;

        internal Point Origin { get; }
        internal ModifierKeys Modifiers { get; }
        internal int Timestamp { get; }
        internal long Epoch { get; }

        private AndroidEditorPress(UIElement editor, PointerInputData data, int timestamp)
        {
            _editor = editor;
            _pointerId = data.PointerId;
            Origin = data.Position;
            Modifiers = data.Modifiers;
            Timestamp = timestamp;
            Epoch = Mouse.PressEpoch;
        }

        internal static AndroidEditorPress? TryBegin(UIElement? hit, PointerInputData data, int timestamp)
        {
            var editor = FindEditor(hit);
            return editor != null && HasPan(editor, data.PointerId, requireMovement: false)
                ? new AndroidEditorPress(editor, data, timestamp) : null;
        }

        internal void Cancel() => _canceled = true;

        internal bool Matches(UIElement? hit) => ReferenceEquals(FindEditor(hit), _editor);

        internal bool ShouldPress(Point position, bool isUp)
        {
            if (_canceled)
                return false;

            var delta = position - Origin;
            bool moved = Math.Max(Math.Abs(delta.X), Math.Abs(delta.Y)) >= ScrollViewer.PointerPanningLockThreshold;
            // Up can carry the last coalesced move after the viewer has
            // reset its pan. Never turn that drag into a tap.
            if (moved && (isUp || HasPan(_editor, _pointerId, requireMovement: true)))
            {
                Cancel();
                return false;
            }

            // A drag on an axis the viewer did not claim is still a normal
            // selection gesture. Start it at the original character.
            return moved || isUp;
        }

        private static UIElement? FindEditor(UIElement? hit)
        {
            for (Visual? node = hit; node != null; node = node.VisualParent)
            {
                if (node is ButtonBase or Thumb or ScrollBar)
                    return null;
                if (node is TextBoxBase or PasswordBox)
                    return (UIElement)node;
            }
            return null;
        }

        private static bool HasPan(UIElement editor, uint pointerId, bool requireMovement)
        {
            for (var node = editor.VisualParent; node != null; node = node.VisualParent)
            {
                if (node is ScrollViewer viewer && viewer.TracksPointerPan(pointerId, requireMovement))
                    return true;
            }
            return false;
        }
    }
}
