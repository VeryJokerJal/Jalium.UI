using Jalium.UI;
using Jalium.UI.Interop;
using Jalium.UI.Media;

namespace Jalium.UI.Controls.Editor;

/// <summary>
/// Renders a minimap (code overview) at the right side of the editor.
/// Each line is rendered as a thin colored strip based on syntax highlighting.
/// </summary>
internal sealed class MinimapRenderer
{
    private const double MinimapWidth = 80;
    private const double MinimapLineHeight = 2;
    private const double MinimapCharWidth = 1.2;
    private const double MinViewportHeight = 4;
    private static readonly BackdropBlurEffect s_trackBackdropBlurEffect = new(10f);
    private readonly List<Rect> _lineStrips = [];
    private TextDocument? _stripDocument;
    private int _stripDocumentVersion;
    private Size _stripSize;

    /// <summary>
    /// Gets the width of the minimap.
    /// </summary>
    public double Width => MinimapWidth;

    /// <summary>
    /// Renders the minimap into the drawing context.
    /// </summary>
    public void Render(DrawingContext dc, TextDocument document, EditorView view,
        ISyntaxHighlighter? highlighter,
        double editorWidth, double editorHeight,
        Brush background, Brush foreground, Brush viewportBrush)
    {
        var minimapRect = GetMinimapRect(editorWidth, editorHeight);
        Render(dc, document, view, highlighter, minimapRect, background, foreground, viewportBrush);
    }

    public void Render(
        DrawingContext dc,
        TextDocument document,
        EditorView view,
        ISyntaxHighlighter? highlighter,
        Rect minimapRect,
        Brush background,
        Brush foreground,
        Brush viewportBrush)
    {
        if (minimapRect.IsEmpty || minimapRect.Width <= 0 || minimapRect.Height <= 0 || document.LineCount <= 0)
            return;

        // A solid track hides the backdrop during direct drawing.
        bool hasOpaqueTrack = background is SolidColorBrush
            { Color.A: byte.MaxValue, Opacity: >= 1, CssImageLayout: null }
            && dc is RenderTargetDrawingContext { CanSkipBackdropUnderOpaqueFill: true };
        if (!hasOpaqueTrack && s_trackBackdropBlurEffect.HasEffect)
            dc.DrawBackdropEffect(minimapRect, s_trackBackdropBlurEffect, new CornerRadius(0));

        dc.DrawRectangle(background, null, minimapRect);

        UpdateLineStrips(document, minimapRect.Size);
        foreach (var strip in _lineStrips)
        {
            dc.DrawRectangle(foreground, null,
                new Rect(minimapRect.X + strip.X, minimapRect.Y + strip.Y, strip.Width, strip.Height));
        }

        // The viewport indicator moves independently of the document preview.
        var viewportRect = GetViewportRect(document, view, minimapRect);
        if (!viewportRect.IsEmpty)
        {
            dc.DrawRectangle(viewportBrush, null, viewportRect);
        }
    }

    private void UpdateLineStrips(TextDocument document, Size size)
    {
        if (ReferenceEquals(_stripDocument, document) && _stripDocumentVersion == document.Version && _stripSize == size)
            return;

        _stripDocument = null;
        _lineStrips.Clear();
        double totalLines = document.LineCount;
        double lineScale = Math.Max(0.5, size.Height / totalLines);

        int step = totalLines > size.Height / MinimapLineHeight
            ? (int)Math.Ceiling(totalLines / (size.Height / MinimapLineHeight))
            : 1;

        for (int lineNum = 1; lineNum <= document.LineCount; lineNum += step)
        {
            double y = (lineNum - 1) * lineScale;
            if (y > size.Height) break;

            var lineText = document.GetLineText(lineNum);
            if (lineText.Length == 0) continue;

            // Simple rendering: draw a single colored line per source line
            int indent = 0;
            while (indent < lineText.Length && char.IsWhiteSpace(lineText[indent]))
                indent++;

            double x = indent * MinimapCharWidth;
            double width = Math.Max(2, Math.Min((lineText.Length - indent) * MinimapCharWidth, size.Width - x));
            _lineStrips.Add(new Rect(x, y, width, Math.Max(MinimapLineHeight, lineScale)));
        }

        _stripDocument = document;
        _stripDocumentVersion = document.Version;
        _stripSize = size;
    }

    public Rect GetMinimapRect(double editorWidth, double editorHeight, double rightInset = 0)
    {
        double clampedWidth = Math.Max(0, Math.Min(MinimapWidth, editorWidth));
        double x = Math.Max(0, editorWidth - rightInset - clampedWidth);
        return new Rect(x, 0, clampedWidth, Math.Max(0, editorHeight));
    }

    public Rect GetViewportRect(TextDocument document, EditorView view, Rect minimapRect)
    {
        if (minimapRect.IsEmpty || minimapRect.Height <= 0 || document.LineCount <= 0)
            return Rect.Empty;

        double maxOffset = GetMaxVerticalOffset(view);
        double extent = GetVerticalScrollExtent(view, maxOffset);
        double viewportHeight = Math.Max(0, view.ViewportHeight);

        if (extent <= 0 || viewportHeight <= 0)
            return Rect.Empty;

        double viewportHeightScaled = (viewportHeight / extent) * minimapRect.Height;
        double clampedHeight = Math.Clamp(viewportHeightScaled, MinViewportHeight, minimapRect.Height);
        double travel = Math.Max(0, minimapRect.Height - clampedHeight);
        double clampedTop = 0;
        if (travel > 0 && maxOffset > 0)
        {
            double normalizedOffset = Math.Clamp(view.VerticalOffset, 0, maxOffset) / maxOffset;
            clampedTop = normalizedOffset * travel;
        }

        return new Rect(
            minimapRect.X,
            minimapRect.Y + clampedTop,
            minimapRect.Width,
            clampedHeight);
    }

    public int GetLineFromPoint(double y, Rect minimapRect, EditorView view, TextDocument document)
    {
        if (minimapRect.IsEmpty || minimapRect.Height <= 0 || document.LineCount <= 0)
            return 1;

        double relative = Math.Clamp((y - minimapRect.Y) / minimapRect.Height, 0, 1);
        double targetAbsoluteY = relative * Math.Max(0, view.TotalContentHeight - 1);
        int line = view.GetLineNumberFromY(targetAbsoluteY - view.VerticalOffset);
        return Math.Clamp(line, 1, document.LineCount);
    }

    public double GetVerticalOffsetFromViewportTop(double viewportTopY, Rect minimapRect, EditorView view)
    {
        if (minimapRect.IsEmpty || minimapRect.Height <= 0)
            return 0;

        double maxOffset = GetMaxVerticalOffset(view);
        if (maxOffset <= 0)
            return 0;

        double extent = GetVerticalScrollExtent(view, maxOffset);
        double viewportHeight = Math.Max(0, view.ViewportHeight);
        double viewportHeightScaled = (viewportHeight / Math.Max(1, extent)) * minimapRect.Height;
        double clampedHeight = Math.Clamp(viewportHeightScaled, MinViewportHeight, minimapRect.Height);
        double travel = Math.Max(0, minimapRect.Height - clampedHeight);
        if (travel <= 0)
            return 0;

        double clampedTop = Math.Clamp(viewportTopY - minimapRect.Y, 0, travel);
        double relative = clampedTop / travel;
        return relative * maxOffset;
    }

    /// <summary>
    /// Gets the line number from a click position on the minimap.
    /// </summary>
    public int GetLineFromPoint(double y, double editorHeight, int totalLines)
    {
        if (editorHeight <= 0 || totalLines <= 0) return 1;
        int line = (int)(y / editorHeight * totalLines) + 1;
        return Math.Clamp(line, 1, totalLines);
    }

    private static double GetMaxVerticalOffset(EditorView view)
    {
        double contentHeight = Math.Max(0, view.TotalContentHeight);
        double viewportHeight = Math.Max(0, view.ViewportHeight);
        double lineHeight = Math.Max(1, view.LineHeight);

        // Keep minimap mapping consistent with EditControl scroll domain,
        // which allows the last line to move to the top of the viewport.
        double defaultMax = Math.Max(0, contentHeight - viewportHeight);
        double lastLineTopMax = Math.Max(0, contentHeight - lineHeight);
        return Math.Max(defaultMax, lastLineTopMax);
    }

    private static double GetVerticalScrollExtent(EditorView view, double maxOffset)
    {
        double contentHeight = Math.Max(0, view.TotalContentHeight);
        double viewportHeight = Math.Max(0, view.ViewportHeight);
        return Math.Max(contentHeight, maxOffset + viewportHeight);
    }
}
