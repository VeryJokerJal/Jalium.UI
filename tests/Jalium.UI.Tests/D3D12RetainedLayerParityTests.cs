using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.UI.Media.Rendering;

namespace Jalium.UI.Tests;

/// <summary>
/// D3D12 retained-layer capture must isolate parent clips for both the direct
/// renderer and the Impeller path-batch mirror.
/// </summary>
[Collection("Application")]
public sealed class D3D12RetainedLayerParityTests
{
    private const int Width = 256;
    private const int Height = 256;

    private static readonly float[] s_pathCommands =
    [
        0f, 190f, 70f,
        0f, 190f, 180f,
        0f, 70f, 180f,
        5f
    ];

    private static void DrawPathContent(RenderTarget rt, NativeBrush brush) =>
        rt.FillPath(70f, 70f, s_pathCommands, brush, fillRule: 1);

    private static byte[] RenderBaseline(RenderContext context, nint hwnd, NativeBrush brush)
    {
        using var rt = context.CreateRenderTarget(hwnd, Width, Height);
        Assert.True(rt.IsValid);
        Assert.Equal(RenderingEngine.Impeller, rt.RenderingEngine);
        // Analytic mode bypasses the solid-color stencil fast path, ensuring
        // FillPath exercises Impeller's independently mirrored clip state.
        rt.SetPathMsaaSampleCount(0);

        var pixels = new byte[Width * Height * 4];
        Assert.True(rt.TryBeginDraw());
        rt.Clear(0.12f, 0.12f, 0.18f);
        DrawPathContent(rt, brush);
        Assert.Equal(JaliumResult.Ok, rt.RequestReadback());
        Assert.Equal(JaliumResult.Ok, rt.TryEndDraw());
        Assert.Equal(JaliumResult.Ok, rt.FetchReadback(pixels, (uint)(Width * 4), out _, out _));
        return pixels;
    }

    private static byte[] RenderMsaaPath(
        RenderContext context,
        nint hwnd,
        NativeBrush brush,
        bool clipToDamage)
    {
        using var rt = context.CreateRenderTarget(hwnd, Width, Height);
        Assert.True(rt.IsValid);
        Assert.Equal(RenderingEngine.Impeller, rt.RenderingEngine);
        rt.SetPathMsaaSampleCount(4);

        var pixels = new byte[Width * Height * 4];
        Assert.True(rt.TryBeginDraw());
        rt.Clear(0.12f, 0.12f, 0.18f);
        if (clipToDamage)
        {
            rt.PushClip(100f, 100f, 40f, 40f);
        }

        DrawPathContent(rt, brush);

        if (clipToDamage)
        {
            rt.PopClip();
        }

        Assert.Equal(JaliumResult.Ok, rt.RequestReadback());
        Assert.Equal(JaliumResult.Ok, rt.TryEndDraw());
        Assert.Equal(JaliumResult.Ok, rt.FetchReadback(pixels, (uint)(Width * 4), out _, out _));
        return pixels;
    }

    private static void AssertBuffersClose(byte[] expected, byte[] actual, int tolerance, string scenario)
    {
        Assert.Equal(expected.Length, actual.Length);
        long maxDiff = 0;
        long diffCount = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            int difference = Math.Abs(expected[i] - actual[i]);
            if (difference == 0) continue;
            diffCount++;
            maxDiff = Math.Max(maxDiff, difference);
        }

        Assert.True(maxDiff <= tolerance,
            $"{scenario}: maxDiff={maxDiff}, diffPixels~={diffCount / 4}");
    }

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public void RectangleClips_ReplayWithIdenticalPixels()
    {
        using var window = new HiddenNativeWindow(Width, Height);
        using var context = new RenderContext(RenderBackend.D3D12, GpuPreference.Auto, RenderingEngine.Impeller);
        var outer = new RectangleGeometry(new Rect(20.25, 24.5, 96.5, 84.25));
        var inner = new RectangleGeometry(new Rect(46.5, 40.75, 38, 38));
        var empty = new RectangleGeometry(Rect.Empty);
        var fill = new Rect(0, 0, 160, 160);
        var recorder = new DrawingRecorder();
        recorder.BindWholeFrame();
        Draw(recorder);
        var drawing = recorder.Commit();
        try
        {
            var direct = ReadPixels(Draw);
            Assert.Equal(255, direct[(55 * Width + 73) * 4 + 2]);
            Assert.Equal(0, direct[(5 * Width + 5) * 4 + 2]);
            AssertBuffersClose(direct, ReadPixels(dc => DrawingReplayer.Replay(drawing, dc)),
                tolerance: 0, scenario: "Recorded rectangle clip");
        }
        finally
        {
            drawing.Release();
        }

        void Draw(DrawingContext dc)
        {
            ((IOffsetDrawingContext)dc).Offset = new Point(8.5, 12.25);
            dc.PushTransform(new ScaleTransform(1.25, 0.875));
            dc.PushClip(outer);
            dc.DrawRectangle(Brushes.Red, null, fill);
            dc.PushClip(inner);
            dc.DrawRectangle(Brushes.White, null, fill);
            dc.Pop();
            dc.PushClip(empty);
            dc.DrawRectangle(Brushes.Blue, null, fill);
            dc.Pop();
            dc.Pop();
            dc.Pop();
        }

        byte[] ReadPixels(Action<DrawingContext> emit)
        {
            using var target = context.CreateRenderTarget(window.Hwnd, Width, Height);
            using var dc = new RenderTargetDrawingContext(target, context);
            Assert.True(target.TryBeginDraw());
            target.Clear(0, 0, 0);
            emit(dc);
            Assert.Equal(JaliumResult.Ok, target.RequestReadback());
            Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
            var pixels = new byte[Width * Height * 4];
            Assert.Equal(JaliumResult.Ok, target.FetchReadback(pixels, Width * 4u, out _, out _));
            return pixels;
        }
    }

    [RequiresBackendFact(RenderBackend.D3D12)]
    public void RealizeLayerBegin_AncestorClip_ShouldNotTruncateImpellerContent()
    {
        using var window = new HiddenNativeWindow(Width, Height);
        using var context = new RenderContext(
            RenderBackend.D3D12,
            GpuPreference.Auto,
            RenderingEngine.Impeller);
        Assert.Equal(RenderBackend.D3D12, context.Backend);
        using var brush = context.CreateSolidBrush(0.90f, 0.25f, 0.15f, 1f);
        Assert.True(brush.IsValid);

        byte[] baseline = RenderBaseline(context, window.Hwnd, brush);
        int centerPixel = ((120 * Width) + 120) * 4;
        int backgroundPixel = ((12 * Width) + 12) * 4;
        Assert.True(
            Enumerable.Range(0, 3).Any(channel =>
                Math.Abs(baseline[centerPixel + channel] - baseline[backgroundPixel + channel]) > 20),
            "The direct Impeller baseline must contain visible path pixels.");

        byte[] viaLayer = new byte[Width * Height * 4];
        using var rt = context.CreateRenderTarget(window.Hwnd, Width, Height);
        Assert.True(rt.IsValid);
        Assert.Equal(RenderingEngine.Impeller, rt.RenderingEngine);
        rt.SetPathMsaaSampleCount(0);
        Assert.True(rt.SupportsRetainedLayers());

        nint layer = nint.Zero;
        try
        {
            Assert.True(rt.TryBeginDraw());
            rt.Clear(0.12f, 0.12f, 0.18f);

            // Only the top 18 px is initially revealed. A stale Impeller clip
            // mirror would cache almost the entire path as transparent.
            rt.PushClip(60f, 60f, 140f, 18f);
            layer = rt.RealizeLayerBegin(nint.Zero, 60f, 60f, 140f, 130f);
            Assert.NotEqual(nint.Zero, layer);
            DrawPathContent(rt, brush);
            rt.RealizeLayerEnd(layer);
            rt.PopClip();

            // Composite after the reveal clip is gone. This is deliberately in
            // the same frame: an invisible HWND may report occluded after its
            // first Present, while clip isolation itself is frame-independent.
            rt.CompositeLayer(layer, 60f, 60f, 140f, 130f, 1.0f);
            Assert.Equal(JaliumResult.Ok, rt.RequestReadback());
            Assert.Equal(JaliumResult.Ok, rt.TryEndDraw());
            Assert.Equal(JaliumResult.Ok, rt.FetchReadback(viaLayer, (uint)(Width * 4), out _, out _));
        }
        finally
        {
            if (layer != nint.Zero) rt.DestroyRetainedLayer(layer);
        }

        AssertBuffersClose(
            baseline,
            viaLayer,
            tolerance: 3,
            scenario: "Ancestor-clipped D3D12 retained capture differs from direct Impeller draw");
    }

    [RequiresBackendFact(RenderBackend.D3D12)]
    public void RealizeLayerBegin_AncestorRoundedClip_ShouldNotBakeMaskIntoLayer()
    {
        using var window = new HiddenNativeWindow(Width, Height);
        using var context = new RenderContext(
            RenderBackend.D3D12,
            GpuPreference.Auto,
            RenderingEngine.Impeller);
        using var brush = context.CreateSolidBrush(0.15f, 0.70f, 0.35f, 1f);
        Assert.True(brush.IsValid);

        byte[] baseline = new byte[Width * Height * 4];
        using (var direct = context.CreateRenderTarget(window.Hwnd, Width, Height))
        {
            Assert.True(direct.TryBeginDraw());
            direct.Clear(0.12f, 0.12f, 0.18f);
            direct.FillRectangle(60f, 60f, 140f, 130f, brush);
            Assert.Equal(JaliumResult.Ok, direct.RequestReadback());
            Assert.Equal(JaliumResult.Ok, direct.TryEndDraw());
            Assert.Equal(JaliumResult.Ok, direct.FetchReadback(baseline, (uint)(Width * 4), out _, out _));
        }

        byte[] viaLayer = new byte[Width * Height * 4];
        using var rt = context.CreateRenderTarget(window.Hwnd, Width, Height);
        Assert.True(rt.IsValid);
        Assert.True(rt.TryBeginDraw());
        rt.Clear(0.12f, 0.12f, 0.18f);

        nint layer = nint.Zero;
        try
        {
            // The rounded parent cuts the layer corners only while it is being
            // captured. After PopClip, the cached texture must still be complete.
            rt.PushRoundedRectClip(60f, 60f, 140f, 130f, 42f, 42f);
            layer = rt.RealizeLayerBegin(nint.Zero, 60f, 60f, 140f, 130f);
            Assert.NotEqual(nint.Zero, layer);
            rt.FillRectangle(60f, 60f, 140f, 130f, brush);
            rt.RealizeLayerEnd(layer);
            rt.PopClip();

            rt.CompositeLayer(layer, 60f, 60f, 140f, 130f, 1.0f);
            Assert.Equal(JaliumResult.Ok, rt.RequestReadback());
            Assert.Equal(JaliumResult.Ok, rt.TryEndDraw());
            Assert.Equal(JaliumResult.Ok, rt.FetchReadback(viaLayer, (uint)(Width * 4), out _, out _));
        }
        finally
        {
            if (layer != nint.Zero) rt.DestroyRetainedLayer(layer);
        }

        AssertBuffersClose(
            baseline,
            viaLayer,
            tolerance: 4,
            scenario: "Ancestor rounded clip was baked into the D3D12 retained layer");
    }

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public void MsaaStencilPath_DamageScopedResolve_PreservesClipAndBackground()
    {
        using var window = new HiddenNativeWindow(Width, Height);
        using var context = new RenderContext(
            RenderBackend.D3D12,
            GpuPreference.Auto,
            RenderingEngine.Impeller);
        using var brush = context.CreateSolidBrush(0.90f, 0.25f, 0.15f, 1f);
        Assert.True(brush.IsValid);

        byte[] baseline = RenderMsaaPath(
            context, window.Hwnd, brush, clipToDamage: false);
        byte[] clipped = RenderMsaaPath(
            context, window.Hwnd, brush, clipToDamage: true);

        int backgroundOffset = ((12 * Width) + 12) * 4;
        int visiblePathPixels = 0;
        int maxInsideDifference = 0;
        int maxOutsideBackgroundDifference = 0;
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int offset = ((y * Width) + x) * 4;
                bool insideDamage = x is >= 100 and < 140 && y is >= 100 and < 140;
                for (int channel = 0; channel < 4; channel++)
                {
                    if (insideDamage)
                    {
                        maxInsideDifference = Math.Max(
                            maxInsideDifference,
                            Math.Abs(clipped[offset + channel] - baseline[offset + channel]));
                    }
                    else
                    {
                        maxOutsideBackgroundDifference = Math.Max(
                            maxOutsideBackgroundDifference,
                            Math.Abs(
                                clipped[offset + channel] -
                                clipped[backgroundOffset + channel]));
                    }
                }

                if (insideDamage &&
                    Enumerable.Range(0, 3).Any(channel =>
                        Math.Abs(
                            baseline[offset + channel] -
                            baseline[backgroundOffset + channel]) > 20))
                {
                    visiblePathPixels++;
                }
            }
        }

        Assert.True(
            visiblePathPixels >= 400,
            $"The clipped MSAA test area contained too little path coverage " +
            $"({visiblePathPixels} pixels).");
        Assert.True(
            maxInsideDifference <= 4,
            $"Damage-scoped MSAA resolve changed pixels inside the dirty clip " +
            $"(maxDiff={maxInsideDifference}).");
        Assert.True(
            maxOutsideBackgroundDifference <= 2,
            $"Damage-scoped MSAA resolve leaked path scratch outside the dirty clip " +
            $"(maxDiff={maxOutsideBackgroundDifference}).");
    }
}
