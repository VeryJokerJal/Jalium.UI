using Jalium.UI.Media;
using Jalium.UI.Styling;

namespace Jalium.UI.Controls;

public partial class Border
{
    internal override bool RendersBackdropEffectInOnRender => true;

    private CssRadiusGeometryCache? _cssRadiusGeometry;
    private CssRoundedRectangleGeometry? _cssOverflowClipGeometry;

    private sealed class CssRadiusGeometryCache(
        (Rect Bounds, CssUsedBorderRadii Radii, Thickness Border, ClipEdges Edges) key,
        CssRoundedRectangleGeometry outer,
        CssRoundedRectangleGeometry inner)
    {
        public (Rect Bounds, CssUsedBorderRadii Radii, Thickness Border, ClipEdges Edges) Key = key;
        public CssRoundedRectangleGeometry Outer = outer;
        public CssRoundedRectangleGeometry Inner = inner;
        public PathGeometry? Stroke;
    }

    private bool TryGetCssRadius(out CssUsedBorderRadii radii)
    {
        if (CssTableLayout.CollapsedDecoration(this)) { radii = default; return true; }
        // LiquidGlass and nonstandard native shapes keep their own contour.
        if (Shape == BorderShape.RoundedRectangle && !LiquidGlass &&
            CssBorderRadiusProperties.Get(this) is { } value)
        {
            radii = value.Resolve(RenderSize);
            return true;
        }
        radii = default;
        return false;
    }

    // CSS overflow clips descendants at the padding edge; its background still
    // paints under a translucent border. The native WPF path continues clipping itself.
    internal override bool LayoutClipIncludesSelf => Clip is not null ||
        !CssOverflowProperties.TryGetActiveClipMargin(this, out _) && !TryGetCssRadius(out _);

    private CssRadiusGeometryCache GetCssRadiusGeometry(CssUsedBorderRadii radii)
    {
        var bounds = new Rect(RenderSize);
        var border = GetSnappedBorderThickness();
        var edges = CssBorderRadiusProperties.EffectiveClip(this).Edges;
        var key = (bounds, radii, border, edges);
        var cache = _cssRadiusGeometry;
        if (cache is not null && cache.Key == key) return cache;

        var outer = new CssRoundedRectangleGeometry(bounds, radii);
        outer.Freeze();
        var innerBounds = GetInnerRect(bounds, border);
        var inner = new CssRoundedRectangleGeometry(ExpandBoundsClip(innerBounds, edges),
            radii.Inset(border).Mask(edges), edges, innerBounds);
        inner.Freeze();

        if (cache is null)
            return _cssRadiusGeometry = new CssRadiusGeometryCache(key, outer, inner);

        cache.Key = key;
        cache.Outer = outer;
        cache.Inner = inner;
        cache.Stroke = null;
        return cache;
    }

    private CssRoundedRectangleGeometry GetCssOuterGeometry(CssUsedBorderRadii radii)
        => GetCssRadiusGeometry(radii).Outer;

    private Geometry? GetCssRadiusClip(CssUsedBorderRadii radii)
    {
        if (Clip is not null) return Clip;
        var clip = CssBorderRadiusProperties.EffectiveClip(this);
        if (!clip.Enabled || clip.Edges == ClipEdges.None) return null;
        if (CssOverflowProperties.TryGetActiveClipMargin(this, out var margin))
            return GetCssOverflowClip(margin, radii);
        return GetCssRadiusGeometry(radii).Inner;
    }

    private Geometry GetCssOverflowClip(CssOverflowClipMargin margin, CssUsedBorderRadii radii)
    {
        var reference = margin.Apply(new Rect(RenderSize), GetSnappedBorderThickness(), Padding, out var outsets);
        var edges = ClipToBoundsEdges;
        var expanded = ExpandBoundsClip(reference, edges);
        var adjusted = radii.Offset(outsets, reference.Size).Mask(edges);
        if (_cssOverflowClipGeometry is { } cached && cached.Rect == expanded &&
            cached.Radii == adjusted && cached.ClipEdges == edges && cached.ClipReferenceRect == reference)
            return cached;
        var geometry = new CssRoundedRectangleGeometry(expanded, adjusted, edges, reference);
        geometry.Freeze();
        return _cssOverflowClipGeometry = geometry;
    }

    private void DrawCssRadiusBorder(DrawingContext dc, CssUsedBorderRadii radii)
    {
        if (BorderBrush is null) return;
        var border = GetSnappedBorderThickness();
        if (border.Left <= 0 && border.Top <= 0 && border.Right <= 0 && border.Bottom <= 0) return;
        dc.DrawGeometry(BorderBrush, null, GetCssBorderGeometry(radii));
    }

    private PathGeometry GetCssBorderGeometry(CssUsedBorderRadii radii)
    {
        var cache = GetCssRadiusGeometry(radii);
        if (cache.Stroke is null)
        {
            var (bounds, _, border, _) = cache.Key;
            var ring = new PathGeometry { FillRule = FillRule.EvenOdd };
            if (bounds.Width > 0 && bounds.Height > 0)
            {
                ring.Figures.Add(CssRoundedRectangleGeometry.Figure(bounds, radii));
                var inner = GetInnerRect(bounds, border);
                if (inner.Width > 0 && inner.Height > 0)
                    foreach (var figure in new CssRoundedRectangleGeometry(inner, radii.Inset(border)).Path.Figures)
                        ring.Figures.Add(figure);
            }
            ring.Freeze();
            cache.Stroke = ring;
        }
        return cache.Stroke;
    }

    protected override HitTestResult? HitTestCore(Point point)
    {
        var result = base.HitTestCore(point);
        // The shared inline formatter already tested each rounded fragment.
        // Its envelope includes gaps occupied by other sources on those lines.
        if (IsCssInlineFrame) return result;
        if (!TryGetCssRadius(out var radii)) return result;
        if (result is not null && !ReferenceEquals(result.VisualHit, this)) return result;
        if (CssPointerEventsProperties.Effective(this) == CssPointerEventsMode.None) return null;
        var local = new Point(point.X - VisualBounds.X, point.Y - VisualBounds.Y);
        if (Visibility != Visibility.Visible || !IsHitTestVisible ||
            !GetCssOuterGeometry(radii).FillContains(local) || Clip is { } clip && !clip.FillContains(local)) return null;
        return result ?? HitTestResult.GetReusable(this);
    }
}
