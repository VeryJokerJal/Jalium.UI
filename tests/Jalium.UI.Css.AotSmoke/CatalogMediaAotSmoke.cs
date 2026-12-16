using System.Diagnostics;
using System.Text;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Interop;
using Jalium.UI.Media.Native;
using Jalium.UI.Threading;
using static ControlAotSmoke;
using Coverage = CatalogControlInteractionAotSmoke.Coverage;

// Generates a real, deterministic local AVI rather than substituting a decoder.
// No ffmpeg, download, COM reflection, external process, or encoder is required.
internal static class CatalogMediaAotSmoke
{
    private const int VideoWidth = 32;
    private const int VideoHeight = 24;
    private const int FramesPerSecond = 10;
    private const int FrameCount = 40;
    private const int FrameBytes = VideoWidth * VideoHeight * 4;
    private static readonly Dictionary<MediaElement, string> Fixtures = new();

    internal static bool TryRun(FrameworkElement element, FrameworkElement host, out Coverage coverage)
    {
        if (element is not MediaElement media)
        {
            coverage = default;
            return false;
        }

        Check(Dispatcher.MainDispatcher?.CheckAccess() == true,
            "Real MediaElement playback requires the catalog Application's main dispatcher");
        var file = Path.Combine(Path.GetTempPath(), $"jalium-native-aot-video-{Guid.NewGuid():N}.avi");
        Fixtures.Add(media, file);
        WriteVideo(file);
        var source = new Uri(file);
        VerifyNativeDecoder(source);

        Exception? failure = null;
        int opened = 0;
        media.MediaOpened += (_, _) => opened++;
        media.MediaFailed += (_, args) => failure = args.ErrorException;
        media.LoadedBehavior = MediaState.Manual;
        media.UnloadedBehavior = MediaState.Manual;
        media.ScrubbingEnabled = true;
        media.IsMuted = true;
        media.Width = 320;
        media.Height = 240;
        media.HorizontalAlignment = HorizontalAlignment.Left;
        media.VerticalAlignment = VerticalAlignment.Top;
        media.Source = source;

        PumpUntil(() => opened == 1, () => failure, "real local AVI MediaOpened");
        Check(media.HasVideo && media.NaturalVideoWidth == VideoWidth && media.NaturalVideoHeight == VideoHeight,
            "MediaElement did not publish the native AVI stream dimensions");
        Check(media.NaturalDuration.HasTimeSpan &&
            Math.Abs(media.NaturalDuration.TimeSpan.TotalSeconds - 4) < 0.11,
            "MediaElement did not publish the native four-second duration");
        Layout(host);
        var surface = media.FindName("PART_VideoSurface") as MediaVideoSurface
            ?? throw new InvalidOperationException("MediaElement default template has no video surface");
        Check(ReferenceEquals(surface.Owner, media), "Media video surface lost its actual playback owner");

        media.Play();
        PumpUntil(() => media.IsPlaying && media.Position >= TimeSpan.FromMilliseconds(100) &&
            VisualStateManager.GetCurrentStateName(media, "ContentStates") == "Video",
            () => failure, "playing first native video frames");
        media.Pause();
        Check(!media.IsPlaying && media.CanPause, "MediaElement did not pause actual playback");
        PumpFor(TimeSpan.FromMilliseconds(80), () => failure);
        var pausedAt = media.Position;
        PumpFor(TimeSpan.FromMilliseconds(100), () => failure);
        Check((media.Position - pausedAt).Duration() < TimeSpan.FromMilliseconds(30),
            "Paused native media clock continued advancing");
        Layout(host);
        var firstPixels = Capture(surface);
        Check(HasPattern(firstPixels, secondHalf: false),
            "MediaElement first video surface is missing its decoded red/blue content");

        media.Position = TimeSpan.FromSeconds(2);
        PumpUntil(() =>
        {
            Layout(host);
            return HasPattern(Capture(surface), secondHalf: true);
        }, () => failure, "paused native seek and scrub frame");
        Check(!media.IsPlaying && Math.Abs(media.Position.TotalSeconds - 2) < 0.11,
            "Paused native seek changed playback state or lost the requested time");
        var seekPixels = Capture(surface);
        Check(!firstPixels.AsSpan().SequenceEqual(seekPixels),
            "Native seek retained the old displayed video frame");

        media.Play();
        PumpUntil(() => media.IsPlaying && media.Position > TimeSpan.FromSeconds(2.1),
            () => failure, "native playback resume after seek");
        media.Pause();
        Close(media);
        Check(!media.HasVideo && !media.HasAudio && !media.IsPlaying && media.NaturalVideoWidth == 0,
            "CloseAsync did not retire the native playback state");
        Check(!HasPattern(Capture(surface), secondHalf: true),
            "CloseAsync retained the old native video surface");

        // Verify reopening a retired native session too. Leave a real paused
        // frame for the catalog's own final capture; Cleanup runs in its finally.
        media.Play();
        PumpUntil(() =>
        {
            Layout(host);
            return opened == 2 && media.IsPlaying &&
                VisualStateManager.GetCurrentStateName(media, "ContentStates") == "Video";
        },
            () => failure, "native reopen and playback");
        media.Pause();
        media.Position = TimeSpan.FromSeconds(2);
        PumpUntil(() =>
        {
            Layout(host);
            return HasPattern(Capture(surface), secondHalf: true);
        }, () => failure, "reopened native paused frame");
        Check(opened == 2 && failure is null, "MediaElement lifecycle emitted an unexpected failure or duplicate open");
        coverage = new(true, true, true,
            "real native AVI decode, MediaOpened, play/pause clock, seek/scrub frame, CloseAsync, reopen; colored video pixels verified");
        return true;
    }

    internal static void Cleanup(FrameworkElement element)
    {
        if (element is not MediaElement media || !Fixtures.Remove(media, out var file)) return;
        try
        {
            Close(media);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static byte[] Capture(FrameworkElement element)
    {
        var context = RenderContext.Current ?? throw new InvalidOperationException("Native media render context is absent");
        return NativeControlRenderingSmoke.Capture(element, context);
    }

    private static void VerifyNativeDecoder(Uri source)
    {
        using var decoder = new NativeVideoDecoder();
        decoder.Open(source);
        Check(decoder.Width == VideoWidth && decoder.Height == VideoHeight,
            "Native AVI decoder returned the wrong dimensions");
        Check(Math.Abs(decoder.Fps - FramesPerSecond) < 0.01 &&
            Math.Abs(decoder.Duration.TotalSeconds - 4) < 0.11,
            "Native AVI decoder returned invalid frame rate or duration");
        Check(decoder.TryReadFrame(out var first) && first is not null,
            "Native AVI decoder did not return its first frame");
        using (first)
            Check(HasPattern(first!.Pixels.Span, secondHalf: false),
                "Native AVI decoder first frame lacks the authored red/blue pattern");

        decoder.Seek(TimeSpan.FromSeconds(2));
        Check(decoder.TryReadFrame(out var second) && second is not null,
            "Native AVI decoder did not return a frame after seeking");
        using (second)
        {
            Check(second!.PresentationTime >= TimeSpan.FromSeconds(2) &&
                second.PresentationTime < TimeSpan.FromSeconds(2.2),
                "Native AVI decoder did not honor the seek presentation timestamp");
            Check(HasPattern(second.Pixels.Span, secondHalf: true),
                "Native AVI seek did not decode the authored green/yellow frame");
        }
    }

    private static bool HasPattern(ReadOnlySpan<byte> pixels, bool secondHalf)
    {
        int left = 0, right = 0;
        for (int offset = 0; offset + 3 < pixels.Length; offset += 4)
        {
            if (pixels[offset + 3] < 200) continue;
            int blue = pixels[offset], green = pixels[offset + 1], red = pixels[offset + 2];
            if (secondHalf)
            {
                if (green > 150 && red < 90 && blue < 90) left++;
                if (red > 160 && green > 140 && blue < 90) right++;
            }
            else
            {
                if (red > 160 && green < 90 && blue < 90) left++;
                if (blue > 160 && red < 90 && green < 90) right++;
            }
        }
        // Both authored colors must be present. Black frames, a status label,
        // generic control chrome, and a solid-color placeholder cannot pass.
        return left >= 40 && right >= 40;
    }

    private static void Close(MediaElement media)
    {
        var closing = media.CloseAsync();
        PumpUntil(() => closing.IsCompleted, static () => null, "native media close/decoder retirement");
        closing.GetAwaiter().GetResult();
    }

    private static void PumpUntil(Func<bool> condition, Func<Exception?> failure, string operation)
    {
        var watch = Stopwatch.StartNew();
        var dispatcher = Dispatcher.GetForCurrentThread();
        do
        {
            dispatcher.ProcessQueue();
            if (failure() is { } exception)
                throw new InvalidOperationException(operation + " raised MediaFailed", exception);
            if (condition()) return;
            if (watch.Elapsed > TimeSpan.FromSeconds(10))
                throw new TimeoutException("Timed out waiting for " + operation);
            Thread.Sleep(5);
        } while (true);
    }

    private static void PumpFor(TimeSpan duration, Func<Exception?> failure)
    {
        var watch = Stopwatch.StartNew();
        var dispatcher = Dispatcher.GetForCurrentThread();
        do
        {
            dispatcher.ProcessQueue();
            if (failure() is { } exception) throw new InvalidOperationException("Native playback raised MediaFailed", exception);
            Thread.Sleep(5);
        } while (watch.Elapsed < duration);
    }

    private static void WriteVideo(string path)
    {
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        long riff = BeginChunk(writer, "RIFF");
        FourCc(writer, "AVI ");
        long header = BeginChunk(writer, "LIST");
        FourCc(writer, "hdrl");
        long main = BeginChunk(writer, "avih");
        writer.Write(1_000_000 / FramesPerSecond);
        writer.Write(FrameBytes * FramesPerSecond);
        writer.Write(0);
        writer.Write(0x10); // AVIF_HASINDEX
        writer.Write(FrameCount);
        writer.Write(0);
        writer.Write(1);
        writer.Write(FrameBytes);
        writer.Write(VideoWidth);
        writer.Write(VideoHeight);
        for (int index = 0; index < 4; index++) writer.Write(0);
        EndChunk(writer, main);

        long streamList = BeginChunk(writer, "LIST");
        FourCc(writer, "strl");
        long streamHeader = BeginChunk(writer, "strh");
        FourCc(writer, "vids");
        FourCc(writer, "DIB ");
        writer.Write(0);
        writer.Write((ushort)0);
        writer.Write((ushort)0);
        writer.Write(0);
        writer.Write(1); // dwScale
        writer.Write(FramesPerSecond); // dwRate
        writer.Write(0);
        writer.Write(FrameCount);
        writer.Write(FrameBytes);
        writer.Write(uint.MaxValue);
        writer.Write(0);
        writer.Write((short)0);
        writer.Write((short)0);
        writer.Write((short)VideoWidth);
        writer.Write((short)VideoHeight);
        EndChunk(writer, streamHeader);

        long format = BeginChunk(writer, "strf");
        writer.Write(40); // BITMAPINFOHEADER
        writer.Write(VideoWidth);
        writer.Write(VideoHeight); // bottom-up DIB
        writer.Write((ushort)1);
        writer.Write((ushort)32);
        writer.Write(0); // BI_RGB
        writer.Write(FrameBytes);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);
        EndChunk(writer, format);
        EndChunk(writer, streamList);
        EndChunk(writer, header);

        long movie = BeginChunk(writer, "LIST");
        long movieType = stream.Position;
        FourCc(writer, "movi");
        var offsets = new uint[FrameCount];
        for (int index = 0; index < FrameCount; index++)
        {
            offsets[index] = checked((uint)(stream.Position - movieType));
            long frame = BeginChunk(writer, "00db");
            WriteFrame(writer, index);
            EndChunk(writer, frame);
        }
        EndChunk(writer, movie);
        long indexChunk = BeginChunk(writer, "idx1");
        foreach (uint offset in offsets)
        {
            FourCc(writer, "00db");
            writer.Write(0x10); // AVIIF_KEYFRAME; every raw DIB is independently decodable.
            writer.Write(offset);
            writer.Write(FrameBytes);
        }
        EndChunk(writer, indexChunk);
        EndChunk(writer, riff);
    }

    private static void WriteFrame(BinaryWriter writer, int index)
    {
        bool secondHalf = index >= FrameCount / 2;
        for (int y = VideoHeight - 1; y >= 0; y--)
            for (int x = 0; x < VideoWidth; x++)
            {
                bool left = x < VideoWidth / 2;
                byte red = secondHalf ? (left ? (byte)30 : (byte)230) : (left ? (byte)220 : (byte)30);
                byte green = secondHalf ? (left ? (byte)220 : (byte)210) : (byte)40;
                byte blue = secondHalf ? (byte)30 : (left ? (byte)30 : (byte)220);
                // A small moving white marker also distinguishes adjacent frames.
                if (y < 3 && x >= index % 24 && x < index % 24 + 4)
                    red = green = blue = 240;
                writer.Write(blue);
                writer.Write(green);
                writer.Write(red);
                writer.Write((byte)0);
            }
    }

    private static long BeginChunk(BinaryWriter writer, string id)
    {
        FourCc(writer, id);
        long sizePosition = writer.BaseStream.Position;
        writer.Write(0);
        return sizePosition;
    }

    private static void EndChunk(BinaryWriter writer, long sizePosition)
    {
        long end = writer.BaseStream.Position;
        uint size = checked((uint)(end - sizePosition - sizeof(uint)));
        writer.BaseStream.Position = sizePosition;
        writer.Write(size);
        writer.BaseStream.Position = end;
        if ((size & 1) != 0) writer.Write((byte)0);
    }

    private static void FourCc(BinaryWriter writer, string value)
    {
        Check(value.Length == 4, "Invalid AVI chunk identifier");
        foreach (char character in value) writer.Write((byte)character);
    }
}
