using Jalium.UI.Controls.Primitives;

namespace Jalium.UI.Controls.DevTools;

/// <summary>Places related diagnostic lists side by side when both have room for their columns.</summary>
public sealed class DevToolsCaptureGrid : UniformGrid
{
    protected override Size MeasureOverride(Size availableSize)
    {
        int columns = double.IsFinite(availableSize.Width) && availableSize.Width >= 860 ? 2 : 1;
        if (Columns != columns)
            SetCurrentValue(ColumnsProperty, columns);
        return base.MeasureOverride(availableSize);
    }
}
