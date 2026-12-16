using System.Text;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.UI.Media.Native;
using Xunit;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class ImageDecoderScopeTests : ImageDecoderTestBase
{
    [Fact]
    public void InjectingFixtureRestoresTheExistingRegistrationEvenWhenItsBodyThrows()
    {
        var previous = new RecordingImageDecoder { NaturalWidth = 7, NaturalHeight = 5, Fill = 0x6C };
        BitmapImage.SetDecoder(previous);
        var exception = Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            using var fixture = new NativeImageDecoderInjectionTests();
            fixture.FromBytes_invokes_injected_decoder();
            Assert.NotSame(previous, BitmapImage.ResolveDecoder());
            throw new InvalidOperationException("fixture body");
        }));
        Assert.Equal("fixture body", exception.Message);
        Assert.Same(previous, BitmapImage.ResolveDecoder());
        using var image = BitmapImage.FromBytes([1, 2, 3]);
        Assert.Equal((7, 5), (image.PixelWidth, image.PixelHeight));
        Assert.All(image.RawPixelData!, value => Assert.Equal((byte)0x6C, value));
    }

    [Fact]
    public void InjectingFixturePreservesAnUninitializedLazyDefault()
    {
        ImageDecoderTestScope.Registration = null;
        using (var fixture = new NativeImageDecoderInjectionTests())
        {
            fixture.FromBytes_invokes_injected_decoder();
            Assert.NotNull(ImageDecoderTestScope.Registration);
        }
        Assert.Null(ImageDecoderTestScope.Registration);
    }

    [Fact]
    public async Task CompletedAsyncFixtureRestoresRealPngPixelsAndAnimatedGifFrames()
    {
        var native = new NativeImageDecoder();
        BitmapImage.SetDecoder(native);
        using (var fixture = new BitmapDecodeSchedulerTests())
        {
            await fixture.AnUnsatisfiableRequestOnEveryImageDoesNotStarveThePool();
            Assert.IsType<RecordingImageDecoder>(BitmapImage.ResolveDecoder());
        }
        Assert.Equal(0, BitmapDecodeScheduler.QueueLength);
        Assert.Equal(0, BitmapDecodeScheduler.ActiveWorkers);
        Assert.Same(native, BitmapImage.ResolveDecoder());

        using var png = BitmapImage.FromBytes(GreenPng());
        Assert.Equal((3, 2), (png.PixelWidth, png.PixelHeight));
        Assert.NotNull(png.RawPixelData);
        for (int pixel = 0; pixel < 6; pixel++)
        {
            int offset = pixel * 4;
            Assert.Equal((byte)0, png.RawPixelData![offset]);
            Assert.Equal((byte)128, png.RawPixelData[offset + 1]);
            Assert.Equal((byte)0, png.RawPixelData[offset + 2]);
            Assert.Equal((byte)255, png.RawPixelData[offset + 3]);
        }

        var gif = TwoFrameGif();
        Assert.Equal(2, native.ReadFrameCount(gif));
        using var animation = Assert.IsType<AnimatedBitmap>(ImageSourceLoader.FromBytes(gif));
        animation.Stop();
        Assert.Equal(2, animation.FrameCount);
        Assert.All(animation.Frames, frame => Assert.Equal((4, 1), (frame.PixelWidth, frame.PixelHeight)));
        Assert.Equal((byte)255, animation.Frames[0].RawPixelData![3]);
        Assert.Equal((byte)0, animation.Frames[1].RawPixelData![3]);
        Assert.Equal((byte)255, animation.Frames[1].RawPixelData![11]);
    }

    private static byte[] GreenPng()
    {
        var pixels = new byte[3 * 2 * 4];
        for (int index = 0; index < pixels.Length; index += 4)
        {
            pixels[index + 1] = 128;
            pixels[index + 3] = 255;
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(3, 2, 96, 96, PixelFormats.Bgra32, null, pixels, 12)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static byte[] TwoFrameGif()
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(Encoding.ASCII.GetBytes("GIF89a"));
        writer.Write((ushort)4);
        writer.Write((ushort)1);
        writer.Write(new byte[] { 0x80, 0, 0, 114, 180, 149, 0, 0, 0 });
        foreach (var samples in new[] { new[] { 0, 0, 1, 1 }, new[] { 1, 1, 0, 0 } })
        {
            writer.Write(new byte[] { 0x21, 0xF9, 4, 9, 1, 0, 1, 0, 0x2C, 0, 0, 0, 0, 4, 0, 1, 0, 0, 2, 4 });
            uint packed = 0;
            int bits = 0;
            foreach (int value in samples)
            {
                packed |= 4u << bits;
                bits += 3;
                packed |= (uint)value << bits;
                bits += 3;
            }
            packed |= 5u << bits;
            writer.Write(packed);
            writer.Write((byte)0);
        }
        writer.Write((byte)0x3B);
        return output.ToArray();
    }
}
