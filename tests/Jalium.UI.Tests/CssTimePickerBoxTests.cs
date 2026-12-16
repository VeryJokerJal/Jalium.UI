using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.UI.Styling;

namespace Jalium.UI.Tests;

public class CssTimePickerBoxTests : IDisposable
{
    public CssTimePickerBoxTests() => ScrollBarTemplateTestHelper.Register();
    public void Dispose() => ScrollBarTemplateTestHelper.Reset();

    [Fact]
    public void CssBackground_UsesInputContentBoxBelowHeader()
    {
        var picker = DirectPicker();
        picker.Header = "A";
        Css.SetStyle(picker,
            "border:8px solid transparent;padding:4px;background-color:blue;" +
            "background-image:linear-gradient(to right,red,lime);" +
            "background-size:20px 10px;background-position:right bottom;" +
            "background-repeat:no-repeat;background-origin:content-box;" +
            "background-clip:content-box");
        CssBorderRadiusTests.Layout(picker, 80, 80);

        var pixels = CssBorderRadiusTests.Pixels(picker, 80, 80);
        var input = Assert.IsType<Border>(picker.FindName("PART_InputBorder"));
        var header = Assert.IsType<ContentPresenter>(picker.FindName("PART_Header"));
        var inputTop = ((Point)input.TransformToAncestor(picker)).Y;
        Assert.True(inputTop >= header.ActualHeight);
        Assert.Equal((byte)0, Channel(pixels, 10, (int)inputTop + 15, 3));
        Assert.Equal((byte)255, Channel(pixels, 30, (int)inputTop + 15, 0));
        Assert.True(Channel(pixels, 50, 63, 2) > 100);
        Assert.True(Channel(pixels, 65, 63, 1) > 100);
    }

    [Fact]
    public void CssBorder_PaintsDistinctSideColors()
    {
        var picker = DirectPicker();
        Css.SetStyle(picker, "border:8px solid; border-color:red green blue yellow");
        CssBorderRadiusTests.Layout(picker, 80, 60);

        var pixels = CssBorderRadiusTests.Pixels(picker, 80, 60);
        Assert.Equal((byte)255, Channel(pixels, 40, 4, 2));
        Assert.Equal((byte)128, Channel(pixels, 76, 30, 1));
        Assert.Equal((byte)255, Channel(pixels, 40, 56, 0));
        Assert.Equal((byte)255, Channel(pixels, 4, 30, 1));
    }

    [Fact]
    public void CssEdges_InsetClockGlyphWithoutMovingHeaderIntoInput()
    {
        var picker = DirectPicker();
        picker.Header = "A";
        picker.Foreground = Brushes.Red;
        Css.SetStyle(picker, "border:8px solid transparent;padding:4px");
        CssBorderRadiusTests.Layout(picker, 80, 80);

        var header = Assert.IsType<ContentPresenter>(picker.FindName("PART_Header"));
        Assert.Equal(new Point(0, 0), (Point)header.TransformToAncestor(picker));
        var input = Assert.IsType<Border>(picker.FindName("PART_InputBorder"));
        Assert.Equal(new Thickness(8), input.BorderThickness);
        Assert.Equal(new Thickness(4), input.Padding);
        var glyph = ClockRect(picker);
        Assert.Equal(48, glyph.X);
        Assert.Equal(16, glyph.Width);
        Assert.True(glyph.Y >= ((Point)input.TransformToAncestor(picker)).Y + 12);
        Assert.True(glyph.Bottom <= 68);
    }

    [Fact]
    public void NativeBackgroundAndBorderBrush_KeepPriority()
    {
        var picker = DirectPicker();
        picker.Background = Brushes.Lime;
        picker.BorderBrush = Brushes.Lime;
        Css.SetStyle(picker,
            "background-color:blue;background-clip:content-box;" +
            "border:8px solid; border-color:red blue yellow white;padding:4px");
        CssBorderRadiusTests.Layout(picker, 80, 60);

        var pixels = CssBorderRadiusTests.Pixels(picker, 80, 60);
        Assert.Equal((byte)255, Channel(pixels, 10, 30, 1));
        Assert.Equal((byte)0, Channel(pixels, 10, 30, 0));
        Assert.Equal((byte)255, Channel(pixels, 40, 4, 1));
        Assert.Equal((byte)0, Channel(pixels, 40, 4, 2));
    }

    [Fact]
    public void RemovingCssEdges_RestoresNativeClockButtonPosition()
    {
        var picker = DirectPicker();
        CssBorderRadiusTests.Layout(picker, 80, 60);
        var original = ClockRect(picker);
        Css.SetStyle(picker, "border:8px solid transparent;padding:4px");
        CssBorderRadiusTests.Layout(picker, 80, 60);
        Assert.Equal(48, ClockRect(picker).X);

        Css.SetStyle(picker, string.Empty);
        CssBorderRadiusTests.Layout(picker, 80, 60);
        Assert.Equal(original, ClockRect(picker));
    }

    private static TimePicker DirectPicker() => new()
    {
        Foreground = Brushes.Transparent,
        PlaceholderText = string.Empty,
        MinWidth = 0,
        MinHeight = 0,
        CornerRadius = new CornerRadius(0),
    };

    private static Rect ClockRect(TimePicker picker)
    {
        var input = Assert.IsType<Border>(picker.FindName("PART_InputBorder"));
        var grid = Assert.IsType<Grid>(input.Child);
        var glyph = Assert.Single(grid.Children.OfType<Jalium.UI.Shapes.Path>());
        return new Rect((Point)glyph.TransformToAncestor(picker), glyph.RenderSize);
    }

    private sealed class TextOriginContext : DrawingContextAdapter
    {
        internal List<(string Text, Point Origin)> Texts { get; } = [];

        public override void DrawText(FormattedText formattedText, Point origin)
            => Texts.Add((formattedText.Text, origin));
        public override void DrawLine(Pen pen, Point point0, Point point1) { }
        public override void DrawRectangle(Brush? brush, Pen? pen, Rect rectangle) { }
        public override void DrawRoundedRectangle(Brush? brush, Pen? pen, Rect rectangle, double radiusX, double radiusY) { }
        public override void DrawEllipse(Brush? brush, Pen? pen, Point center, double radiusX, double radiusY) { }
        public override void DrawGeometry(Brush? brush, Pen? pen, Geometry geometry) { }
        public override void DrawImage(ImageSource imageSource, Rect rectangle) { }
        public override void DrawBackdropEffect(Rect rectangle, IBackdropEffect effect, CornerRadius cornerRadius) { }
        public override void PushTransform(Transform transform) { }
        public override void PushClip(Geometry clipGeometry) { }
        public override void PushOpacity(double opacity) { }
        public override void Pop() { }
        public override void Close() { }
    }

    private static byte Channel(byte[] pixels, int x, int y, int channel)
        => pixels[(y * 80 + x) * 4 + channel];
}
