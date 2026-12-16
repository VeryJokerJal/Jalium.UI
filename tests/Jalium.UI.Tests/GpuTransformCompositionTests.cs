using Jalium.UI.Interop;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class GpuTransformCompositionTests
{
    private const int Width = 192;
    private const int Height = 160;
    private static readonly Point DrawingOffset = new(32, 24);
    private static readonly Rect LocalClip = new(0, 0, 32, 32);

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public void D3D12_Impeller_NestedTransformsPreserveOffsetClipAndDpi() =>
        AssertComposition(RenderBackend.D3D12, RenderingEngine.Impeller);

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public void D3D12_Vello_NestedTransformsPreserveOffsetClipAndDpi() =>
        AssertComposition(RenderBackend.D3D12, RenderingEngine.Vello);

    [RequiresWindowsBackendFact(RenderBackend.Vulkan)]
    public void Vulkan_Impeller_NestedTransformsPreserveOffsetClipAndDpi() =>
        AssertComposition(RenderBackend.Vulkan, RenderingEngine.Impeller);

    [RequiresWindowsBackendFact(RenderBackend.Vulkan)]
    public void Vulkan_Vello_NestedTransformsPreserveOffsetClipAndDpi() =>
        AssertComposition(RenderBackend.Vulkan, RenderingEngine.Vello);

    private static void AssertComposition(RenderBackend backend, RenderingEngine engine)
    {
        using var window = new HiddenNativeWindow(Width, Height);
        using var context = new RenderContext(backend, GpuPreference.Auto, engine);
        using var target = context.CreateRenderTarget(window.Hwnd, Width, Height);
        Assert.Equal(engine, target.RenderingEngine);

        // Neither leg is axis-aligned, so the polygon route cannot hide a
        // composition error by snapping its source coordinates. Flat endpoints
        // also ensure that separately painted round caps cannot satisfy the
        // visibility assertions when the actual stroke has left the clip.
        var path = Geometry.Parse("M2 24L16 8L36 24");
        var pen = new Pen(Brushes.White, 3);
        var outer = new ScaleTransform(1.4, 0.8, 16, 16);

        foreach (var dpi in new[] { 96f, 144f })
        {
            target.SetDpi(dpi, dpi);
            foreach (var angle in new[] { 30d, 60d })
            {
                var inner = new RotateTransform(angle, 16, 16);
                var composed = inner.Value * outer.Value;
                var label = $"{backend}/{engine}/{dpi} DPI/{angle} degrees";
                var nested = Capture(separatelyPushed: true);
                var flattened = Capture(separatelyPushed: false);

                // A once-composed matrix gives the same geometry without
                // exercising native stack composition. Permit only byte-level
                // AA rounding from the float matrix uploads, not shifted ink.
                var greatestDifference = 0;
                for (var i = 0; i < nested.Length; i++)
                    greatestDifference = Math.Max(greatestDifference,
                        Math.Abs(nested[i] - flattened[i]));
                Assert.True(greatestDifference <= 3,
                    $"{label}: nested and composed native pixels differ by {greatestDifference}.");

                var scale = dpi / 96d;
                foreach (var midpoint in new[] { new Point(9, 16), new Point(26, 16) })
                {
                    var mapped = composed.Transform(midpoint);
                    var x = (int)Math.Floor((mapped.X + DrawingOffset.X) * scale);
                    var y = (int)Math.Floor((mapped.Y + DrawingOffset.Y) * scale);
                    var index = (y * Width + x) * 4;
                    Assert.True(IsWhite(nested, index),
                        $"{label}: stroke body is missing at its transformed midpoint ({x},{y}).");
                }

                var whiteCount = 0;
                for (var y = 0; y < Height; y++)
                {
                    for (var x = 0; x < Width; x++)
                    {
                        if (!IsWhite(nested, (y * Width + x) * 4)) continue;
                        whiteCount++;
                        Assert.True(
                            x + 0.5 >= DrawingOffset.X * scale &&
                            x + 0.5 < (DrawingOffset.X + LocalClip.Width) * scale &&
                            y + 0.5 >= DrawingOffset.Y * scale &&
                            y + 0.5 < (DrawingOffset.Y + LocalClip.Height) * scale,
                            $"{label}: stroke escaped its parent clip at ({x},{y}).");
                    }
                }
                Assert.True(whiteCount >= 8, $"{label}: only {whiteCount} stroke pixels were visible.");

                // The local path really crosses the left clip boundary. A
                // completely contained fixture would not test clipping at all.
                Assert.True(composed.Transform(new Point(2, 24)).X < LocalClip.Left);

                var sentinel = ((int)(8 * scale) * Width + (int)(8 * scale)) * 4;
                Assert.True(nested[sentinel] > 200 && nested[sentinel + 1] < 8 && nested[sentinel + 2] < 8,
                    $"{label}: popping the nested state did not restore the untransformed sentinel.");

                byte[] Capture(bool separatelyPushed)
                {
                    for (var frame = 0; frame < 2; frame++)
                    {
                        target.SetFullInvalidation();
                        var wait = System.Diagnostics.Stopwatch.StartNew();
                        while (!target.TryBeginDraw())
                        {
                            Assert.True(wait.ElapsedMilliseconds < 1000,
                                $"{label}: GPU target remained busy.");
                            Thread.Sleep(1);
                        }
                        target.Clear(0, 0, 0);
                        using (var drawing = new RenderTargetDrawingContext(target, context))
                        {
                            drawing.Offset = DrawingOffset;
                            drawing.PushClip(new RectangleGeometry(LocalClip));
                            if (separatelyPushed)
                            {
                                drawing.PushTransform(outer);
                                drawing.PushTransform(inner);
                            }
                            else
                            {
                                drawing.PushTransform(new MatrixTransform(composed));
                            }
                            drawing.DrawGeometry(null, pen, path);
                            drawing.Pop();
                            if (separatelyPushed) drawing.Pop();
                            drawing.Pop();
                            drawing.Offset = default;
                            drawing.DrawRectangle(Brushes.Blue, null, new Rect(4, 4, 8, 8));
                        }
                        if (frame == 1) Assert.Equal(JaliumResult.Ok, target.RequestReadback());
                        Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
                    }

                    var pixels = new byte[Width * Height * 4];
                    Assert.Equal(JaliumResult.Ok,
                        target.FetchReadback(pixels, Width * 4u, out var width, out var height));
                    Assert.Equal(Width, width);
                    Assert.Equal(Height, height);
                    return pixels;
                }
            }
        }
    }

    private static bool IsWhite(byte[] pixels, int index) =>
        pixels[index] > 80 && pixels[index + 1] > 80 && pixels[index + 2] > 80;
}
