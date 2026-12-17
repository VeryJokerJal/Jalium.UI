using Jalium.UI.Media;

namespace Jalium.UI.Styling;

internal interface ICssCaretAnimationHost
{
    void OnCssCaretAnimationChanged();
}

internal static class CssCaretAnimationProperties
{
    internal static readonly DependencyProperty ManualProperty = DependencyProperty.RegisterAttached(
        "CssCaretAnimationManual", typeof(bool), typeof(CssCaretAnimationProperties),
        new PropertyMetadata(false, static (target, _) =>
        {
            if (target is Visual visual)
                NotifyVisualTree(visual);
            else if (target is ICssCaretAnimationHost host)
                host.OnCssCaretAnimationChanged();
        }, null, inherits: true));

    internal static bool IsManual(DependencyObject target)
        => (bool)target.GetValue(ManualProperty)!;

    // Slow caret timers use the dispatcher independently of the frame clock.
    // Pause them as well while Android keeps focus on a background editor.
    internal static bool SuppressBlinking(DependencyObject target)
        => CompositionTarget.IsRenderingSuspended || IsManual(target);

    private static void NotifyVisualTree(Visual visual)
    {
        if (visual is ICssCaretAnimationHost host)
            host.OnCssCaretAnimationChanged();

        for (var index = 0; index < visual.VisualChildrenCount; index++)
            if (visual.GetVisualChild(index) is { } child)
                NotifyVisualTree(child);
    }
}
