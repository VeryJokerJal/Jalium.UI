using System.Runtime.InteropServices;
using Jalium.UI.Media;

namespace Jalium.UI.Input;

/// <summary>
/// Command ancestry for one native mouse packet. Raw mouse events still use
/// their physical route; commands visit omitted popup owners at that bridge.
/// </summary>
internal sealed class MouseCommandInput
{
    private readonly List<Visual> _physicalRoute = [];
    private readonly List<Visual>? _logicalRoute;
    private readonly Dictionary<UIElement, List<Visual>>? _bridgedOwners;
    private readonly int _physicalBindingDepth;
    private readonly UIElement _bindingScope;
    private readonly Func<bool> _isHostCurrent;

    internal UIElement Target { get; }
    internal UIElement? CommandScope { get; }

    internal MouseCommandInput(UIElement target, UIElement root, UIElement bindingScope,
        UIElement? commandScope, Func<bool> isHostCurrent)
    {
        Target = target;
        CommandScope = commandScope;
        _bindingScope = bindingScope;
        _isHostCurrent = isHostCurrent;
        bool hasBridge = false;
        int bindingDepth = 0;
        for (Visual? node = target; node != null && _physicalRoute.Count < 4096; node = node.VisualParent)
        {
            _physicalRoute.Add(node);
            if (ReferenceEquals(node, bindingScope)) bindingDepth = _physicalRoute.Count;
            if (bindingDepth == 0 && node is IInputRouteParentProvider) hasBridge = true;
            if (ReferenceEquals(node, root)) break;
        }
        if (_physicalRoute.Count == 0 || !ReferenceEquals(_physicalRoute[^1], root))
        { _physicalRoute.Clear(); return; }

        // Ordinary window input uses the visual ancestors for both routes.
        // Share that snapshot and build the owner map only for popup bridges.
        if (!hasBridge && bindingDepth > 0)
        {
            _physicalBindingDepth = bindingDepth;
            return;
        }

        _logicalRoute = InputRoute.Capture(target, bindingScope);
        if (_logicalRoute.Count != 0)
            _bridgedOwners = MapBridgedOwners(_logicalRoute, _physicalRoute);
    }

    private static Dictionary<UIElement, List<Visual>> MapBridgedOwners(List<Visual> logicalRoute, List<Visual> physicalRoute)
    {
        var result = new Dictionary<UIElement, List<Visual>>(ReferenceEqualityComparer.Instance);
        var physicalIndices = new Dictionary<Visual, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < physicalRoute.Count; i++)
            physicalIndices.Add(physicalRoute[i], i);

        int previousPhysical = -1;
        foreach (var node in logicalRoute)
        {
            UIElement? receiver = null;
            if (physicalIndices.TryGetValue(node, out int physicalIndex))
            {
                previousPhysical = physicalIndex;
                receiver = node as UIElement;
            }
            else
            {
                // Wait until raw bubbling has left the shared child subtree.
                // Its control and instance handlers may consume ordinary clicks.
                for (int i = previousPhysical + 1; i < physicalRoute.Count; i++)
                    if (physicalRoute[i] is UIElement ancestor) { receiver = ancestor; break; }
            }
            if (node is not UIElement || receiver == null) continue;
            if (!result.TryGetValue(receiver, out var owners)) result[receiver] = owners = [];
            owners.Add(node);
        }
        return result;
    }

    internal ReadOnlySpan<Visual> OwnersAt(UIElement receiver)
    {
        if (_bridgedOwners != null)
            return _bridgedOwners.TryGetValue(receiver, out var owners) ? CollectionsMarshal.AsSpan(owners) : [];

        var route = CollectionsMarshal.AsSpan(_physicalRoute);
        for (int i = 0; i < _physicalBindingDepth; i++)
            if (ReferenceEquals(route[i], receiver)) return route.Slice(i, 1);
        return [];
    }

    internal bool IsHostCurrent()
    {
        if (!_isHostCurrent() || _physicalRoute.Count == 0) return false;
        for (int i = 0; i + 1 < _physicalRoute.Count; i++)
            if (!ReferenceEquals(_physicalRoute[i].VisualParent, _physicalRoute[i + 1])) return false;
        return true;
    }

    internal bool IsCurrent() => IsHostCurrent() && Target.IsVisible &&
        !Jalium.UI.Styling.CssDisplayProperties.IsExitInert(Target) &&
        (_logicalRoute != null
            ? Target.IsEnabled && InputRoute.IsCurrent(_logicalRoute) && InputRoute.IsWithin(Target, _bindingScope)
            : IsWithinPhysicalScope());

    private bool IsWithinPhysicalScope()
    {
        if (_physicalBindingDepth == 0) return false;

        // The captured prefix has no logical bridge. Check each local value
        // once, and let the boundary check any enabled ancestors above it.
        for (int i = 0; i + 1 < _physicalBindingDepth; i++)
        {
            var node = _physicalRoute[i];
            if (node is UIElement element &&
                (!element.IsLocallyEnabled || element.Visibility != Visibility.Visible))
                return false;
            if (!ReferenceEquals(node.InternalVisualParent, _physicalRoute[i + 1]))
                return false;
        }

        return _bindingScope.IsEnabled && _bindingScope.Visibility == Visibility.Visible;
    }

    internal static void Raise(UIElement target, MouseEventArgs args, MouseCommandInput? input)
    {
        args.CommandInput = input;
        try { InputRoute.Raise(target, args, input == null ? null : input.IsCurrent); }
        finally { args.CommandInput = null; }
    }
}
