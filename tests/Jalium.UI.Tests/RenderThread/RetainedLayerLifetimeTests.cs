using Jalium.UI.Controls;
using Jalium.UI.Interop;
using Jalium.UI.Media;

namespace Jalium.UI.Tests.RenderThread;

[Collection("Application")]
public sealed class RetainedLayerLifetimeTests
{
    private const int Size = 96;

    private static (Border Root, Border Page, Border Layer) Scene()
    {
        var layer = new Border
        {
            IsLayerBoundary = true,
            Width = 32,
            Height = 32,
            Child = new Border { Background = Brushes.Red }
        };
        var page = new Border { Padding = new Thickness(12), Child = layer };
        return (new Border { Width = Size, Height = Size, Child = page }, page, layer);
    }

    private static void Paint(Border root, RenderTarget target, RenderTargetDrawingContext drawing)
    {
        root.Measure(new Size(Size, Size));
        root.Arrange(new Rect(0, 0, Size, Size));
        root.UpdateLayout();
        // Paint once to record the subtree, then composite its clean layer.
        for (int i = 0; i < 2; i++)
        {
            drawing.DrainPendingRetainedLayers();
            target.BeginDraw();
            target.Clear(0, 0, 0, 0);
            root.Render(drawing);
            Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
        }
    }

    private static int Textures(RenderTarget target)
    {
        Assert.True(target.TryQueryGpuStats(out var stats));
        return stats.TextureCount;
    }

    [Fact]
    public void RemovingAndReattachingAPage_ReleasesNestedLayerExactlyOncePerVisit()
    {
        using var context = new RenderContext(RenderBackend.Software);
        using var target = context.CreateOffscreenRenderTarget(Size, Size);
        using var drawing = new RenderTargetDrawingContext(target, context);
        var (root, page, layer) = Scene();
        int baseline = Textures(target);
        for (int i = 0; i < 12; i++)
        {
            root.Child = page;
            Paint(root, target, drawing);
            int captured = Textures(target);
            Assert.True(captured > baseline);
            root.Child = null;
            Assert.Equal(captured, Textures(target));
            Assert.Single(target.PendingLayerReleases!);
            drawing.DrainPendingRetainedLayers();
            // The scratch framebuffer is pooled and stays allocated between visits.
            Assert.Equal(captured - 1, Textures(target));
            if (i != 0) Assert.Equal(baseline, Textures(target));
            baseline = Textures(target);
            layer.EvictRetainedDrawingCache();
            Visual.ReleaseRetainedLayersRecursive(page);
            Assert.Empty(target.PendingLayerReleases!);
            drawing.DrainPendingRetainedLayers();
            Assert.Equal(baseline, Textures(target));
        }
    }

    [Fact]
    public void AnotherTargetsFrame_CannotConsumeTheOwnersPendingRelease()
    {
        using var context = new RenderContext(RenderBackend.Software);
        using var owner = context.CreateOffscreenRenderTarget(Size, Size);
        using var other = context.CreateOffscreenRenderTarget(Size, Size);
        using var drawing = new RenderTargetDrawingContext(owner, context);
        using var unrelated = new RenderTargetDrawingContext(other, context);
        var (root, _, layer) = Scene();
        Paint(root, owner, drawing);
        int before = Textures(owner);
        layer.EvictRetainedDrawingCache();
        unrelated.DrainPendingRetainedLayers();
        Assert.Equal(before, Textures(owner));
        using var replacement = new RenderTargetDrawingContext(owner, context);
        replacement.DrainPendingRetainedLayers();
        Assert.Equal(before - 1, Textures(owner));
    }

    [Fact]
    public void PaintingWithASecondTarget_RealizesNewPixelsAndRetiresTheOldHandle()
    {
        using var context = new RenderContext(RenderBackend.Software);
        using var first = context.CreateOffscreenRenderTarget(Size, Size);
        using var second = context.CreateOffscreenRenderTarget(Size, Size);
        using var a = new RenderTargetDrawingContext(first, context);
        using var b = new RenderTargetDrawingContext(second, context);
        var (root, _, _) = Scene();
        Paint(root, first, a);
        int captured = Textures(first);
        Paint(root, second, b);
        Assert.Equal(captured, Textures(second));
        a.DrainPendingRetainedLayers();
        Assert.Equal(captured - 1, Textures(first));
        root.Child = null;
        b.DrainPendingRetainedLayers();
        Assert.Equal(captured - 1, Textures(second));
    }

    [Fact]
    public void FailedCapture_ReleasesOnceAndRestoresTheParentOffset()
    {
        var (root, _, _) = Scene();
        var sink = new LayerSink();
        Record(root, sink);
        sink.AtEnd = () => throw new InvalidOperationException("capture failed");
        Assert.Throws<InvalidOperationException>(() => root.Render(sink));
        Assert.Equal(default, sink.Offset);
        Visual.ReleaseRetainedLayersRecursive(root);
        Assert.Equal((nint)1, Assert.Single(sink.PendingLayerReleases));
        Assert.Empty(sink.Composites);
    }

    [Fact]
    public void RemovingPageDuringCapture_DoesNotCompositeOrRetainIt()
    {
        var (root, page, _) = Scene();
        var sink = new LayerSink();
        Record(root, sink);
        sink.AtEnd = () => root.Child = null;
        root.Render(sink);
        Assert.Equal((nint)1, Assert.Single(sink.PendingLayerReleases));
        Assert.Empty(sink.Composites);
        sink.AtEnd = null;
        root.Child = page;
        Record(root, sink);
        root.Render(sink);
        Assert.NotEmpty(sink.Composites);
        Assert.All(sink.Composites, layer => Assert.Equal((nint)2, layer));
        root.Child = null;
        Assert.Equal(new nint[] { 1, 2 }, sink.PendingLayerReleases.ToArray());
    }

    private static void Record(Border root, LayerSink sink)
    {
        root.Measure(new Size(Size, Size));
        root.Arrange(new Rect(0, 0, Size, Size));
        root.UpdateLayout();
        root.Render(sink);
    }

    private sealed class LayerSink : RecordingRenderSink, ILayerCompositingDrawingContext, ITargetLayerLifetime
    {
        private nint _next;
        public bool SupportsRetainedLayers => true;
        public System.Collections.Concurrent.ConcurrentQueue<nint> PendingLayerReleases { get; } = new();
        public Action? AtEnd { get; set; }
        public List<nint> Composites { get; } = [];
        public nint BeginLayerCapture(nint existingLayer, Rect bounds) => existingLayer != 0 ? existingLayer : ++_next;
        public void EndLayerCapture(nint layer) => AtEnd?.Invoke();
        public void CompositeLayer(nint layer, Rect bounds, double opacity, Transform? transform, double x, double y)
            => Composites.Add(layer);
    }
}
