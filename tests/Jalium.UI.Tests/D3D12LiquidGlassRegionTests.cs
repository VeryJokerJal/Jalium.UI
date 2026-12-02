using Jalium.UI.Interop;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class D3D12LiquidGlassRegionTests
{
    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public void PartialDrawPreservesRefractionAcrossDamageBoundary()
    {
        const int width = 420;
        const int height = 300;
        const float toDip = 96f / 144f;
        const int clipX = 216;
        const int clipY = 72;
        const int clipWidth = 69;
        const int clipHeight = 132;

        using var window = new HiddenNativeWindow(width, height);
        using var context = new RenderContext(RenderBackend.D3D12);
        using var target = context.CreateRenderTarget(window.Hwnd, width, height);
        using var blue = context.CreateSolidBrush(0.04f, 0.15f, 0.85f, 1);
        using var gold = context.CreateSolidBrush(0.9f, 0.72f, 0.11f, 1);
        target.SetDpi(144, 144);

        var background = Render(drawGlass: false, clip: false);
        var full = Render(drawGlass: true, clip: false);
        var partial = Render(drawGlass: true, clip: true);

        int changedChannels = 0;
        int maximumDifference = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool inClip = x >= clipX && x < clipX + clipWidth &&
                              y >= clipY && y < clipY + clipHeight;
                int pixel = (y * width + x) * 4;
                for (int channel = 0; channel < 4; channel++)
                {
                    int i = pixel + channel;
                    if (inClip)
                    {
                        maximumDifference = Math.Max(maximumDifference, Math.Abs(full[i] - partial[i]));
                        if (background[i] != full[i])
                            changedChannels++;
                    }
                    else
                    {
                        Assert.Equal(background[i], partial[i]);
                    }
                }
            }
        }
        Assert.True(changedChannels > 1000, "The clip must intersect visibly refracted pixels.");
        Assert.InRange(maximumDifference, 0, 1);

        byte[] Render(bool drawGlass, bool clip)
        {
            Assert.True(target.TryBeginDraw());
            target.Clear(0.08f, 0.1f, 0.12f, 1);
            for (int y = 0; y < 10; y++)
            {
                for (int x = 0; x < 15; x++)
                    target.FillRectangle(x * 28 * toDip, y * 30 * toDip, 28 * toDip, 30 * toDip,
                        (x + y) % 2 == 0 ? blue : gold);
            }

            if (clip)
                target.PushClip(clipX * toDip, clipY * toDip, clipWidth * toDip, clipHeight * toDip);
            if (drawGlass)
                target.DrawLiquidGlass(38.5f, 62.75f, 202, 58, 24,
                    blurRadius: 11, refractionAmount: 39, chromaticAberration: 1.15f);
            if (clip)
                target.PopClip();

            Assert.Equal(JaliumResult.Ok, target.RequestReadback());
            Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
            var pixels = new byte[width * height * 4];
            Assert.Equal(JaliumResult.Ok, target.FetchReadback(pixels, width * 4u, out _, out _));
            return pixels;
        }
    }
}
