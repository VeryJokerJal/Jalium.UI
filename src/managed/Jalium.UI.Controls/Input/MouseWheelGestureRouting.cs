using Jalium.UI.Input;
using Jalium.UI.Media;

namespace Jalium.UI.Controls;

/// <summary>Keeps release and momentum routed to the subtree where the gesture began.</summary>
internal sealed class MouseWheelGestureRouting
{
    private enum WindowExitRecovery
    {
        None,
        WaitingForEntry,
        WaitingForDirectInput
    }

    private WeakReference<UIElement>? _target;
    private readonly List<WeakReference<UIElement>> _ancestors = [];
    private bool _retired;
    private bool _isDirectContactActive;
    private WindowExitRecovery _windowExitRecovery;

    internal UIElement? ResolveTarget(UIElement proposed, UIElement root, MouseWheelPhase phase, MouseWheelPhase momentumPhase)
    {
        if (_windowExitRecovery == WindowExitRecovery.WaitingForEntry)
            return null;

        if (phase == MouseWheelPhase.None && momentumPhase == MouseWheelPhase.None)
        {
            Clear();
            _retired = false;
            return proposed;
        }

        bool begins = (phase & (MouseWheelPhase.Began | MouseWheelPhase.MayBegin)) != 0;
        bool directContact = momentumPhase == MouseWheelPhase.None &&
            (phase & (MouseWheelPhase.Began | MouseWheelPhase.MayBegin | MouseWheelPhase.Changed | MouseWheelPhase.Stationary)) != 0 &&
            (phase & (MouseWheelPhase.Ended | MouseWheelPhase.Cancelled)) == 0;
        bool resumes = _windowExitRecovery == WindowExitRecovery.WaitingForDirectInput;
        // Magic Mouse contact can continue with Changed when it crosses back in.
        if (resumes && !(directContact && (begins || (phase & MouseWheelPhase.Changed) != 0)))
            return null;

        if (begins || resumes)
        {
            _retired = false;
            Remember(proposed, root);
        }
        if (_retired) return null;

        UIElement? target = FindRememberedTarget(root);
        if (target == null)
        {
            if (_target != null)
            {
                Clear();
                _retired = true;
                return null;
            }
            target = proposed;
            Remember(target, root);
        }

        _isDirectContactActive = directContact;
        if ((phase & MouseWheelPhase.Cancelled) != 0 ||
            (momentumPhase & (MouseWheelPhase.Ended | MouseWheelPhase.Cancelled)) != 0)
        { Clear(); _retired = true; }

        // A direct Ended can be followed immediately by native momentum.
        return target;
    }

    internal UIElement? DetachDirectContactOnWindowExit(UIElement root)
    {
        if (!_isDirectContactActive)
            return null;

        var target = FindRememberedTarget(root);
        Clear();
        _retired = true;
        _windowExitRecovery = WindowExitRecovery.WaitingForEntry;
        return target;
    }

    internal void ResumeAfterWindowEntry()
    {
        if (_windowExitRecovery == WindowExitRecovery.WaitingForEntry)
            _windowExitRecovery = WindowExitRecovery.WaitingForDirectInput;
    }

    internal void Cancel()
    {
        if (DetachCancellationTarget() is { } target)
            RaiseCancellation(target);
    }

    internal UIElement? DetachCancellationTarget()
    {
        var previous = _target;
        Clear();
        _retired = true;
        return previous != null && previous.TryGetTarget(out var target) ? target : null;
    }

    internal static void RaiseCancellation(UIElement target, Func<bool>? current = null) =>
        InputRoute.Raise(target,new MouseWheelEventArgs(UIElement.PreviewMouseWheelEvent, new Point(),
            0, 0, true, MouseButtonState.Released, MouseButtonState.Released, MouseButtonState.Released,
            MouseButtonState.Released, MouseButtonState.Released, ModifierKeys.None, Environment.TickCount,
            MouseWheelPhase.Cancelled, MouseWheelPhase.None), current);

    internal void ClearWithin(UIElement root)
    {
        if (_target != null && _target.TryGetTarget(out var target) && IsWithin(target, root))
        { Clear(); _retired = true; }
    }

    private void Remember(UIElement target, UIElement root)
    {
        Clear();
        _target = new WeakReference<UIElement>(target);
        for (Visual? current = target.VisualParent; current != null; current = current.VisualParent)
        {
            if (current is UIElement element) _ancestors.Add(new WeakReference<UIElement>(element));
            if (ReferenceEquals(current, root)) break;
        }
    }

    private UIElement? FindRememberedTarget(UIElement root)
    {
        if (_target == null)
            return null;
        if (_target.TryGetTarget(out var previous) && IsWithin(previous, root))
            return previous;

        // Virtualization can recycle the hit leaf while its viewer remains.
        foreach (var ancestor in _ancestors)
        {
            if (ancestor.TryGetTarget(out var candidate) && IsWithin(candidate, root))
            {
                _target = new WeakReference<UIElement>(candidate);
                return candidate;
            }
        }
        return null;
    }

    private void Clear()
    {
        _target = null;
        _ancestors.Clear();
        _isDirectContactActive = false;
        _windowExitRecovery = WindowExitRecovery.None;
    }

    private static bool IsWithin(Visual element, Visual root)
    {
        for (Visual? current = element; current != null; current = current.VisualParent)
            if (ReferenceEquals(current, root)) return true;
        return false;
    }
}
