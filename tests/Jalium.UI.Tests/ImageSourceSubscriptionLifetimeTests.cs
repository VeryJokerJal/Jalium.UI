using System.Reflection;
using System.Runtime.CompilerServices;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Xunit;

namespace Jalium.UI.Tests;

public sealed class ImageSourceSubscriptionLifetimeTests
{
    [Theory]
    [InlineData(typeof(BitmapImage))]
    [InlineData(typeof(SvgImage))]
    [InlineData(typeof(AnimatedBitmap))]
    public void SharedAsyncSourceDoesNotKeepDiscardedPreviewAlive(Type sourceType)
    {
        using var source = (IDisposable)Activator.CreateInstance(sourceType)!;
        var image = CreateImageReference((ImageSource)source);
        ForceFullCollection();
        Assert.False(image.IsAlive);
    }

    [Fact]
    public void SharedThumbnailUsesOneSubscriptionAcrossPreviewChurn()
    {
        using var bitmap = new BitmapImage();
        var first = new Image { Source = bitmap };
        var second = new Image { Source = bitmap };
        var previews = Enumerable.Range(0, 128).Select(_ => CreateImageReference(bitmap)).ToArray();
        ForceFullCollection();
        Assert.All(previews, preview => Assert.False(preview.IsAlive));
        var field = typeof(BitmapImage).GetField(nameof(BitmapImage.OnImageLoaded),
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var callback = Assert.IsType<EventHandler>(field.GetValue(bitmap));
        Assert.Single(callback.GetInvocationList());
        first.ClearRenderDirty();
        second.ClearRenderDirty();
        callback(bitmap, EventArgs.Empty);
        Assert.True(first.IsRenderDirty);
        Assert.True(second.IsRenderDirty);

        first.Source = null;
        first.ClearRenderDirty();
        second.ClearRenderDirty();
        callback(bitmap, EventArgs.Empty);
        Assert.False(first.IsRenderDirty);
        Assert.True(second.IsRenderDirty);
        second.Source = null;
        Assert.Null(field.GetValue(bitmap));
    }

    [Theory]
    [InlineData(typeof(BitmapImage), nameof(BitmapImage.OnImageLoaded))]
    [InlineData(typeof(BitmapImage), "MetadataResolved")]
    [InlineData(typeof(SvgImage), nameof(SvgImage.OnSvgLoaded))]
    [InlineData(typeof(AnimatedBitmap), nameof(AnimatedBitmap.FrameChanged))]
    [InlineData(typeof(AnimatedBitmap), nameof(AnimatedBitmap.LoadCompleted))]
    public void AsyncNotificationsDetachOnUnloadAndReattachOnlyOnce(Type type, string eventName)
    {
        using var source = (IDisposable)Activator.CreateInstance(type)!;
        var image = new Image { Source = (ImageSource)source };
        var field = type.GetField(eventName, BindingFlags.Instance | BindingFlags.NonPublic)!;
        EventHandler ReadCallback()
        {
            var handler = Assert.IsType<EventHandler>(field.GetValue(source));
            Assert.Single(handler.GetInvocationList());
            return handler;
        }

        image.SetLoadedState(true);
        var pending = ReadCallback();
        image.SetLoadedState(false);
        Assert.Null(field.GetValue(source));
        image.SetLoadedState(true);
        var current = ReadCallback();
        image.ClearRenderDirty();
        pending(source, EventArgs.Empty);
        Assert.False(image.IsRenderDirty);
        current(source, EventArgs.Empty);
        Assert.True(image.IsRenderDirty);

        image.Source = new TestImageSource();
        Assert.Null(field.GetValue(source));
        image.ClearRenderDirty();
        current(source, EventArgs.Empty);
        Assert.False(image.IsRenderDirty);
        image.SetLoadedState(false);
    }

    [Fact]
    public void CachedSourceDoesNotKeepImageControlAlive()
    {
        var source = new TestImageSource();
        var imageReference = CreateImageReference(source);

        ForceFullCollection();

        Assert.False(imageReference.IsAlive);
        GC.KeepAlive(source);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateImageReference(ImageSource source)
    {
        var image = new Image { Source = source };
        return new WeakReference(image);
    }

    private static void ForceFullCollection()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    private sealed class TestImageSource : ImageSource
    {
        public override double Width => 16;
        public override double Height => 12;
        public override nint NativeHandle => nint.Zero;
        public override ImageMetadata? Metadata => null;
    }
}
