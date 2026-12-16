using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.UI.Styling;
using static ControlAotSmoke;

internal static class InputRegressionAotSmoke
{
    internal static void Run()
    {
        _ = Application.Current ?? new Application();
        using var native = new RenderContext(RenderBackend.Software);
        DatePickerPlaceholder(native);
        SingleLineCaret();
        WrappedComposition(tracked: false);
        WrappedComposition(tracked: true);
        Console.WriteLine("INTERACTION PASS DatePicker placeholder paint and restoration, AutoCompleteBox space/grapheme hit testing, wrapped IME ranges and cancellation");
    }

    private static void DatePickerPlaceholder(RenderContext native)
    {
        var picker = new DatePicker
        {
            PlaceholderText = "hint text", Width = 300, Height = 96,
            FontFamily = new FontFamily("Georgia"), FontSize = 24
        };
        var root = Host(picker);
        Css.SetClass(picker, "input-regression");
        Css.SetStyle(root, "--bump:8px;");
        var sheet = CssStyleSheet.Parse(
            ".input-regression::placeholder{font-size:calc(1em + var(--bump));color:#b04440;text-transform:uppercase;}");
        Css.GetStyleSheets(root).Add(sheet);
        Settle(root);
        Check(picker.FindName("PART_TextBox") is DatePickerTextBox,
            "DatePicker default template did not create its text input");
        var capture = new Capture(); root.Render(capture);
        var hint = capture.Text.Where(item => item.Ink is SolidColorBrush brush &&
            brush.Color == Color.FromRgb(176, 68, 64)).ToArray();
        Check(string.Concat(hint.Select(item => item.Value)) == "HINT TEXT" && hint.All(item => item.Size == 32),
            "DatePicker template did not paint its owner's placeholder typography");
        Check(picker.FontSize == 24, "Placeholder typography changed the DatePicker font");

        var pixels = NativeControlRenderingSmoke.Capture(root, native, 300, 220);
        Check(Enumerable.Range(0, 300 * 220).Any(index => pixels[index * 4 + 2] > pixels[index * 4 + 1] + 40 &&
            pixels[index * 4 + 2] > pixels[index * 4] + 40), "DatePicker placeholder produced no colored native pixels");

        picker.Text = "2026/01/02"; Settle(root);
        capture = new Capture(); root.Render(capture);
        Check(capture.Text.All(item => item.Size != 32), "Entered DatePicker text inherited the hint font");
        picker.Text = string.Empty;
        Css.GetStyleSheets(root).Remove(sheet); Settle(root);
        capture = new Capture(); root.Render(capture);
        Check(capture.Text.Any(item => item.Value == "hint text" && item.Size == 24),
            "Removing placeholder CSS did not restore the DatePicker hint");
    }

    private static void SingleLineCaret()
    {
        const string source = "A e\u0301 😀";
        var input = new AutoCompleteBox
        {
            Text = source, Width = 300, Height = 96, FontSize = 20, FontFamily = new FontFamily("Georgia"),
            Background = null, BorderThickness = default, Padding = default
        };
        var root = Host(input);
        Css.SetStyle(input, "padding:0;border:0;text-emphasis:dot;");
        Settle(root);
        Check(input.GetRectFromCharacterIndex(2).X > input.GetRectFromCharacterIndex(1).X,
            "AutoCompleteBox collapsed the advance of a space");
        foreach (int boundary in StringInfo.ParseCombiningCharacters(source).Append(source.Length))
        {
            var caret = input.GetRectFromCharacterIndex(boundary);
            Check(((IImeSupport)input).TryGetImeCharacterIndex(
                new Point(caret.X + .01, caret.Y + caret.Height / 2), false, out int index) && index == boundary,
                $"AutoCompleteBox hit test missed source boundary {boundary}");
        }
        Check(input.Text == source, "AutoCompleteBox hit testing changed the source");
    }

    private static void WrappedComposition(bool tracked)
    {
        var input = new TextBox
        {
            Text = "ABCD", Width = 134, Height = 180, FontSize = 16, FontFamily = new FontFamily("Georgia"),
            TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top,
            Background = null, BorderThickness = default, Padding = default
        };
        var root = Host(input);
        Css.SetStyle(input, "padding:0;border:0;text-emphasis:'※' #146342;text-emphasis-position:over right;" +
            (tracked ? "letter-spacing:2px;" : ""));
        Settle(root);
        const string composition = "ordinary words fill more than one composition row";
        var ime = (IImeSupport)input;
        ime.OnImeCompositionStart();
        try
        {
            ime.OnImeCompositionUpdate(composition, 0);
            var anchor = input.GetRectFromCharacterIndex(0);
            var compositionCaret = ime.GetImeCaretRectangle();
            var contentHost = input.FindName("PART_ContentHost") as FrameworkElement;
            Check(contentHost is not null, "Wrapped composition did not use the default TextBox template");
            var viewportOrigin = contentHost!.TranslatePoint(Point.Zero, input);
            var viewport = new Rect(viewportOrigin.X, viewportOrigin.Y, contentHost.ActualWidth, contentHost.ActualHeight);
            string setup = FormattableString.Invariant(
                $"tracked={tracked}, backend={RenderContext.Current?.Backend}, font={input.FontFamily}/{input.FontSize:R}, size={input.ActualWidth:R}x{input.ActualHeight:R}, anchor={Box(anchor)}, caret={Box(compositionCaret)}, viewport={Box(viewport)}, scroll={input.HorizontalOffset:R},{input.VerticalOffset:R}");
            var tops = new List<double>();
            for (int offset = 0; offset < composition.Length;)
            {
                bool rangeFound = ime.TryGetImeTextRangeGeometry(offset, composition.Length - offset, true, out var range);
                Check(rangeFound &&
                    range.Start == offset && range.Length > 0 && range.Length <= composition.Length - offset,
                    $"Wrapped composition did not return a valid source fragment: {setup}, requested={offset}+{composition.Length - offset}, found={rangeFound}, returned={range.Start}+{range.Length}, rect={Box(range.Rectangle)}");
                var point = new Point(range.Rectangle.Left + .1, range.Rectangle.Top + range.Rectangle.Height / 2);
                Check(viewport.Contains(point),
                    $"Wrapped composition probe left the visible viewport: {setup}, range={range.Start}+{range.Length}, rect={Box(range.Rectangle)}");
                bool hitFound = ime.TryGetImeCharacterIndex(point, true, out int index);
                bool caretFound = ime.TryGetImeTextRangeGeometry(offset, 0, true, out var rangeCaret);
                string detail = FormattableString.Invariant(
                    $"tracked={tracked}, requested={offset}+{composition.Length - offset}, returned={range.Start}+{range.Length}, rect={Box(range.Rectangle)}, point={point.X:R},{point.Y:R}, hitFound={hitFound}, hit={index}, zeroRangeFound={caretFound}, zeroRange={Box(rangeCaret.Rectangle)}, text=[{composition.Substring(range.Start, range.Length)}]");
                Check(hitFound && index == range.Start,
                    "Wrapped composition range and hit test disagree: " + setup + "; " + detail);
                tops.Add(range.Rectangle.Top);
                offset += range.Length;
            }
            Check(tops.Distinct().Count() > 2, "Wrapped composition skipped its following visual rows");
            Check(Math.Abs(tops[0] - input.GetRectFromCharacterIndex(0).Y) < .02,
                "Wrapped composition lost the original caret row");
            var capture = new Capture(); root.Render(capture);
            Check(capture.Text.Count(item => item.Value == "※") == 4 + composition.Count(char.IsLetter),
                "Wrapped composition emphasis did not follow every source grapheme");
            Check(input.Text == "ABCD", "Provisional composition changed committed text");
        }
        finally { ime.OnImeCompositionEnd(null); }
        Check(input.Text == "ABCD", "Cancelling wrapped composition changed committed text");
    }

    private static string Box(Rect rectangle) => FormattableString.Invariant(
        $"({rectangle.X:R},{rectangle.Y:R},{rectangle.Width:R},{rectangle.Height:R})");

    private static StackPanel Host(Control input)
    {
        var root = new StackPanel { Width = 300, Height = 220, Background = Brushes.White };
        root.Children.Add(input);
        return root;
    }

    private static void Settle(FrameworkElement root)
    {
        for (int pass = 0; pass < 6; pass++) Layout(root);
    }

    private sealed class Capture : DrawingContextAdapter
    {
        internal readonly List<(string Value, double Size, Brush? Ink)> Text = [];
        public override void DrawText(FormattedText text, Point point) => Text.Add((text.Text, text.FontSize, text.Foreground));
        public override void DrawRectangle(Brush? brush, Pen? pen, Rect rect) { }
        public override void DrawGeometry(Brush? brush, Pen? pen, Geometry geometry) { }
        public override void DrawLine(Pen pen, Point start, Point end) { }
        public override void DrawRoundedRectangle(Brush? brush, Pen? pen, Rect rect, double x, double y) { }
        public override void DrawEllipse(Brush? brush, Pen? pen, Point center, double x, double y) { }
        public override void DrawImage(ImageSource image, Rect rect) { }
        public override void DrawBackdropEffect(Rect rect, IBackdropEffect effect, CornerRadius radius) { }
        public override void PushClip(Geometry geometry) { }
        public override void PushTransform(Transform transform) { }
        public override void PushOpacity(double opacity) { }
        public override void Pop() { }
        public override void Close() { }
    }
}
