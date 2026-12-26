using Jalium.UI.Media.Imaging;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class BitmapDownscaleCacheTests : IDisposable
{
    public BitmapDownscaleCacheTests() => ClearAndDrain();

    public void Dispose() => ClearAndDrain();

    [Fact]
    public void AndroidLowMemoryReleasesManagedThumbnailsAndAllowsTheNextDraw()
    {
        using var image = CreateImage(512);
        Assert.True(image.TryGetPixelSnapshot(out var snapshot));
        Assert.NotNull(snapshot);
        Assert.False(BitmapDownscaleCache.TryGetOrCreate(image, snapshot, 50, 50, out _));
        WaitForWorkers();
        Assert.True(BitmapDownscaleCache.TryGetOrCreate(image, snapshot, 50, 50, out var first));
        Assert.Equal(64 * 64 * 4, BitmapDownscaleCache.TotalBytes);

        Application.OnAndroidLowMemory();
        Assert.Equal(0, BitmapDownscaleCache.TotalBytes);
        Assert.Equal(0, BitmapDownscaleCache.EntryCount);

        Assert.False(BitmapDownscaleCache.TryGetOrCreate(image, snapshot, 50, 50, out _));
        WaitForWorkers();
        Assert.True(BitmapDownscaleCache.TryGetOrCreate(image, snapshot, 50, 50, out var second));
        Assert.NotSame(first, second);
        Assert.Equal(0x3a, second.RawPixelData![0]);
    }

    [Fact]
    public void CompletedWorkersCannotRefillAClearedCache()
    {
        using var image = CreateImage(1536);
        Assert.True(image.TryGetPixelSnapshot(out var snapshot));
        Assert.NotNull(snapshot);
        for (int i = 0; i < 4; i++)
        {
            Assert.False(BitmapDownscaleCache.TryGetOrCreate(image, snapshot, 384, 384, out _));
            Assert.False(BitmapDownscaleCache.TryGetOrCreate(image, snapshot, 128, 128, out _));
            BitmapDownscaleCache.Clear();
            WaitForWorkers();
            Assert.Equal(0, BitmapDownscaleCache.EntryCount);
            Assert.Equal(0, BitmapDownscaleCache.TotalBytes);
        }
    }

    [Fact]
    public void OversizedTransformsAndExactAreaThresholdNeverScheduleAThumbnail()
    {
        using var image = CreateImage(128);
        Assert.True(image.TryGetPixelSnapshot(out var snapshot));
        Assert.NotNull(snapshot);
        Assert.False(BitmapDownscaleCache.TryGetOrCreate(image, snapshot, int.MaxValue, int.MaxValue, out _));
        Assert.False(BitmapDownscaleCache.TryGetOrCreate(image, snapshot, 64, 64, out _));
        Assert.Equal(0, BitmapDownscaleCache.InFlightCount);
        Assert.Equal(0, BitmapDownscaleCache.EntryCount);
    }

    private static BitmapImage CreateImage(int size)
    {
        var pixels = new byte[size * size * 4];
        Array.Fill(pixels, (byte)0x3a);
        return BitmapImage.FromPixels(pixels, size, size);
    }

    private static void ClearAndDrain()
    {
        BitmapDownscaleCache.Clear();
        WaitForWorkers();
    }

    private static void WaitForWorkers() =>
        Assert.True(SpinWait.SpinUntil(() => BitmapDownscaleCache.InFlightCount == 0, TimeSpan.FromSeconds(5)));
}
