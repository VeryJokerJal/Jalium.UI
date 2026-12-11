using Jalium.UI;
using Jalium.UI.Interop;
using static ControlAotSmoke;

internal static class NativeControlRenderingSmoke
{
    internal static byte[] Capture(FrameworkElement element, RenderContext context, int width = 600, int height = 700)
    {
        using var target = context.CreateOffscreenRenderTarget(width, height);
        var drawing = new RenderTargetDrawingContext(target, context);
        try
        {
            Check(target.TryBeginDraw(), "Native offscreen drawing could not begin");
            target.Clear(0, 0, 0, 0);
            element.Render(drawing);
            Check(target.RequestReadback() == JaliumResult.Ok, "Native readback request failed");
            Check(target.TryEndDraw() == JaliumResult.Ok, "Native offscreen drawing did not complete");
            var pixels = new byte[checked(width * height * 4)];
            Check(target.FetchReadback(pixels, checked((uint)width * 4), out var actualWidth, out var actualHeight) == JaliumResult.Ok
                && actualWidth == width && actualHeight == height, "Native rendered surface is incomplete");
            return pixels;
        }
        finally { drawing.Close(); }
    }

    internal static bool HasInk(byte[] pixels)
    {
        for (int index = 3; index < pixels.Length; index += 4)
            if (pixels[index] != 0) return true;
        return false;
    }
}
