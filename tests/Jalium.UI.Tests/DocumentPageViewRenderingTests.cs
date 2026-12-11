using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Documents;
using Jalium.UI.Interop;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class DocumentPageViewRenderingTests
{
    [Fact]
    public void FixedPagesPaintTheirOwnContentAndNavigationWithoutTakingVisualOwnership()
    {
        using var context = RenderContext.GetOrCreateCurrent(RenderBackend.Software);
        var first = new TextBlock { Text = "Initial fixed document text", Foreground = Brushes.Red, FontSize = 22 };
        var second = new TextBlock { Text = "Amended second document page", Foreground = Brushes.Blue, FontSize = 22 };
        var owner = new Border { Child = first };
        DocumentRenderingTestHelper.Layout(owner, 240, 100);
        DocumentRenderingTestHelper.Layout(second, 240, 100);
        var originalBounds = first.VisualBounds;
        var originalSize = first.RenderSize;
        var paginator = new Pages(new Size(240, 100), first, second);
        using var page = new DocumentPageView { DocumentPaginator = paginator, Background = Brushes.White };
        DocumentRenderingTestHelper.Layout(page, 240, 100);
        var before = DocumentRenderingTestHelper.Capture(context, page, 240, 100);
        Assert.True(HasRed(before));
        Assert.Same(first, page.DocumentPage.Visual);
        Assert.Same(owner, first.VisualParent);
        Assert.Equal(originalBounds, first.VisualBounds);
        Assert.Equal(originalSize, first.RenderSize);

        first.Text = "Live content changed on the original visual";
        DocumentRenderingTestHelper.Layout(owner, 240, 100);
        var edited = DocumentRenderingTestHelper.Capture(context, page, 240, 100);
        Assert.True(HasRed(edited));
        Assert.False(before.AsSpan().SequenceEqual(edited));
        Assert.Same(first, page.DocumentPage.Visual);

        page.PageNumber = 1;
        DocumentRenderingTestHelper.Layout(page, 240, 100);
        var next = DocumentRenderingTestHelper.Capture(context, page, 240, 100);
        Assert.True(HasBlue(next));
        Assert.False(edited.AsSpan().SequenceEqual(next));
        Assert.Same(second, page.DocumentPage.Visual);
        Assert.Null(second.VisualParent);
        Assert.Same(owner, first.VisualParent);
    }

    [Fact]
    public void FixedPageDrawingUsesPageCoordinatesClipsBleedAndScalesWithoutRelayout()
    {
        using var context = RenderContext.GetOrCreateCurrent(RenderBackend.Software);
        var source = new DrawingVisual();
        using (var drawing = source.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.Red, null, new Rect(20, 10, 20, 20));
            drawing.DrawRectangle(Brushes.Blue, null, new Rect(190, 15, 30, 20));
        }
        var owner = new ContainerVisual();
        owner.Children.Add(source);
        var pageSize = new Size(200, 100);
        using var page = new DocumentPageView
        {
            DocumentPaginator = new Pages(pageSize, source), Background = Brushes.White,
            Stretch = Stretch.Uniform, StretchDirection = StretchDirection.Both
        };
        DocumentRenderingTestHelper.Layout(page, 100, 50);
        var small = DocumentRenderingTestHelper.Capture(context, page, 230, 110);
        Assert.True(Red(small, 230, 15, 10));
        Assert.False(Red(small, 230, 30, 20));
        Assert.True(Blue(small, 230, 97, 12));
        Assert.False(Blue(small, 230, 106, 12));
        Assert.Same(owner, source.VisualParent);
        Assert.Same(source, page.DocumentPage.Visual);
        Assert.Equal(pageSize, page.DocumentPage.Size);

        DocumentRenderingTestHelper.Layout(page, 200, 100);
        var full = DocumentRenderingTestHelper.Capture(context, page, 230, 110);
        Assert.True(Red(full, 230, 30, 20));
        Assert.False(Red(full, 230, 15, 10));
        Assert.True(Blue(full, 230, 195, 20));
        Assert.False(Blue(full, 230, 210, 20));
        Assert.Same(owner, source.VisualParent);
        Assert.Equal(pageSize, page.DocumentPage.Size);
    }

    private static bool HasRed(byte[] pixels) => Enumerable.Range(0, pixels.Length / 4).Any(i => pixels[i * 4 + 2] > 160 && pixels[i * 4] < 80 && pixels[i * 4 + 1] < 80);
    private static bool HasBlue(byte[] pixels) => Enumerable.Range(0, pixels.Length / 4).Any(i => pixels[i * 4] > 160 && pixels[i * 4 + 2] < 80 && pixels[i * 4 + 1] < 80);
    private static bool Red(byte[] pixels, int width, int x, int y) => pixels[(y * width + x) * 4 + 2] > 160 && pixels[(y * width + x) * 4] < 80;
    private static bool Blue(byte[] pixels, int width, int x, int y) => pixels[(y * width + x) * 4] > 160 && pixels[(y * width + x) * 4 + 2] < 80;

    private sealed class Pages(Size size, params Visual[] visuals) : DocumentPaginator, IDocumentPaginatorSource
    {
        public override bool IsPageCountValid => true;
        public override int PageCount => visuals.Length;
        public override Size PageSize { get; set; } = size;
        public override IDocumentPaginatorSource Source => this;
        DocumentPaginator IDocumentPaginatorSource.DocumentPaginator => this;
        public override DocumentPage GetPage(int pageNumber) => pageNumber >= 0 && pageNumber < visuals.Length
            ? new DocumentPage(visuals[pageNumber], PageSize, new Rect(PageSize), new Rect(PageSize))
            : DocumentPage.Missing;
    }
}

internal static class DocumentRenderingTestHelper
{
    internal static void Layout(FrameworkElement element, double width = 500, double height = 350)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }

    internal static IEnumerable<T> Descendants<T>(Visual visual) where T : Visual
    {
        if (visual is T target) yield return target;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(visual); ++index)
            if (VisualTreeHelper.GetChild(visual, index) is Visual child)
                foreach (var descendant in Descendants<T>(child)) yield return descendant;
    }

    internal static bool HasInk(byte[] pixels) => Enumerable.Range(0, pixels.Length / 4).Any(i => pixels[i * 4 + 3] != 0);

    internal static byte[] Capture(RenderContext context, Visual visual, int width = 500, int height = 350)
    {
        using var target = context.CreateOffscreenRenderTarget(width, height);
        using var drawing = new RenderTargetDrawingContext(target, context);
        Assert.Equal(JaliumResult.Ok, target.RequestReadback());
        target.BeginDraw();
        target.Clear(0, 0, 0, 0);
        visual.Render(drawing);
        target.EndDraw();
        var pixels = new byte[checked(width * height * 4)];
        Assert.Equal(JaliumResult.Ok, target.FetchReadback(pixels, checked((uint)width * 4), out var actualWidth, out var actualHeight));
        Assert.Equal(width, actualWidth);
        Assert.Equal(height, actualHeight);
        return pixels;
    }
}
