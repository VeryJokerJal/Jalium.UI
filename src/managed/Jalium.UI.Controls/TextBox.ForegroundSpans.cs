using Jalium.UI.Interop;
using Jalium.UI.Media;

namespace Jalium.UI.Controls;

public partial class TextBox
{
    /// <summary>Returns optional non-overlapping UTF-16 foreground ranges relative to the rendered source line.</summary>
    /// <remarks>These paint ranges leave wrapping, caret positions and the document unchanged.</remarks>
    protected virtual IReadOnlyList<(int Start, int Length, Brush Foreground)>? GetLineForegroundSpans(int startIndex, int length) => null;

    private static void DrawPlainText(DrawingContext context, FormattedText text, Point origin) => context.DrawText(text, origin);

    private static void DrawLineForegrounds(DrawingContext context, FormattedText text, Point origin,
        IReadOnlyList<(int Start, int Length, Brush Foreground)> foregrounds,
        Action<DrawingContext, FormattedText, Point> draw, MacOSAlignedTextLayout? aligned,
        double lineWidth, double lineHeight)
    {
        var spans = foregrounds.Where(span => span.Start >= 0 && span.Length > 0 && span.Start <= text.Text.Length - span.Length)
            .OrderBy(span => span.Start).ToArray();
        if (spans.Length == 0)
        {
            draw(context, text, origin);
            return;
        }

        var backend = RenderContext.Current?.Backend;
        if (backend == RenderBackend.Metal || !OperatingSystem.IsWindows() && backend is (RenderBackend.Software or RenderBackend.Vulkan))
        {
            // Paint the full shaped line for each color, retaining its advances, wrap and bidi layout.
            var plain = new List<uint>();
            var cursor = 0;
            foreach (var span in spans)
            {
                AddVisible(plain, cursor, span.Start - cursor);
                cursor = span.Start + span.Length;
            }
            AddVisible(plain, cursor, text.Text.Length - cursor);
            DrawMasked(text.Foreground, plain);

            foreach (var group in spans.GroupBy(span => span.Foreground))
            {
                var ink = new List<uint>();
                foreach (var span in group)
                    AddVisible(ink, span.Start, span.Length);
                DrawMasked(group.Key, ink);
            }
            return;
        }

        // DirectWrite exposes layout hit tests on targets without a source glyph mask.
        // Color the shaped layout through those hit regions, as with selection paint.
        var width = (float)Math.Min(text.MaxTextWidth, 10000);
        var layers = spans.GroupBy(span => span.Foreground).Select(group => (Brush: group.Key,
            Regions: group.SelectMany(span => PaintRegions(span.Start, span.Length)).ToArray()))
            .Where(layer => layer.Regions.Length > 0).ToArray();
        if (layers.Length == 0)
        {
            draw(context, text, origin);
            return;
        }

        var extent = new RectangleGeometry(new Rect(origin.X - text.FontSize, origin.Y - text.FontSize,
            Math.Max(lineWidth, width) + 2 * text.FontSize, lineHeight + 2 * text.FontSize));
        var colored = CssSelectionPainter.Area(layers.SelectMany(layer => layer.Regions));
        DrawClipped(text.Foreground, new CombinedGeometry(GeometryCombineMode.Exclude, extent, colored));
        foreach (var layer in layers)
            DrawClipped(layer.Brush, CssSelectionPainter.Area(layer.Regions));

        void AddVisible(List<uint> ranges, int start, int length)
        {
            if (length <= 0) return;
            if (text.GlyphVisibility == 0)
            {
                ranges.Add((uint)start);
                ranges.Add((uint)length);
                return;
            }
            ranges.AddRange(CssInputTextEmphasis.VisibleRanges(text, (uint)start, (uint)length));
        }

        void DrawMasked(Brush? brush, List<uint> ranges)
        {
            // The native draw accepts up to 4096 range pairs per pass.
            const int coordinatesPerPass = 8192;
            for (var index = 0; index < ranges.Count; index += coordinatesPerPass)
            {
                var snapshot = text.CreatePaintSnapshot(brush);
                snapshot.GlyphVisibility = 1;
                snapshot.GlyphRanges = ranges.GetRange(index, Math.Min(coordinatesPerPass, ranges.Count - index)).ToArray();
                draw(context, snapshot, origin);
            }
        }

        void DrawClipped(Brush? brush, Geometry clip)
        {
            var snapshot = text.CreatePaintSnapshot(brush);
            snapshot.GlyphVisibility = 0;
            snapshot.GlyphRanges = null;
            context.PushClip(clip);
            try { draw(context, snapshot, origin); }
            finally { context.Pop(); }
        }

        IEnumerable<Rect> PaintRegions(int start, int length)
        {
            if (aligned?.Selection(start, length) is { } fragments)
            {
                foreach (var fragment in fragments)
                    yield return new Rect(origin.X + fragment.X, origin.Y + fragment.Y, fragment.Width, fragment.Height);
                yield break;
            }

            if (!Hit(start, false, out var first) || !Hit(start + length - 1, true, out var last))
                yield break;
            var height = Math.Max(1, first.CaretHeight);
            if (Math.Abs(first.CaretY - last.CaretY) < 0.5)
            {
                var left = Math.Min(first.CaretX, last.CaretX);
                yield return new Rect(origin.X + left, origin.Y + first.CaretY, Math.Abs(last.CaretX - first.CaretX), height);
                yield break;
            }

            yield return new Rect(origin.X + first.CaretX, origin.Y + first.CaretY, Math.Max(0, width - first.CaretX), height);
            for (var y = first.CaretY + height; y < last.CaretY - 0.5; y += height)
                yield return new Rect(origin.X, origin.Y + y, width, height);
            yield return new Rect(origin.X, origin.Y + last.CaretY, Math.Max(0, last.CaretX), Math.Max(1, last.CaretHeight));
        }

        bool Hit(int index, bool trailing, out TextHitTestResult result) => TextMeasurement.HitTestTextPositionWrapped(
            text.Text, text.FontFamily, text.FontSize, text.FontWeight, text.FontStyle, width, (uint)index, trailing, out result);
    }
}
