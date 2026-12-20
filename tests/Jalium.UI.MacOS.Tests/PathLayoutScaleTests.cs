using Jalium.UI.Controls;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.UI.Media.Rendering;
using ShapePath = Jalium.UI.Shapes.Path;

namespace Jalium.UI.Tests;

public sealed partial class CssTransformOriginTests
{
    [Fact]
    public void PathLayoutScalePreservesLocalSizeAndHitTesting()
    {
        var root = new Canvas();
        var scale = new ScaleTransform(2, 3);
        var child = new Border { Width = 40, Height = 20, Background = Brushes.Red, LayoutTransform = scale };
        root.Children.Add(child);
        Canvas.SetLeft(child, 10);
        Canvas.SetTop(child, 20);
        Layout(root);
        Assert.Equal(new Size(80, 60), child.DesiredSize);
        Assert.Equal(new Size(40, 20), child.RenderSize);
        Assert.Equal(new Point(90, 80), child.GetRenderMatrix().Transform(new Point(40, 20)));
        Assert.Same(child, root.InputHitTest(new Point(85, 75)));
        Assert.NotSame(child, root.InputHitTest(new Point(91, 75)));

        scale.ScaleX = -0.5;
        child.RenderTransformOrigin = new Point(.5, .5);
        child.RenderTransform = new TranslateTransform(5, 0);
        Layout(root);
        Assert.Equal(new Point(35, 20), child.GetRenderMatrix().Transform(default(Point)));
        Assert.Equal(new Point(15, 80), child.GetRenderMatrix().Transform(new Point(40, 20)));
        Assert.Same(child, root.InputHitTest(new Point(32, 70)));
        child.LayoutTransform = null;
        Layout(root);
        Assert.Equal(new Point(55, 40), child.GetRenderMatrix().Transform(new Point(40, 20)));
    }

    [Fact]
    public void PathLayoutScaleUsesLocalConstraints()
    {
        var child = new Border { LayoutTransform = new ScaleTransform(2, .5) };
        child.Measure(new Size(100, 80));
        child.Arrange(new Rect(0, 0, 100, 80));
        Assert.Equal(new Size(50, 160), child.RenderSize);
    }

    [Fact]
    public void PathLayoutScaleMeasureAndAlignment()
    {
        var child = new ScaleProbe
        {
            LayoutTransform = new ScaleTransform(2, .5), Margin = new Thickness(5),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center
        };
        child.Measure(new Size(110, 90));
        Assert.Equal(new Size(50, 160), child.Constraint);
        Assert.Equal(new Size(90, 20), child.DesiredSize);
        child.Arrange(new Rect(0, 0, 110, 90));
        Assert.Equal(new Point(25, 40), child.GetRenderMatrix().Transform(default(Point)));
        Assert.Equal(new Size(40, 20), child.RenderSize);
    }

    private sealed class ScaleProbe : FrameworkElement
    {
        internal Size Constraint { get; private set; }
        protected override Size MeasureOverride(Size availableSize)
        {
            Constraint = availableSize;
            return new Size(40, 20);
        }
    }

    [Fact]
    public void PathLayoutScaleLargeFillPixels()
    {
        VerifyLargePath(RenderBackend.Software, RenderingEngine.Impeller);
    }

    private static void VerifyLargePath(RenderBackend backend, RenderingEngine engine)
    {
        using var context = RenderContext.GetOrCreateCurrent(backend);
        Assert.Equal(backend, context.Backend);
        using var surface = OriginSurface(backend);
        var root = new Canvas();
        var path = new ShapePath
        {
            Stroke = Brushes.Black, StrokeThickness = 2, Fill = Brushes.Red,
            Data = new RectangleGeometry(new Rect(50, 50, 20000, 10000))
        };
        root.Children.Add(path);
        byte[] Draw(string name)
        {
            Layout(root);
            var pixels = OriginReadback(context, surface, engine, root.Render);
            SaveOrigin($"path-{backend}-{engine}", name, pixels);
            return pixels;
        }
        static uint Pixel(byte[] pixels, int x, int y) => BitConverter.ToUInt32(pixels, (400 * y + x) * 4);
        var large = Draw("large");
        Assert.Equal(0u, Pixel(large, 40, 100));
        Assert.Equal(0xff000000u, Pixel(large, 50, 100));
        Assert.Equal(0xffff0000u, Pixel(large, 399, 319));
        Canvas.SetLeft(path, -19950);
        var moved = Draw("moved");
        Assert.Equal(0xffff0000u, Pixel(moved, 90, 100));
        Assert.Equal(0xff000000u, Pixel(moved, 100, 100));
        Assert.Equal(0u, Pixel(moved, 110, 100));
        Canvas.SetLeft(path, 0);
        path.LayoutTransform = new ScaleTransform(.01, .02);
        var scaled = Draw("scaled");
        Assert.Equal(0xffff0000u, Pixel(scaled, 190, 190));
        Assert.Equal(0u, Pixel(scaled, 210, 190));
        Assert.Equal(0u, Pixel(scaled, 190, 210));
    }
}
