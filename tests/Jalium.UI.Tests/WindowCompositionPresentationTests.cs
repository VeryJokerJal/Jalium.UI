using Jalium.UI.Interop;
using Jalium.UI.Interop.Win32;
using Jalium.UI.Threading;
using System.Runtime.InteropServices;
using System.Text;
using static Jalium.UI.Interop.Win32.Win32Methods;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class WindowCompositionPresentationTests
{
    [DesktopCompositionFact]
    public void LeftEdgeDrag_KeepsRightAlignedPixelsStationaryThroughReleaseBeforeFinalPresent()
    {
        DispatcherWindowsCompositionTests.RunOnThread(() =>
        {
            var oldDpi = SetThreadDpiAwarenessContext(-4); // Physical desktop pixels.
            var screen = Win32GdiMethods.GetDC(0);
            try
            {
                Dispatcher.CurrentDispatcher.CoreDispatcher.EnsureWindowsCompositionQueue();
                using var window = new HiddenNativeWindow(320, 96, 0x08200088); // NOACTIVATE | NOREDIRECTIONBITMAP | TOOLWINDOW | TOPMOST
                using var context = new RenderContext(RenderBackend.D3D12);
                using var marker = context.CreateSolidBrush(0, 1, 1, 1);
                using var target = context.CreateRenderTargetForComposition(window.Hwnd, 320, 96);
                var center = MonitorCenter(window.Hwnd);
                int right = center.X + 160, top = center.Y - 48;
                const int height = 96;
                const uint cyan = 0x00FFFF00; // COLORREF
                Move(320);
                WaitForFirstFrame(() => Draw(320), () => GetPixel(screen, right - 24, top + 48) == cyan);
                CheckMarker();

                _ = SendMessage(window.Hwnd, 0x0231, 0, 0); // WM_ENTERSIZEMOVE
                var bounds = new RECT { left = right - 320, top = top, right = right, bottom = top + height };
                _ = SendSizingMessage(window.Hwnd, 0x0214, 1, ref bounds); // WMSZ_LEFT
                int lastWidth = 320;
                for (int i = 0; i < 64; i++)
                {
                    lastWidth = 320 + (int)(70 * Math.Sin(i * 0.3));
                    Move(lastWidth);
                    Draw(lastWidth);
                    CheckMarker();
                }

                // USER32 finishes the drag before the renderer submits its final
                // size. The previous frame must stay pinned during this interval.
                Move(416);
                _ = SendMessage(window.Hwnd, 0x0232, 0, 0); // WM_EXITSIZEMOVE
                Settle();
                CheckMarker();
                Assert.Equal(cyan, GetPixel(screen, right - lastWidth + 16, top + 12));
                Assert.Equal(0u, GetPixel(screen, right - 416 + 16, top + 12));
                for (int i = 0; i < 4; i++) Draw(416); // Drain through the handoff to the ordinary swap chain.
                Settle();
                CheckMarker();
                Assert.Equal(cyan, GetPixel(screen, right - 416 + 16, top + 12));
                Assert.Equal(0u, GetPixel(screen, right - lastWidth + 16, top + 12));

                void Move(int width) =>
                    Assert.True(SetWindowPos(window.Hwnd, -1, right - width, top, width, height, 0x0050));

                void Draw(int width)
                {
                    Assert.Equal(JaliumResult.Ok, target.Resize(width, height));
                    target.SetFullInvalidation();
                    target.BeginDraw();
                    target.Clear(0, 0, 0, 1);
                    target.FillRectangle(width - 26, 0, 4, height, marker);
                    target.FillRectangle(12, 8, 8, 8, marker);
                    Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
                }

                void CheckMarker()
                {
                    Assert.Equal(cyan, GetPixel(screen, right - 24, top + 48));
                    Assert.Equal(0u, GetPixel(screen, right - 29, top + 48));
                    Assert.Equal(0u, GetPixel(screen, right - 19, top + 48));
                }
            }
            finally
            {
                _ = Win32GdiMethods.ReleaseDC(0, screen);
                _ = SetThreadDpiAwarenessContext(oldDpi);
            }
        });
    }

    [DesktopCompositionFact]
    public void ResizeBeforeNextFrame_ExtendsOnlyTheDisplayedEdgePixelsInAllEightDirections() =>
        CheckDelayedResizeFrames([1, 2, 3, 4, 5, 6, 7, 8], 0);

    [DesktopCompositionFact]
    public void TopEdgeDrag_KeepsTheManagedCaptionAtTheTopWhenThePreviousFrameIsTallerOrShorter() =>
        CheckDelayedResizeFrames([3, 4, 5], 18);

    private static void CheckDelayedResizeFrames(int[] edges, int captionHeight)
    {
        DispatcherWindowsCompositionTests.RunOnThread(() =>
        {
            var oldDpi = SetThreadDpiAwarenessContext(-4);
            var screen = Win32GdiMethods.GetDC(0);
            try
            {
                Dispatcher.CurrentDispatcher.CoreDispatcher.EnsureWindowsCompositionQueue();
                using var window = new HiddenNativeWindow(192, 128, 0x08200088);
                using var context = new RenderContext(RenderBackend.D3D12);
                using var target = context.CreateRenderTargetForComposition(window.Hwnd, 192, 128);
                using var title = context.CreateSolidBrush(1, 0, 0, 1);
                using var sidebar = context.CreateSolidBrush(0, 1, 0, 1);
                using var border = context.CreateSolidBrush(0, 0, 1, 1);
                using var marker = context.CreateSolidBrush(1, 1, 1, 1);
                var center = MonitorCenter(window.Hwnd);
                byte[] reference = [];
                if (captionHeight > 0)
                    Assert.True(SetProp(window.Hwnd, "Jalium.UI.LiveResizeCaptionHeight", captionHeight));
                foreach (int edge in edges)
                {
                    var initial = Bounds(0);
                    Move(initial);
                    WaitForFirstFrame(() => Draw(initial),
                        () => GetPixel(screen, center.X, initial.top + 8) == 0xFFFFFF);
                    Check(initial, initial);
                    _ = SendMessage(window.Hwnd, 0x0231, 0, 0); // WM_ENTERSIZEMOVE
                    var grown = Bounds(24);
                    _ = SendSizingMessage(window.Hwnd, 0x0214, edge, ref grown);
                    Move(grown);
                    Check(initial, grown); // Still showing the original flip.
                    Draw(grown);
                    Check(grown, grown);
                    var larger = Bounds(42);
                    Move(larger);
                    Check(grown, larger); // Now showing the intermediate drawing surface.
                    var smaller = Bounds(-8);
                    Move(smaller);
                    _ = SendMessage(window.Hwnd, 0x0232, 0, 0); // WM_EXITSIZEMOVE
                    Check(grown, smaller);
                    for (int i = 0; i < 4; i++) Draw(smaller);
                    Check(smaller, smaller);

                    RECT Bounds(int delta) => new()
                    {
                        left = center.X - 96 - (edge is 1 or 4 or 7 ? delta : 0),
                        top = center.Y - 64 - (edge is 3 or 4 or 5 ? delta : 0),
                        right = center.X + 96 + (edge is 2 or 5 or 8 ? delta : 0),
                        bottom = center.Y + 64 + (edge is 6 or 7 or 8 ? delta : 0)
                    };

                    void Check(RECT frame, RECT client)
                    {
                        Settle();
                        int middle = (frame.left + frame.right) / 2;
                        int middleY = (frame.top + frame.bottom) / 2;
                        foreach (int y in new[] { client.top + 8, client.top + 18, client.top + 21, middleY - 1, middleY, client.bottom - 9 })
                        foreach (int x in new[] { client.left + 8, middle - 1, middle, middle + 1, client.right - 9 })
                        {
                            int sourceX = Math.Clamp(x, frame.left, frame.right - 1);
                            int sourceY = y < client.top + captionHeight
                                ? frame.top + y - client.top
                                : Math.Clamp(y, frame.top + captionHeight, frame.bottom - 1);
                            int pixel = ((sourceY - frame.top) * (frame.right - frame.left) + sourceX - frame.left) * 4;
                            uint expected = (uint)(reference[pixel] << 16 | reference[pixel + 1] << 8 | reference[pixel + 2]);
                            uint actual = GetPixel(screen, x, y);
                            Assert.True(actual == expected, $"Edge {edge}, desktop ({x}, {y}): expected {expected:X6}, got {actual:X6}.");
                        }
                    }
                }

                void Move(RECT r) => Assert.True(SetWindowPos(window.Hwnd, -1, r.left, r.top,
                    r.right - r.left, r.bottom - r.top, 0x0050));

                void Draw(RECT r)
                {
                    int width = r.right - r.left, height = r.bottom - r.top;
                    Assert.Equal(JaliumResult.Ok, target.Resize(width, height));
                    target.SetFullInvalidation();
                    target.BeginDraw();
                    target.Clear(0, 0, 0, 1);
                    target.FillRectangle(0, 0, width, 18, title);
                    target.FillRectangle(0, 18, 12, height - 18, sidebar);
                    target.FillRectangle(width - 1, 0, 1, height, border);
                    target.FillRectangle(0, height - 1, width, 1, border);
                    target.FillRectangle(0, height / 2, 1, 1, border);
                    target.FillRectangle(width / 2 - 1, 0, 1, 1, border);
                    target.FillRectangle(width / 2 - 12, 6, 24, 3, marker);
                    target.FillRectangle(width / 2, 0, 1, height, marker);
                    Assert.Equal(JaliumResult.Ok, target.RequestReadback());
                    Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
                    reference = new byte[width * height * 4];
                    Assert.Equal(JaliumResult.Ok, target.FetchReadback(reference, (uint)width * 4, out _, out _));
                }
            }
            finally
            {
                _ = Win32GdiMethods.ReleaseDC(0, screen);
                _ = SetThreadDpiAwarenessContext(oldDpi);
            }
        });
    }

    private static POINT MonitorCenter(nint window)
    {
        var monitor = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        Assert.True(GetMonitorInfo(MonitorFromWindow(window, 2), ref monitor));
        return new POINT { X = (monitor.rcWork.left + monitor.rcWork.right) / 2, Y = (monitor.rcWork.top + monitor.rcWork.bottom) / 2 };
    }

    private static void Settle()
    {
        for (int i = 0; i < 4; i++)
        {
            while (PeekMessage(out var message, 0, 0, 0, 1)) _ = DispatchMessage(ref message);
            Assert.Equal(0, DwmFlush());
        }
    }

    private static void WaitForFirstFrame(Action draw, Func<bool> visible)
    {
        Assert.True(SpinWait.SpinUntil(() =>
        {
            draw();
            Settle();
            return visible();
        }, TimeSpan.FromSeconds(3)), "The initial composition frame did not become visible on the desktop.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Window;
        public uint Message;
        public nint WParam, LParam;
        public uint Time;
        public POINT Point;
        public uint Private;
    }
    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    private static extern bool PeekMessage(out NativeMessage message, nint hwnd, uint first, uint last, uint remove);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern nint DispatchMessage(ref NativeMessage message);

    private sealed class DesktopCompositionFactAttribute : FactAttribute
    {
        public DesktopCompositionFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("JALIUM_TEST_DESKTOP_PIXELS") != "1")
                Skip = "Set JALIUM_TEST_DESKTOP_PIXELS=1 on an unlocked Windows desktop to sample actual compositor output.";
            else if (!BackendAvailabilityProbe.IsAvailable(RenderBackend.D3D12, out string reason))
                Skip = reason;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
    [DllImport("user32.dll", EntryPoint = "SetPropW", CharSet = CharSet.Unicode)]
    private static extern bool SetProp(nint window, string name, nint value);
    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(nint dc, int x, int y);
    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint awareness);

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public void CompositionResize_UsesParentWindowAcrossRepeatedDragsAndTargetRecreation()
    {
        DispatcherWindowsCompositionTests.RunOnThread(() =>
        {
            Dispatcher.CurrentDispatcher.CoreDispatcher.EnsureWindowsCompositionQueue();
            using var window = new HiddenNativeWindow(640, 480, 0x00200000);
            using var context = new RenderContext(RenderBackend.D3D12);
            using var marker = context.CreateSolidBrush(0, 1, 1, 1);
            const uint positionFlags = 0x0014; // SWP_NOZORDER | SWP_NOACTIVATE
            for (int round = 0; round < 2; round++)
            {
                using var target = context.CreateRenderTargetForComposition(window.Hwnd, 640, 480);
                foreach (int edge in new[] { 1, 3, 4, 5, 7 }) // Left, top, top-left, top-right, bottom-left.
                {
                    Assert.True(SetWindowPos(window.Hwnd, 0, 300, 200, 640, 480, positionFlags));
                    Assert.Equal(JaliumResult.Ok, target.Resize(640, 480));
                    Draw(640, 480);
                    _ = SendMessage(window.Hwnd, 0x0231, 0, 0); // WM_ENTERSIZEMOVE

                    bool fixedRight = edge is 1 or 4 or 7;
                    bool fixedBottom = edge is 3 or 4 or 5;
                    foreach (int delta in new[] { 80, -60 })
                    {
                        int width = fixedRight ? 640 + delta : 640;
                        int height = fixedBottom ? 480 + delta : 480;
                        int left = fixedRight ? 300 - delta : 300;
                        int top = fixedBottom ? 200 - delta : 200;
                        var bounds = new RECT { left = left, top = top, right = left + width, bottom = top + height };
                        _ = SendSizingMessage(window.Hwnd, 0x0214, edge, ref bounds);
                        Assert.True(SetWindowPos(window.Hwnd, 0, left, top, width, height, positionFlags));
                        Assert.False(HasResizeHost(window.Hwnd));
                        Assert.Equal(JaliumResult.Ok, target.Resize(width, height));
                        Draw(width, height);
                    }

                    Assert.True(target.TryCreateWebViewCompositionVisual(out nint visual));
                    try { Assert.False(HasResizeHost(window.Hwnd)); }
                    finally { target.DestroyWebViewCompositionVisual(visual); }

                    _ = SendMessage(window.Hwnd, 0x0232, 0, 0); // WM_EXITSIZEMOVE
                    Assert.False(HasResizeHost(window.Hwnd));
                    Draw(target.Width, target.Height);
                }

                void Draw(int width, int height)
                {
                    target.SetFullInvalidation();
                    Assert.True(target.TryBeginDraw());
                    target.Clear(0.1f, 0.2f, 0.3f, 1);
                    target.FillRectangle(0, 0, 24, 24, marker);
                    Assert.Equal(JaliumResult.Ok, target.RequestReadback());
                    Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
                    int stride = width * 4;
                    var pixels = new byte[stride * height];
                    Assert.Equal(JaliumResult.Ok, target.FetchReadback(pixels, (uint)stride, out int capturedWidth, out int capturedHeight));
                    Assert.Equal(width, capturedWidth);
                    Assert.Equal(height, capturedHeight);
                    Assert.Equal(255, pixels[1]);
                    Assert.Equal(255, pixels[0]);
                    Assert.InRange(pixels[(height - 1) * stride + 1], (byte)45, (byte)60);
                }
            }

            Assert.False(HasResizeHost(window.Hwnd));
            Assert.True(IsWindow(window.Hwnd));
        });
    }

    private static bool HasResizeHost(nint owner)
    {
        bool found = false;
        _ = EnumThreadWindows(GetCurrentThreadId(), (window, _) =>
        {
            if (GetWindow(window, 4) != owner) return true; // GW_OWNER
            var className = new StringBuilder(64);
            _ = GetClassName(window, className, className.Capacity);
            found = className.ToString() == "Jalium.UI.CompositionResizeHost";
            return !found;
        }, 0);
        return found;
    }

    private delegate bool EnumWindow(nint window, nint parameter);
    [DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint thread, EnumWindow callback, nint parameter);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int capacity);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendSizingMessage(nint window, uint message, nint edge, ref RECT bounds);

    [RequiresWindowsBackendFact(RenderBackend.Software)]
    public void SoftwareFallback_OnCompositionOnlyWindow_ResizesAndReleasesItsPresentationHost()
    {
        DispatcherWindowsCompositionTests.RunOnThread(() =>
        {
            using var window = new HiddenNativeWindow(320, 240, 0x00200000);
            using var context = new RenderContext(RenderBackend.Software);
            for (int round = 0; round < 2; round++)
            {
                nint host;
                using (var target = context.CreateRenderTarget(window.Hwnd, 320, 240))
                {
                    host = GetWindow(window.Hwnd, 5); // GW_CHILD
                    Assert.NotEqual(0, host);
                    Assert.Equal(0L, GetWindowLong(host, -16) & 0x00C00000); // WS_CAPTION
                    Assert.True(SetWindowPos(window.Hwnd, 0, 0, 0, 460, 300, 0x0016));
                    Assert.True(GetClientRect(host, out var bounds));
                    Assert.Equal(460, bounds.right);
                    Assert.Equal(300, bounds.bottom);
                    Assert.Equal(JaliumResult.Ok, target.Resize(460, 300));
                    target.BeginDraw();
                    target.Clear(0.1f, 0.2f, 0.3f, 1);
                    Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
                }
                Assert.False(IsWindow(host));
                Assert.Equal(0, GetWindow(window.Hwnd, 5));
                Assert.True(IsWindow(window.Hwnd));
                Assert.NotEqual(0L, GetWindowLong(window.Hwnd, -20) & 0x00200000);
            }
        });
    }

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public void HwndAndCompositionTargets_KeepExactPixelsAcrossResizeAndRecreation()
    {
        DispatcherWindowsCompositionTests.RunOnThread(() =>
        {
            Dispatcher.CurrentDispatcher.CoreDispatcher.EnsureWindowsCompositionQueue();
            using var window = new HiddenNativeWindow(640, 480);
            using var context = new RenderContext(RenderBackend.D3D12);
            using var cyan = context.CreateSolidBrush(0, 1, 1, 1);
            foreach (bool composition in new[] { false, true, true })
            {
                using var target = composition
                    ? context.CreateRenderTargetForComposition(window.Hwnd, 320, 240)
                    : context.CreateRenderTarget(window.Hwnd, 320, 240);
                foreach (var (width, height) in new[] { (320, 240), (480, 320), (240, 160), (2300, 700) })
                {
                    Assert.Equal(JaliumResult.Ok, target.Resize(width, height));
                    target.SetFullInvalidation();
                    target.BeginDraw();
                    target.Clear(0.1f, 0.2f, 0.3f, 1);
                    target.FillRectangle(width - 16, height - 12, 8, 4, cyan);
                    Assert.Equal(JaliumResult.Ok, target.RequestReadback());
                    Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
                    var pixels = new byte[width * height * 4];
                    Assert.Equal(JaliumResult.Ok, target.FetchReadback(pixels, (uint)width * 4, out int capturedWidth, out int capturedHeight));
                    Assert.Equal(width, capturedWidth);
                    Assert.Equal(height, capturedHeight);
                    int marker = ((height - 10) * width + width - 12) * 4;
                    Assert.InRange(pixels[marker], (byte)240, byte.MaxValue);
                    Assert.InRange(pixels[marker + 1], (byte)240, byte.MaxValue);
                    Assert.InRange(pixels[marker + 2], (byte)0, (byte)15);
                    Assert.InRange(pixels[2], (byte)20, (byte)32);
                }
            }
        });
    }
}
