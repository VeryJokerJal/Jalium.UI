using System.Diagnostics;
using System.Runtime.InteropServices;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using ShapePath = Jalium.UI.Shapes.Path;
using static ControlAotSmoke;

// Real HWND/swapchain coverage for the small rotated stroke that exposed the
// Vulkan path/clip regression. No software bitmap, reflection, or backend skip.
internal static partial class GpuGeometryAotSmoke
{
    private const int SurfaceSize = 96;

    internal static void Run()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("GPU geometry acceptance requires the Windows native backends.");

        var failures = new List<string>();
        int passed = 0;
        foreach (var backend in new[] { RenderBackend.Vulkan, RenderBackend.D3D12 })
        foreach (var engine in new[] { RenderingEngine.Impeller, RenderingEngine.Vello })
        {
            try { RunCombination(backend, engine, ref passed); }
            catch (Exception exception)
            {
                var failure = $"{backend}/{engine}: {exception}";
                failures.Add(failure);
                Console.WriteLine($"GPU GEOMETRY FAIL {failure}");
            }
        }

        Check(failures.Count == 0 && passed == 20,
            $"GPU geometry acceptance completed {passed}/20 angles; {failures.Count} backend/engine combinations failed." +
            Environment.NewLine + string.Join(Environment.NewLine, failures));
        Console.WriteLine("GPU geometry NativeAOT smoke passed (20/20: Vulkan/D3D12, Impeller/Vello, 0/30/45/60/90 degrees; native HWND readback)");
    }

    private static void RunCombination(RenderBackend backend, RenderingEngine engine, ref int passed)
    {
        using var window = new HiddenNativeWindow(SurfaceSize, SurfaceSize);
        using var context = new RenderContext(backend, GpuPreference.Auto, engine);
        Check(context.Backend == backend,
            $"Requested {backend} but created {context.Backend}; software fallback cannot satisfy GPU acceptance");
        Check(context.DefaultRenderingEngine == engine,
            $"Requested {engine} but native context selected {context.DefaultRenderingEngine}");
        using var target = context.CreateRenderTarget(window.Hwnd, SurfaceSize, SurfaceSize);
        Check(target.IsValid && target.Backend == backend && target.RenderingEngine == engine,
            $"GPU target mismatch: valid={target.IsValid}, backend={target.Backend}, engine={target.RenderingEngine}; expected={backend}/{engine}");
        target.SetDpi(96, 96);
        using var fixture = new ChevronFixture();
        byte[]? previous = null;

        foreach (var angle in new[] { 0d, 30d, 45d, 60d, 90d })
        {
            string label = $"{backend}/{engine}/{angle}";
            fixture.Arrow.RenderTransformOrigin = new Point(0.5, 0.5);
            fixture.Arrow.RenderTransform = new RotateTransform(angle);
            fixture.AssertCentered(label);
            var clip = fixture.ClipInRoot();
            var pixels = Render(fixture.Root, target, context, label);
            Check(target.Backend == backend && target.RenderingEngine == engine,
                $"{label}: native target changed backend/engine during rendering");
            int visible = CountVisibleInsideClip(pixels, clip, label);
            int changed = previous is null ? 0 : CountChangedPixels(previous, pixels);
            Check(previous is null || changed > 0,
                $"{label}: changing the chevron angle did not change the native readback");
            previous = pixels;
            passed++;
            Console.WriteLine($"GPU GEOMETRY PASS {label}: visible={visible}, changed={changed}, clip={clip}, native target={target.Backend}/{target.RenderingEngine}");
        }
    }

    private static byte[] Render(Border root, RenderTarget target, RenderContext context, string label)
    {
        // Match the main regression's two presented frames before readback.
        for (int frame = 0; frame < 2; frame++)
        {
            target.SetFullInvalidation();
            var wait = Stopwatch.StartNew();
            while (!target.TryBeginDraw())
            {
                Check(wait.Elapsed < TimeSpan.FromSeconds(5), $"{label}: GPU render target was not ready");
                Thread.Sleep(1);
            }
            target.Clear(0, 0, 0);
            using (var drawing = new RenderTargetDrawingContext(target, context))
                root.Render(drawing);
            if (frame == 1)
                Check(target.RequestReadback() == JaliumResult.Ok, $"{label}: GPU readback request failed");
            Check(target.TryEndDraw() == JaliumResult.Ok, $"{label}: GPU frame submission/present failed");
        }

        var pixels = new byte[SurfaceSize * SurfaceSize * 4];
        var result = target.FetchReadback(pixels, SurfaceSize * 4u, out var width, out var height);
        Check(result == JaliumResult.Ok && width == SurfaceSize && height == SurfaceSize,
            $"{label}: GPU readback failed or changed dimensions: result={result}, size={width}x{height}");
        return pixels;
    }

    private static int CountVisibleInsideClip(byte[] pixels, Rect clip, string label)
    {
        Check(clip.Width > 0 && clip.Height > 0 && clip.Left >= 0 && clip.Top >= 0 &&
            clip.Right <= SurfaceSize && clip.Bottom <= SurfaceSize,
            $"{label}: actual chevron slot is outside its native surface: {clip}");
        int visible = 0;
        for (int y = 0; y < SurfaceSize; y++)
        for (int x = 0; x < SurfaceSize; x++)
        {
            int index = (y * SurfaceSize + x) * 4;
            if (pixels[index] <= 80 || pixels[index + 1] <= 80 || pixels[index + 2] <= 80)
                continue;
            visible++;
            Check(x + 0.5 >= clip.Left && x + 0.5 < clip.Right &&
                y + 0.5 >= clip.Top && y + 0.5 < clip.Bottom,
                $"{label}: chevron painted white pixel ({x},{y}) outside its actual ClipToBounds slot {clip}");
        }
        Check(visible >= 8, $"{label}: rotated chevron only painted {visible} visible white pixels (minimum 8)");
        return visible;
    }

    private static int CountChangedPixels(byte[] before, byte[] after)
    {
        int changed = 0;
        for (int index = 0; index < after.Length; index += 4)
            if (before[index] != after[index] || before[index + 1] != after[index + 1] || before[index + 2] != after[index + 2])
                changed++;
        return changed;
    }

    private sealed class ChevronFixture : IDisposable
    {
        internal Border Root { get; }
        internal ShapePath Arrow { get; }
        private Border Slot { get; }

        internal ChevronFixture()
        {
            Arrow = new ShapePath
            {
                Name = "PART_Chevron",
                Data = Geometry.Parse("M9 18l6-6-6-6"),
                Stroke = Brushes.White,
                StrokeThickness = 1.5,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Width = 7,
                Height = 11,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Slot = new Border
            {
                Width = 20, Height = 20, ClipToBounds = true, Child = Arrow,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            var template = new ControlTemplate(typeof(Expander));
            template.SetVisualTree(() => new StackPanel
            {
                Children =
                {
                    new Border { Name = "PART_HeaderBorder", Height = 28, Padding = new Thickness(8, 4, 8, 4), Child = Slot },
                    new Border { Name = "PART_ContentBorder", Height = 48 },
                },
            });
            // Initial collapsed state applies the template without starting an
            // animation. Each angle below uses the public transform API directly.
            var expander = new Expander { IsExpanded = false, Template = template };
            Root = new Border
            {
                Width = SurfaceSize, Height = SurfaceSize, Padding = new Thickness(8),
                Background = Brushes.Black, Child = expander
            };
            Root.Measure(new Size(SurfaceSize, SurfaceSize));
            Root.Arrange(new Rect(0, 0, SurfaceSize, SurfaceSize));
            Check(expander.TemplateRootInternal is not null && Arrow.ActualWidth == 7 && Arrow.ActualHeight == 11 &&
                Slot.ActualWidth == 20 && Slot.ActualHeight == 20 && Slot.ClipToBounds,
                "Chevron fixture did not realize the original path and clipped slot dimensions");
        }

        internal void AssertCentered(string label)
        {
            var transform = Arrow.TransformToVisual(Slot)
                ?? throw new InvalidOperationException($"{label}: chevron is detached from its clipping slot");
            var bounds = transform.TransformBounds(new Rect(0, 0, Arrow.ActualWidth, Arrow.ActualHeight));
            Check(Math.Abs(bounds.Left + bounds.Width / 2 - Slot.ActualWidth / 2) <= 0.01 &&
                Math.Abs(bounds.Top + bounds.Height / 2 - Slot.ActualHeight / 2) <= 0.01,
                $"{label}: rotated chevron moved away from its actual slot center: {bounds}");
        }

        internal Rect ClipInRoot()
        {
            var transform = Slot.TransformToVisual(Root)
                ?? throw new InvalidOperationException("Chevron clipping slot is detached from the render root");
            return transform.TransformBounds(new Rect(0, 0, Slot.ActualWidth, Slot.ActualHeight));
        }

        public void Dispose() => Root.Child = null;
    }

    private sealed partial class HiddenNativeWindow : IDisposable
    {
        private nint _handle;

        internal HiddenNativeWindow(int width, int height)
        {
            // A hidden real top-level HWND, not HWND_MESSAGE: the GPU backend
            // must create an actual swapchain surface for the readback above.
            _handle = CreateWindowExW(0, "Static", null, 0x8000_0000,
                0, 0, width, height, nint.Zero, nint.Zero, nint.Zero, nint.Zero);
            Check(_handle != nint.Zero, $"CreateWindowExW failed: {Marshal.GetLastPInvokeError()}");
        }

        internal nint Hwnd => _handle;

        public void Dispose()
        {
            var handle = _handle;
            _handle = nint.Zero;
            if (handle != nint.Zero)
                Check(DestroyWindow(handle), $"DestroyWindow failed: {Marshal.GetLastPInvokeError()}");
        }

        [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial nint CreateWindowExW(uint exStyle, string className, string? windowName, uint style,
            int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DestroyWindow(nint window);
    }
}
