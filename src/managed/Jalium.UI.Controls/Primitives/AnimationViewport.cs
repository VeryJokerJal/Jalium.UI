using Jalium.UI.Media;

namespace Jalium.UI.Controls.Primitives;

/// <summary>Checks whether an animation can reach a window through its ancestor clips.</summary>
internal static class AnimationViewport
{
    internal static bool CanRender(UIElement target, bool checkViewport = true)
    {
        if (target.Visibility != Visibility.Visible)
            return false;

        var bounds = checkViewport ? target.GetRenderBounds() : default;
        if (checkViewport && (bounds.Width <= 0 || bounds.Height <= 0))
            return false;

        for (Visual? current = target, child = null; current != null; child = current, current = current.VisualParent)
        {
            if (checkViewport && current is UIElement element)
            {
                if (element.Visibility != Visibility.Visible || element.Opacity <= 0)
                    return false;

                // The viewer's outer box includes its padding. Use the child
                // clips from the same layout node that applies them when drawing
                // (the layout panel for a template, the viewer otherwise).
                if (child != null && element is ScrollViewer or ScrollViewerLayoutPanel &&
                    (!IntersectClip(ref bounds, element, element.GetChildLayoutClip()) ||
                     !IntersectClip(ref bounds, element, element.GetAdditionalChildLayoutClip(child))))
                    return false;

                // Only clip against a complete viewport. An ancestor with
                // one-sided overflow may intentionally paint outside its box.
                if (current is IWindowHost ||
                    (element.ClipToBounds && element.ClipToBoundsEdges == ClipEdges.All))
                {
                    bounds = Rect.Intersect(bounds, element.GetRenderBounds());
                    if (bounds.Width <= 0 || bounds.Height <= 0)
                        return false;
                }
            }

            if (current is IWindowHost)
                return true;
        }

        return false;
    }

    private static bool IntersectClip(ref Rect bounds, UIElement owner, Geometry? clip)
    {
        if (clip == null)
            return true;

        var local = clip.Bounds;
        if (local.IsEmpty || local.Width <= 0 || local.Height <= 0)
            return false;

        bounds = Rect.Intersect(bounds, owner.MapLocalRectToScreen(local));
        return bounds.Width > 0 && bounds.Height > 0;
    }
}
