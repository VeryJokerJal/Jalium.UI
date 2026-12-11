using Jalium.UI.Media;

namespace Jalium.UI.Controls.DevTools;

/// <summary>Vector symbols used in the developer tools.</summary>
public enum DevToolsIconKind
{
    None,
    Inspect,
    Layout,
    Pulse,
    Link,
    Layers,
    Chart,
    Accessibility,
    Ruler,
    Terminal,
    Record,
    Stop,
    Reset,
    Refresh,
    StackTrace,
    Sort,
    Reveal,
    Expand,
    Collapse,
    Copy,
    Delete,
    Undo,
    Check,
    Filter,
    Clear,
    Run,
    ChevronRight,
    ChevronDown,
    Wrap,
    Tree,
    List,
    Grid,
    Clock,
    Code,
    Folder,
    Focus,
    Eyedropper,
    Region,
    Window,
    Text,
    Image,
    Element,
    File,
    Download,
    Maximize,
}

/// <summary>Draws DevTools symbols with round strokes on a shared 16 DIP canvas.</summary>
public sealed class DevToolsIcon : IconElement
{
    private const double CanvasSize = 16;
    private const double StrokeWidth = 1.35;

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(DevToolsIconKind), typeof(DevToolsIcon),
        new FrameworkPropertyMetadata(DevToolsIconKind.None, FrameworkPropertyMetadataOptions.AffectsRender));

    public DevToolsIconKind Kind { get => (DevToolsIconKind)GetValue(KindProperty)!; set => SetValue(KindProperty, value); }

    public DevToolsIcon()
    {
        IsHitTestVisible = false;
    }

    protected override Size MeasureOverride(Size availableSize) => new(
        Math.Min(double.IsNaN(Width) ? CanvasSize : Width, availableSize.Width),
        Math.Min(double.IsNaN(Height) ? CanvasSize : Height, availableSize.Height));

    protected override void OnRender(DrawingContext drawingContext)
    {
        double size = Math.Min(RenderSize.Width, RenderSize.Height);
        if (size <= 0 || !s_symbols.TryGetValue(Kind, out var symbol))
            return;

        Brush brush = GetEffectiveForeground();
        double scale = size / CanvasSize;
        var fit = new Matrix(scale, 0, 0, scale, (RenderSize.Width - size) / 2, (RenderSize.Height - size) / 2);
        drawingContext.PushTransform(new MatrixTransform(fit));
        try
        {
            if (symbol.Outline is { } outline)
            {
                var pen = new Pen(brush, StrokeWidth)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round,
                };
                drawingContext.DrawGeometry(null, pen, outline);
            }

            if (symbol.Fill is { } fill)
                drawingContext.DrawGeometry(brush, null, fill);
        }
        finally
        {
            drawingContext.Pop();
        }
    }

    private readonly record struct SymbolGeometry(Geometry? Outline, Geometry? Fill);

    private static SymbolGeometry Outline(string outline, string? fill = null) =>
        new(ParseGeometry(outline), fill is null ? null : ParseGeometry(fill));

    private static SymbolGeometry Fill(string fill) => new(null, ParseGeometry(fill));

    private static Geometry ParseGeometry(string data)
    {
        Geometry geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    private static readonly Dictionary<DevToolsIconKind, SymbolGeometry> s_symbols = new()
    {
        [DevToolsIconKind.Inspect] = Outline("M2.5 6 V3.5 Q2.5 2.5 3.5 2.5 H6 M10 2.5 H12.5 Q13.5 2.5 13.5 3.5 V6 M2.5 10 V12.5 Q2.5 13.5 3.5 13.5 H6 M7 6.5 L13.75 10 L10.6 10.7 L9.2 14 Z"),
        [DevToolsIconKind.Layout] = Outline("M3.5 2.75 H12.5 Q14 2.75 14 4.25 V11.75 Q14 13.25 12.5 13.25 H3.5 Q2 13.25 2 11.75 V4.25 Q2 2.75 3.5 2.75 Z M6.25 3 V13 M6.5 7 H13.5"),
        [DevToolsIconKind.Pulse] = Outline("M1.75 8 H4.5 L6.4 3.25 L9.05 12.75 L10.95 8 H14.25"),
        [DevToolsIconKind.Link] = Outline("M6.35 9.65 L9.65 6.35 M6.1 6.35 L4.35 8.1 A2.5 2.5 0 0 0 7.9 11.65 L9.65 9.9 M6.35 6.1 L8.1 4.35 A2.5 2.5 0 0 1 11.65 7.9 L9.9 9.65"),
        [DevToolsIconKind.Layers] = Outline("M2.05 5.6 L8 2.35 L13.95 5.6 L8 8.85 Z M2.15 8.55 L8 11.75 L13.85 8.55 M2.15 11.4 L8 14.6 L13.85 11.4"),
        [DevToolsIconKind.Chart] = Outline("M2.5 2.5 V12.5 Q2.5 13.5 3.5 13.5 H13.5 M5 10 L7.75 7 L10 8.75 L13.25 4"),
        [DevToolsIconKind.Accessibility] = Outline("M8 5.3 A1.45 1.45 0 1 0 8 2.4 A1.45 1.45 0 1 0 8 5.3 Z M2.75 6.25 L8 7.5 L13.25 6.25 M8 7.5 V9.75 M8 9.75 L5.05 13.6 M8 9.75 L10.95 13.6"),
        [DevToolsIconKind.Ruler] = Outline("M2.1 10.3 L10.3 2.1 L13.9 5.7 L5.7 13.9 Z M5.45 6.95 L7 8.5 M7.65 4.75 L9.2 6.3 M3.25 9.15 L4.8 10.7"),
        [DevToolsIconKind.Terminal] = Outline("M3.25 3.25 H12.75 Q14 3.25 14 4.5 V11.5 Q14 12.75 12.75 12.75 H3.25 Q2 12.75 2 11.5 V4.5 Q2 3.25 3.25 3.25 Z M5 6.4 L6.7 8 L5 9.6 M8.6 9.6 H11"),
        [DevToolsIconKind.Record] = Outline("M8 2.7 A5.3 5.3 0 1 1 8 13.3 A5.3 5.3 0 1 1 8 2.7 Z",
            "M8 5.6 A2.4 2.4 0 1 1 8 10.4 A2.4 2.4 0 1 1 8 5.6 Z"),
        [DevToolsIconKind.Stop] = Fill("M5.1 4 H10.9 Q12 4 12 5.1 V10.9 Q12 12 10.9 12 H5.1 Q4 12 4 10.9 V5.1 Q4 4 5.1 4 Z"),
        [DevToolsIconKind.Reset] = Outline("M3 3.25 V7 H6.75 M3.25 7 A5 5 0 1 1 4.8 12 M8 5.8 V8.3 L10 9.15"),
        [DevToolsIconKind.Refresh] = Outline("M13.2 3.4 V6.7 H9.9 M13.05 6.7 A5.25 5.25 0 1 0 13.05 9.55"),
        [DevToolsIconKind.StackTrace] = Outline("M3 3.4 H13 M5.5 6.5 H13 M5.5 9.5 H13 M5.5 12.6 H13 M3 3.4 V12.6"),
        [DevToolsIconKind.Sort] = Outline("M4.5 2.75 V13.25 M2.2 10.9 L4.5 13.25 L6.8 10.9 M7.8 4 H13.8 M7.8 7.3 H12.15 M7.8 10.6 H10.5"),
        [DevToolsIconKind.Reveal] = Outline("M8.25 3 H13 V7.75 M13 3 L7.1 8.9 M6.4 3.7 H4.25 Q3 3.7 3 4.95 V11.75 Q3 13 4.25 13 H11.05 Q12.3 13 12.3 11.75 V9.6"),
        [DevToolsIconKind.Expand] = Outline("M4.8 5.65 L8 2.5 L11.2 5.65 M4.8 10.35 L8 13.5 L11.2 10.35"),
        [DevToolsIconKind.Collapse] = Outline("M4.8 3 L8 6.15 L11.2 3 M4.8 13 L8 9.85 L11.2 13"),
        [DevToolsIconKind.Copy] = Outline("M6 5.25 H11.75 Q13 5.25 13 6.5 V12.25 Q13 13.5 11.75 13.5 H6 Q4.75 13.5 4.75 12.25 V6.5 Q4.75 5.25 6 5.25 Z M10.6 2.5 H4 Q2.75 2.5 2.75 3.75 V10.25"),
        [DevToolsIconKind.Delete] = Outline("M2.8 4.55 H13.2 M6 4.55 V3.65 Q6 2.75 6.9 2.75 H9.1 Q10 2.75 10 3.65 V4.55 M4.25 4.7 L4.9 12.25 Q5.05 13.25 6.05 13.25 H9.95 Q10.95 13.25 11.1 12.25 L11.75 4.7 M6.7 7.1 V10.8 M9.3 7.1 V10.8"),
        [DevToolsIconKind.Undo] = Outline("M6.25 3.4 L2.8 6.85 L6.25 10.3 M3 6.85 H9.1 Q13 6.85 13 10.45 V12"),
        [DevToolsIconKind.Check] = Outline("M3.25 8.2 L6.3 11.25 L12.75 4.8"),
        [DevToolsIconKind.Filter] = Outline("M2.75 3.5 H13.25 L9.5 8.15 V11.8 L6.5 13.05 V8.15 Z"),
        [DevToolsIconKind.Clear] = Outline("M3.2 3.75 H12.8 M3.2 7.7 H9 M3.2 11.7 H7 M10 10 L13.7 13.7 M13.7 10 L10 13.7"),
        [DevToolsIconKind.Run] = Fill("M5 3.1 Q4.35 2.75 4.35 3.5 V12.5 Q4.35 13.25 5 12.9 L12.65 8.5 Q13.45 8 12.65 7.5 Z"),
        [DevToolsIconKind.ChevronRight] = Outline("M6 4 L10 8 L6 12"),
        [DevToolsIconKind.ChevronDown] = Outline("M4 6 L8 10 L12 6"),
        [DevToolsIconKind.Wrap] = Outline("M2.8 3.6 H13.2 M2.8 7.8 H10.6 Q13.1 7.8 13.1 10 Q13.1 12.2 10.6 12.2 H7 M9.15 10.05 L7 12.2 L9.15 14.35 M2.8 12.2 H4.3"),
        [DevToolsIconKind.Tree] = Outline("M3.25 2.75 V11.9 H7 M3.25 6 H7 M7.2 4.25 H12.75 V7.75 H7.2 Z M7.2 10.15 H12.75 V13.65 H7.2 Z"),
        [DevToolsIconKind.List] = Outline("M6.1 4.25 H13.25 M6.1 8 H13.25 M6.1 11.75 H13.25 M2.9 4.25 H3.2 M2.9 8 H3.2 M2.9 11.75 H3.2"),
        [DevToolsIconKind.Grid] = Outline("M3.5 2.75 H12.5 Q13.25 2.75 13.25 3.5 V12.5 Q13.25 13.25 12.5 13.25 H3.5 Q2.75 13.25 2.75 12.5 V3.5 Q2.75 2.75 3.5 2.75 Z M3 8 H13 M8 3 V13"),
        [DevToolsIconKind.Clock] = Outline("M8 2.5 A5.5 5.5 0 1 1 8 13.5 A5.5 5.5 0 1 1 8 2.5 Z M8 5.2 V8 L10 9.15"),
        [DevToolsIconKind.Code] = Outline("M5.05 5.25 L2.35 8 L5.05 10.75 M10.95 5.25 L13.65 8 L10.95 10.75 M9.25 3.7 L6.75 12.3"),
        [DevToolsIconKind.Folder] = Outline("M2.1 5.4 V11.75 Q2.1 13 3.35 13 H12.65 Q13.9 13 13.9 11.75 V6.75 Q13.9 5.5 12.65 5.5 H8.1 L6.55 3.5 H3.35 Q2.1 3.5 2.1 4.75 Z M2.5 7.55 H13.5"),
        [DevToolsIconKind.Focus] = Outline("M2.75 6 V3.25 Q2.75 2.75 3.25 2.75 H6 M10 2.75 H12.75 Q13.25 2.75 13.25 3.25 V6 M2.75 10 V12.75 Q2.75 13.25 3.25 13.25 H6 M10 13.25 H12.75 Q13.25 13.25 13.25 12.75 V10 M8 6 V10 M6 8 H10"),
        [DevToolsIconKind.Eyedropper] = Outline("M7.4 5.35 L10.65 8.6 M12 7.3 L13 6.3 A2.33 2.33 0 0 0 9.7 3 L8.7 4 M8.1 6.05 L3.65 10.5 L3.25 12.75 L5.5 12.35 L9.95 7.9"),
        [DevToolsIconKind.Region] = Outline("M2.75 6 V2.75 H6 M10 2.75 H13.25 V6 M13.25 10 V13.25 H10 M6 13.25 H2.75 V10 M6.3 6.3 H9.7 V9.7 H6.3 Z"),
        [DevToolsIconKind.Window] = Outline("M3.5 2.75 H12.5 Q14 2.75 14 4.25 V11.75 Q14 13.25 12.5 13.25 H3.5 Q2 13.25 2 11.75 V4.25 Q2 2.75 3.5 2.75 Z M2.5 6.25 H13.5 M4.25 4.5 H4.65"),
        [DevToolsIconKind.Text] = Outline("M3.5 5 V3.5 H12.5 V5 M8 3.5 V12.5 M6 12.5 H10"),
        [DevToolsIconKind.Image] = Outline("M3.3 3 H12.7 Q13.8 3 13.8 4.1 V11.9 Q13.8 13 12.7 13 H3.3 Q2.2 13 2.2 11.9 V4.1 Q2.2 3 3.3 3 Z M2.5 11 L5.7 8.3 L8 10.2 L10.25 7.8 L13.5 10.7 M6.05 5.75 H6.4"),
        [DevToolsIconKind.Element] = Outline("M8 2.6 L12.95 5.45 V10.55 L8 13.4 L3.05 10.55 V5.45 Z M3.05 5.45 L8 8.3 L12.95 5.45 M8 8.3 V13.4"),
        [DevToolsIconKind.File] = Outline("M5.1 2.5 H9.3 L12 5.2 V12.4 Q12 13.5 10.9 13.5 H5.1 Q4 13.5 4 12.4 V3.6 Q4 2.5 5.1 2.5 Z M9.3 2.9 V5.5 H11.6 M6.3 8 H9.7 M6.3 10.5 H9.7"),
        [DevToolsIconKind.Download] = Outline("M8 2.75 V10 M5.2 7.35 L8 10.15 L10.8 7.35 M3 10.6 V12 Q3 13.2 4.2 13.2 H11.8 Q13 13.2 13 12 V10.6"),
        [DevToolsIconKind.Maximize] = Outline("M2.75 6 V2.75 H6 M10 2.75 H13.25 V6 M13.25 10 V13.25 H10 M6 13.25 H2.75 V10"),
    };
}
