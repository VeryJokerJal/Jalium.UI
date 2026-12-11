using Jalium.UI.Media;
using Jalium.UI.Styling;

namespace Jalium.UI;

/// <summary>
/// Stroke style of the element outline. <see cref="Solid"/> is the default so that setting
/// only <c>OutlineBrush</c> + <c>OutlineThickness</c> shows a ring (mirroring the
/// BorderBrush/BorderThickness intuition); <see cref="None"/> exists for CSS
/// <c>outline-style: none</c>, which must disable the ring without touching the brush.
/// </summary>
public enum OutlineStyle
{
    Solid,
    Dashed,
    Dotted,
    None,
    Double,
    Groove,
    Ridge,
    Inset,
    Outset,
    Auto,
}

public partial class FrameworkElement
{
    /// <summary>
    /// CSS-style outline: a ring drawn OUTSIDE the element bounds that takes no layout
    /// space (Measure/Arrange are unaffected). Drawn after children and outside
    /// the element's own layout clip; CSS filters capture it before processing,
    /// while native XAML effects keep it above their composite. Ancestor clips
    /// still apply.
    /// </summary>
    public static readonly DependencyProperty OutlineBrushProperty =
        DependencyProperty.Register(
            nameof(OutlineBrush), typeof(Brush), typeof(FrameworkElement),
            new PropertyMetadata(null, OnOutlinePropertyChanged));

    public static readonly DependencyProperty OutlineThicknessProperty =
        DependencyProperty.Register(
            nameof(OutlineThickness), typeof(double), typeof(FrameworkElement),
            new PropertyMetadata(0.0, OnOutlinePropertyChanged));

    public static readonly DependencyProperty OutlineStyleProperty =
        DependencyProperty.Register(
            nameof(OutlineStyle), typeof(OutlineStyle), typeof(FrameworkElement),
            new PropertyMetadata(OutlineStyle.Solid, OnOutlinePropertyChanged));

    /// <summary>Distance between the element edge and the ring; negative values pull it inward.</summary>
    public static readonly DependencyProperty OutlineOffsetProperty =
        DependencyProperty.Register(
            nameof(OutlineOffset), typeof(double), typeof(FrameworkElement),
            new PropertyMetadata(0.0, OnOutlinePropertyChanged));

    public Brush? OutlineBrush
    {
        get => GetValue(OutlineBrushProperty) as Brush;
        set => SetValue(OutlineBrushProperty, value);
    }

    public double OutlineThickness
    {
        get => (double)(GetValue(OutlineThicknessProperty) ?? 0.0);
        set => SetValue(OutlineThicknessProperty, value);
    }

    public OutlineStyle OutlineStyle
    {
        get => (OutlineStyle)(GetValue(OutlineStyleProperty) ?? OutlineStyle.Solid);
        set => SetValue(OutlineStyleProperty, value);
    }

    public double OutlineOffset
    {
        get => (double)(GetValue(OutlineOffsetProperty) ?? 0.0);
        set => SetValue(OutlineOffsetProperty, value);
    }

    // Per-frame render gate and dirty padding, mirrored on the UI thread by the DP
    // callback so the render walk and the background dirty-registration thread never
    // touch DP getters (same contract as Border._liquidGlassDirtyPadding).
    private volatile bool _hasOutline;
    private volatile int _outlineDirtyPadding;
    internal volatile int CssTableInkPadding;

    private OutlineRenderCache? _outlineRenderCache;

    private sealed class OutlineRenderCache
    {
        internal Pen? Pen;
        internal Brush? PenBrush;
        internal double PenThickness;
        internal OutlineStyle PenStyle;
        internal PathGeometry? Geometry;
        internal Rect GeometryRect;
        internal CornerRadius GeometryRadius;
        internal PathGeometry? AlternateGeometry;
        internal Rect AlternateGeometryRect;
        internal CornerRadius AlternateGeometryRadius;
        internal CssRoundedRectangleGeometry? CssGeometry;
        internal Rect CssGeometryRect;
        internal CssUsedBorderRadii CssGeometryRadii;
        internal CssRoundedRectangleGeometry? AlternateCssGeometry;
        internal Rect AlternateCssGeometryRect;
        internal CssUsedBorderRadii AlternateCssGeometryRadii;
        internal OutlineReliefGeometry? ReliefGeometry;
        internal OutlineReliefGeometry? ReliefImageGeometry;
        internal ImageBrush? ReliefImageBrush;
        internal OutlineStyle ReliefImageStyle;
        internal Color ReliefImageColor;
        internal double ReliefImageOpacity;
    }

    private static DashStyle? s_outlineDotStyle;

    internal override double GetExtraDirtyPadding() => Math.Max(CssTextInkPadding, Math.Max(Math.Max(CssColumnInkPadding, CssColumnBox?.InkPadding ?? 0), Math.Max(CssTableInkPadding, Math.Max(_outlineDirtyPadding, CssBorderImageInkPadding()))));

    private static void OnOutlinePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        var usedThickness = element.OutlineStyle == OutlineStyle.Auto ? 3 : element.OutlineThickness;
        var hasOutline = element.OutlineBrush is not null &&
                         usedThickness > 0 &&
                         element.OutlineStyle != OutlineStyle.None;
        element._hasOutline = hasOutline;

        if (hasOutline)
        {
            // Monotonic max: shrinking the ring must keep the old, larger dirty extent
            // registered or the previous ring leaves residue (a few px of over-
            // invalidation is the accepted cost, same trade as LiquidGlass).
            var padding = (int)Math.Ceiling(Math.Max(0.0, element.OutlineOffset + usedThickness));
            element._outlineDirtyPadding = Math.Max(element._outlineDirtyPadding, padding);
        }

        if (element._outlineRenderCache is { } cache &&
            (ReferenceEquals(e.Property, OutlineBrushProperty) ||
            ReferenceEquals(e.Property, OutlineThicknessProperty) ||
            ReferenceEquals(e.Property, OutlineStyleProperty)))
        {
            cache.Pen = null;
        }

        element.InvalidateVisual();
    }

    internal override void RenderOutlineCore(DrawingContext drawingContext)
    {
        if (!_hasOutline)
            return;

        if (CssTableLayout.DecorationBox(this) is not { } grid) { RenderOutlineBox(drawingContext, RenderSize); return; }
        drawingContext.PushTransform(new TranslateTransform(grid.X, grid.Y));
        try { RenderOutlineBox(drawingContext, grid.Size); }
        finally { drawingContext.Pop(); }
    }

    private void RenderOutlineBox(DrawingContext drawingContext, Size size)
    {
        if (!_hasOutline)
        {
            return;
        }

        var brush = OutlineBrush;
        var style = OutlineStyle;
        var thickness = style == OutlineStyle.Auto ? 3 : OutlineThickness;
        if (style == OutlineStyle.Auto && CssOutlineAutoColorProperties.IsAuto(this) &&
            GetEffectiveValueLayer(OutlineBrushProperty) is
                (DependencyValueStore.Layer.CssBase or DependencyValueStore.Layer.CssState))
            brush = TryFindResource("AccentBrush") as Brush ?? brush;
        if (brush is null || thickness <= 0 || style == OutlineStyle.None)
        {
            return;
        }

        if (size.Width <= 0 || size.Height <= 0)
        {
            return;
        }

        var outerExpand = Math.Max(OutlineOffset + thickness,
            thickness - Math.Min(size.Width, size.Height) / 2);
        if (style == OutlineStyle.Double)
        {
            // The two strokes and their gap each occupy one third of outline-width.
            // Both centerlines follow the same corner contour at their own offsets.
            var band = thickness / 3;
            DrawOutlineStroke(drawingContext, size, brush, band,
                outerExpand - band / 2, OutlineStyle.Solid);
            DrawOutlineStroke(drawingContext, size, brush, band,
                outerExpand - thickness + band / 2, OutlineStyle.Solid);
            return;
        }

        if (style is OutlineStyle.Groove or OutlineStyle.Ridge or
            OutlineStyle.Inset or OutlineStyle.Outset)
        {
            DrawReliefOutline(drawingContext, size, brush, thickness, style, outerExpand);
            return;
        }

        DrawOutlineStroke(drawingContext, size, brush, thickness,
            outerExpand - thickness / 2, style);
    }

    private void DrawOutlineStroke(DrawingContext drawingContext, Size size, Brush brush,
        double thickness, double expand, OutlineStyle style)
    {
        // Expand places this stroke's centreline outside the element rect.
        var rect = new Rect(-expand, -expand, size.Width + 2 * expand, size.Height + 2 * expand);
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        var cache = _outlineRenderCache ??= new OutlineRenderCache();
        var pen = GetOrCreateOutlinePen(cache, brush, thickness, style);
        if (CssBorderRadiusProperties.Get(this) is { } cssRadius)
        {
            var used = ExpandCssOutlineRadii(cssRadius.Resolve(size), expand, rect.Size);
            var geometry = GetOrCreateCssOutlineGeometry(cache, rect, used);
            // Both solid and dashed CSS outlines go through the same two-axis path. The native
            // rounded-rect stroke only accepts a single radius per corner and would silently turn
            // an ellipse back into the public CornerRadius's horizontal projection.
            drawingContext.DrawGeometry(null, pen, geometry);
            return;
        }

        var cornerRadius = Visual.GetCornerRadius(this);
        var outer = new CornerRadius(
            cornerRadius.TopLeft > 0 ? Math.Max(0, cornerRadius.TopLeft + expand) : 0,
            cornerRadius.TopRight > 0 ? Math.Max(0, cornerRadius.TopRight + expand) : 0,
            cornerRadius.BottomRight > 0 ? Math.Max(0, cornerRadius.BottomRight + expand) : 0,
            cornerRadius.BottomLeft > 0 ? Math.Max(0, cornerRadius.BottomLeft + expand) : 0);

        if (style is OutlineStyle.Solid or OutlineStyle.Auto)
        {
            drawingContext.DrawRoundedRectangle(null, pen, rect, outer);
        }
        else
        {
            // The native per-corner rounded-rect stroke ignores Pen.DashStyle; dashed
            // strokes must go through the geometry path's managed dashed stroking.
            var geometry = GetOrCreateOutlineGeometry(cache, rect, outer);
            drawingContext.DrawGeometry(null, pen, geometry);
        }
    }

    private static CssUsedBorderRadii ExpandCssOutlineRadii(
        CssUsedBorderRadii radii, double expand, Size outlineSize)
    {
        static Size Expand(Size radius, double amount) => new(
            radius.Width > 0 ? Math.Max(0, radius.Width + amount) : 0,
            radius.Height > 0 ? Math.Max(0, radius.Height + amount) : 0);
        return new CssUsedBorderRadii(
            Expand(radii.TopLeft, expand), Expand(radii.TopRight, expand),
            Expand(radii.BottomRight, expand), Expand(radii.BottomLeft, expand))
            .Normalize(outlineSize);
    }

    private static Pen GetOrCreateOutlinePen(OutlineRenderCache cache, Brush brush, double thickness, OutlineStyle style)
    {
        if (cache.Pen is { } cached &&
            ReferenceEquals(cache.PenBrush, brush) &&
            cache.PenThickness == thickness &&
            cache.PenStyle == style)
        {
            return cached;
        }

        var pen = new Pen(brush, thickness);
        switch (style)
        {
            case OutlineStyle.Dashed:
                pen.DashStyle = DashStyles.Dash;
                break;
            case OutlineStyle.Dotted:
                // DashStyles.Dot uses zero-length dashes that rely on round caps; the
                // managed dashed stroker draws butt segments, so use 1×thickness squares.
                pen.DashStyle = s_outlineDotStyle ??= CreateFrozenDotStyle();
                break;
        }

        cache.Pen = pen;
        cache.PenBrush = brush;
        cache.PenThickness = thickness;
        cache.PenStyle = style;
        return pen;
    }

    private static DashStyle CreateFrozenDotStyle()
    {
        var style = new DashStyle();
        style.Dashes.Add(1.0);
        style.Dashes.Add(2.0);
        if (style.CanFreeze)
        {
            style.Freeze();
        }

        return style;
    }

    private static PathGeometry GetOrCreateOutlineGeometry(OutlineRenderCache cache, Rect rect, CornerRadius cornerRadius)
    {
        if (cache.Geometry is { } cached &&
            cache.GeometryRect == rect &&
            cache.GeometryRadius == cornerRadius)
        {
            return cached;
        }
        if (cache.AlternateGeometry is { } alternate &&
            cache.AlternateGeometryRect == rect &&
            cache.AlternateGeometryRadius == cornerRadius)
        {
            return alternate;
        }

        var geometry = DrawingContext.CreateRoundedRectGeometry(rect, cornerRadius);
        if (geometry.CanFreeze)
        {
            geometry.Freeze();
        }

        cache.AlternateGeometry = cache.Geometry;
        cache.AlternateGeometryRect = cache.GeometryRect;
        cache.AlternateGeometryRadius = cache.GeometryRadius;
        cache.Geometry = geometry;
        cache.GeometryRect = rect;
        cache.GeometryRadius = cornerRadius;
        return geometry;
    }

    private static CssRoundedRectangleGeometry GetOrCreateCssOutlineGeometry(
        OutlineRenderCache cache, Rect rect, CssUsedBorderRadii radii)
    {
        if (cache.CssGeometry is { } cached &&
            cache.CssGeometryRect == rect &&
            cache.CssGeometryRadii == radii)
        {
            return cached;
        }
        if (cache.AlternateCssGeometry is { } alternate &&
            cache.AlternateCssGeometryRect == rect &&
            cache.AlternateCssGeometryRadii == radii)
        {
            return alternate;
        }

        var geometry = new CssRoundedRectangleGeometry(rect, radii);
        if (geometry.CanFreeze) geometry.Freeze();
        cache.AlternateCssGeometry = cache.CssGeometry;
        cache.AlternateCssGeometryRect = cache.CssGeometryRect;
        cache.AlternateCssGeometryRadii = cache.CssGeometryRadii;
        cache.CssGeometry = geometry;
        cache.CssGeometryRect = rect;
        cache.CssGeometryRadii = radii;
        return geometry;
    }
}
