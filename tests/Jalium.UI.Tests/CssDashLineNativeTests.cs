using Jalium.UI.Interop;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class CssDashLineNativeTests
{
    private const int Width = 96;
    private const int Height = 40;

    [RequiresWindowsBackendFact(RenderBackend.Software)]
    public void Software_direct_dashed_line_matches_path_phase_and_caps() =>
        Verify(RenderBackend.Software);

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public void D3D12_direct_dashed_line_matches_path_phase_and_caps() =>
        Verify(RenderBackend.D3D12);

    [RequiresWindowsBackendFact(RenderBackend.Vulkan)]
    public void Vulkan_direct_dashed_line_matches_path_phase_and_caps() =>
        Verify(RenderBackend.Vulkan);

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public void D3D12_TranslatedDashMeshesMatchEquivalentPaths()
    {
        using var window = new HiddenNativeWindow(Width, Height);
        using var context = new RenderContext(RenderBackend.D3D12, GpuPreference.Auto,
            RenderingEngine.Impeller);
        using var target = context.CreateRenderTarget(window.Hwnd, Width, Height);
        using var ink = context.CreateSolidBrush(0.8f, 0.25f, 0.4f, 0.6f);
        using var transparent = context.CreateSolidBrush(0, 0, 0, 0);

        byte[] Paint(bool explicitMove)
        {
            target.SetFullInvalidation();
            long deadline = Environment.TickCount64 + 2000;
            while (!target.TryBeginDraw())
            {
                Assert.True(Environment.TickCount64 < deadline);
                Thread.Sleep(1);
            }
            target.Clear(0, 0, 0, 1);
            target.StrokePath(0, 0, [0, 72, 0], transparent, 2, closed: false,
                dashPattern: [4, 4], dashOffset: 3.25f);
            target.PushClip(8, 4, 77, 32);
            target.PushOpacity(0.75f);
            target.PushTransform([1, 0, 0, 1, 1.25f, -0.5f]);
            foreach (var (x, y) in new[] { (5.25f, 8.25f), (9.5f, 16.75f), (3.75f, 25.5f), (15.25f, 34.25f) })
            {
                float[] commands = explicitMove
                    ? [2, x, y, 0, x + 72, y]
                    : [0, x + 72, y];
                target.StrokePath(x, y, commands, ink, 2, closed: false,
                    dashPattern: [4, 4], dashOffset: 3.25f);
            }
            target.PopTransform();
            target.PopOpacity();
            target.PopClip();
            Assert.Equal(JaliumResult.Ok, target.RequestReadback());
            Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
            var pixels = new byte[Width * Height * 4];
            Assert.Equal(JaliumResult.Ok, target.FetchReadback(pixels, Width * 4u, out _, out _));
            return pixels;
        }

        var reference = Paint(explicitMove: true);
        Assert.Contains(Enumerable.Range(0, Width * Height), index => reference[index * 4 + 2] > 0);
        Assert.Equal(reference, Paint(explicitMove: false));
    }

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public unsafe void D3D12_TranslatedDashedPolylinesReuseMeshAndPreservePixels()
    {
        using var window = new HiddenNativeWindow(Width, Height);
        using var context = new RenderContext(RenderBackend.D3D12, GpuPreference.Auto, RenderingEngine.Impeller);
        using var target = context.CreateRenderTarget(window.Hwnd, Width, Height);
        using var ink = context.CreateSolidBrush(0.8f, 0.25f, 0.4f, 0.6f);
        using var transparent = context.CreateSolidBrush(0, 0, 0, 0);

        foreach (bool closed in new[] { false, true })
        {
            var expected = Paint(closed, explicitMove: true);
            Assert.Contains(Enumerable.Range(0, Width * Height), index => expected[index * 4 + 2] > 0);

            NativeMethods.ResetPathStats();
            Assert.Equal(expected, Paint(closed, explicitMove: false));
            var stats = new NativeMethods.JaliumPathStats();
            NativeMethods.QueryPathStats(&stats);
            Assert.Equal(1ul, stats.StrokeMisses);
            Assert.True(stats.StrokeHits >= 1);
        }

        byte[] Paint(bool closed, bool explicitMove)
        {
            target.SetFullInvalidation();
            long deadline = Environment.TickCount64 + 2000;
            while (!target.TryBeginDraw())
            {
                Assert.True(Environment.TickCount64 < deadline);
                Thread.Sleep(1);
            }
            target.Clear(0, 0, 0, 1);
            if (!explicitMove)
                Stroke(0, 0, transparent);
            Stroke(4.25f, 6, ink);
            Stroke(42.25f, 12, ink);
            Assert.Equal(JaliumResult.Ok, target.RequestReadback());
            Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
            var pixels = new byte[Width * Height * 4];
            Assert.Equal(JaliumResult.Ok, target.FetchReadback(pixels, Width * 4u, out _, out _));
            return pixels;

            void Stroke(float x, float y, NativeBrush brush)
            {
                var commands = new List<float>();
                if (explicitMove)
                    commands.AddRange([2, x, y]);
                commands.AddRange([0, x + 22, y, 0, x + 22, y + 13, 0, x + 4, y + 13]);
                if (closed)
                    commands.Add(5);
                target.StrokePath(x, y, commands.ToArray(), brush, 2, closed: closed,
                    dashPattern: [4, 3], dashOffset: 2.25f);
            }
        }
    }

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public void D3D12_DashHashPreservesGeometryAndPhaseAcrossCurveFallback()
    {
        using var window = new HiddenNativeWindow(Width, Height);
        using var context = new RenderContext(RenderBackend.D3D12, GpuPreference.Auto, RenderingEngine.Impeller);
        using var target = context.CreateRenderTarget(window.Hwnd, Width, Height);
        using var brush = context.CreateSolidBrush(1, 0, 0, 1);
        var tail = new List<float>();
        for (int i = 0; i < 23; i++)
        {
            tail.Add(0);
            tail.Add(69 + i);
            tail.Add(15 + i % 3);
        }
        float[] first = [0, 20, 9, 0, 48, 10, 0, 68, 15, .. tail];
        float[] withCurve = [0, 23, 27, 3, 60, 30, 68, 15, .. tail, 5];
        float[] last = [0, 23, 27, 0, 48, 10, 0, 68, 15, .. tail];

        var expected = Paint(last, 0);
        Assert.Contains(Enumerable.Range(0, Width * Height), index => expected[index * 4 + 2] > 0);
        Assert.False(expected.SequenceEqual(Paint(first, 0)));
        Assert.False(expected.SequenceEqual(Paint(last, 2.25f)));

        BeginFrame();
        Stroke(first, 0);
        // This stream writes the first translated point before the quadratic
        // command sends it down the general stroke path.
        Stroke(withCurve, 0);
        Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
        Assert.Equal(expected, Paint(last, 0));

        void BeginFrame()
        {
            target.SetFullInvalidation();
            long deadline = Environment.TickCount64 + 2000;
            while (!target.TryBeginDraw())
            {
                Assert.True(Environment.TickCount64 < deadline);
                Thread.Sleep(1);
            }
            target.Clear(0, 0, 0, 1);
        }

        void Stroke(float[] commands, float phase) =>
            target.StrokePath(8, 8, commands, brush, 2, closed: false,
                dashPattern: [4, 3], dashOffset: phase);

        byte[] Paint(float[] commands, float phase)
        {
            BeginFrame();
            Stroke(commands, phase);
            Assert.Equal(JaliumResult.Ok, target.RequestReadback());
            Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
            var pixels = new byte[Width * Height * 4];
            Assert.Equal(JaliumResult.Ok, target.FetchReadback(pixels, Width * 4u, out _, out _));
            return pixels;
        }
    }

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public void D3D12_DashedCurveMatchesItsFlattenedPath() => VerifyDashedCurve(RenderBackend.D3D12);

    [RequiresWindowsBackendFact(RenderBackend.Vulkan)]
    public void Vulkan_DashedCurveMatchesItsFlattenedPath() => VerifyDashedCurve(RenderBackend.Vulkan);

    private static void VerifyDashedCurve(RenderBackend backend)
    {
        using var window = new HiddenNativeWindow(Width, Height);
        using var context = new RenderContext(backend, GpuPreference.Auto, RenderingEngine.Impeller);
        using var target = context.CreateRenderTarget(window.Hwnd, Width, Height);
        using var drawing = new RenderTargetDrawingContext(target, context);
        var figure = new PathFigure(new Point(8, 20),
        [
            new BezierSegment(new Point(20, 2), new Point(30, 32), new Point(45, 18), true),
            new QuadraticBezierSegment(new Point(54, 28), new Point(62, 20), true),
            new ArcSegment(new Point(82, 22), new Size(13, 7), 0, false, SweepDirection.Clockwise, true),
            new PolyLineSegment([new Point(84, 30), new Point(18, 32)], true),
        ], isClosed: true);
        var geometry = new PathGeometry([figure]);
        double tolerance = Math.Min(0.0001, 0.125 / Math.Max(target.DpiScaleX, target.DpiScaleY) / 1600);
        var flattened = geometry.GetFlattenedPathGeometry(tolerance, ToleranceType.Absolute);
        foreach (var segment in flattened.Figures[0].Segments)
            segment.IsSmoothJoin = false;

        var pen = new Pen(new SolidColorBrush(Color.FromRgb(255, 0, 0)), 2)
        {
            DashStyle = new DashStyle([1, 2, 3], 0.625),
            DashCap = PenLineCap.Round,
        };

        byte[] Paint(PathGeometry path)
        {
            target.SetFullInvalidation();
            long deadline = Environment.TickCount64 + 2000;
            while (!target.TryBeginDraw())
            {
                Assert.True(Environment.TickCount64 < deadline);
                Thread.Sleep(1);
            }
            target.Clear(0, 0, 0, 1);
            drawing.DrawGeometry(null, pen, path);
            Assert.Equal(JaliumResult.Ok, target.RequestReadback());
            Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
            var pixels = new byte[Width * Height * 4];
            Assert.Equal(JaliumResult.Ok, target.FetchReadback(pixels, Width * 4u, out _, out _));
            return pixels;
        }

        var reference = Paint(flattened);
        Assert.Contains(Enumerable.Range(0, Width * Height), index => reference[index * 4 + 2] > 0);
        Assert.Equal(reference, Paint(geometry));

        geometry.Freeze();
        Assert.Equal(reference, Paint(geometry));
        Assert.Equal(reference, Paint(geometry));

        drawing.Offset = new Point(-1.25, 2.375);
        Assert.Equal(Paint(flattened), Paint(geometry));

        target.SetDpi(120, 120);
        Assert.Equal(Paint(geometry.Clone()), Paint(geometry));
    }

    private static void Verify(RenderBackend backend)
    {
        using var window = new HiddenNativeWindow(Width, Height);
        using var context = new RenderContext(backend, GpuPreference.Auto,
            RenderingEngine.Impeller);
        using var target = context.CreateRenderTarget(window.Hwnd, Width, Height);
        using var drawing = new RenderTargetDrawingContext(target, context);
        using var nativeBrush = context.CreateSolidBrush(1, 0, 0, 0.6f);
        Point[] endpoints = [new(8, 20), new(88, 20), new(48, 8), new(48, 32), new(8, 20), new(88, 20)];

        byte[] Paint(bool direct, double offset, PenLineCap dashCap = PenLineCap.Flat,
            bool batched = false, bool allZero = false, double[]? pattern = null)
        {
            pattern ??= [1, 2, 3];
            target.SetFullInvalidation();
            var deadline = Environment.TickCount64 + 2000;
            while (!target.TryBeginDraw())
            {
                Assert.True(Environment.TickCount64 < deadline);
                Thread.Sleep(1);
            }
            target.Clear(0, 0, 0, 1);
            if (direct)
            {
                var pen = new Pen(new SolidColorBrush(Color.FromArgb(153, 255, 0, 0)), 4)
                {
                    DashStyle = allZero
                        ? new DashStyle([0, 0], offset)
                        : new DashStyle(pattern, offset),
                    DashCap = dashCap,
                    StartLineCap = PenLineCap.Square,
                };
                if (batched)
                    drawing.DrawLines(pen, endpoints);
                else
                    for (int i = 0; i < endpoints.Length; i += 2)
                        drawing.DrawLine(pen, endpoints[i], endpoints[i + 1]);
            }
            else
            {
                var dashes = allZero ? null : pattern.Select(size => (float)(size * 4)).ToArray();
                var cap = allZero ? PenLineCap.Square : dashCap;
                for (int i = 0; i < endpoints.Length; i += 2)
                {
                    var start = endpoints[i];
                    var end = endpoints[i + 1];
                    target.StrokePath((float)start.X, (float)start.Y, [0, (float)end.X, (float)end.Y], nativeBrush, 4,
                        closed: false, lineCap: (int)cap, dashPattern: dashes, dashOffset: (float)(offset * 4));
                }
            }
            Assert.Equal(JaliumResult.Ok, target.RequestReadback());
            Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
            var pixels = new byte[Width * Height * 4];
            Assert.Equal(JaliumResult.Ok,
                target.FetchReadback(pixels, Width * 4u, out _, out _));
            return pixels;
        }

        foreach (var dashCap in new[] { PenLineCap.Flat, PenLineCap.Square, PenLineCap.Round })
        {
            foreach (var offset in new[] { 0.0, -1000.0, 1000.0 })
            {
                var expected = Paint(false, offset, dashCap);
                Assert.Equal(expected, Paint(true, offset, dashCap));
                Assert.Equal(expected, Paint(true, offset, dashCap, batched: true));
            }
        }
        var solidReference = Paint(false, 0, PenLineCap.Round, allZero: true);
        Assert.Equal(solidReference, Paint(true, 0, PenLineCap.Round, allZero: true));
        Assert.Equal(solidReference, Paint(true, 0, PenLineCap.Round, batched: true, allZero: true));
        var longPattern = Enumerable.Range(1, 33).Select(value => 0.25 + value * 0.03).ToArray();
        var longReference = Paint(false, 0.5, pattern: longPattern);
        Assert.Equal(longReference, Paint(true, 0.5, pattern: longPattern));
        Assert.Equal(longReference, Paint(true, 0.5, batched: true, pattern: longPattern));
    }
}
