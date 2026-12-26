using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using Jalium.UI.Diagnostics;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.UI.Threading;

namespace Jalium.UI.Markup;

/// <summary>Opt-in local statistics. No visual content or user text crosses the pipe.</summary>
internal static class FrameDiagnosticsAgent
{
    private static int _started;
    private static long _lastVisualTick;
    private static int _visuals;
    private static WeakReference<Window>? _window;
    private static int _generation;

    internal static void EnsureStarted()
    {
        if (Volatile.Read(ref _started) != 0 ||
            Environment.GetEnvironmentVariable("JALIUM_ONE_FRAME_PROFILING") != "1" ||
            Interlocked.Exchange(ref _started, 1) != 0) return;
        // Existing readers require the original payload length exactly.
        _ = Task.Run(() => ServeAsync(1));
        _ = Task.Run(() => ServeAsync(2));
    }

    private static async Task ServeAsync(int version)
    {
        while (true)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream($"Jalium.One.Frames.v{version}.{Environment.ProcessId}",
                    PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync().ConfigureAwait(false);
                var dispatcher = Dispatcher.MainDispatcher;
                if (dispatcher == null) continue;
                using var timeout = new CancellationTokenSource(750);
                var captured = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                var token = timeout.Token;
                _ = dispatcher.BeginInvoke(() =>
                {
                    if (token.IsCancellationRequested) return;
                    try { captured.TrySetResult(Capture(version)); }
                    catch (Exception ex) { captured.TrySetException(ex); }
                });
                var payload = await captured.Task.WaitAsync(token).ConfigureAwait(false);
                if (payload.Length == 0) continue;
                await pipe.WriteAsync(BitConverter.GetBytes(payload.Length), token).ConfigureAwait(false);
                await pipe.WriteAsync(payload, token).ConfigureAwait(false);
            }
            catch (PlatformNotSupportedException) { return; }
            catch (Exception ex)
            {
                Debug.WriteLine($"Frame diagnostics unavailable: {ex.Message}");
                await Task.Delay(120).ConfigureAwait(false);
            }
        }
    }

    private static byte[] Capture(int version)
    {
        if (Application.Current?.MainWindow is not { } window) return [];
        if (_window is null || !_window.TryGetTarget(out var previous) || previous != window)
        {
            _window = new(window);
            _generation++;
            _lastVisualTick = 0;
        }
        if (_lastVisualTick == 0 || Stopwatch.GetElapsedTime(_lastVisualTick).TotalSeconds >= 2)
        {
            var nodes = new Stack<DependencyObject>();
            nodes.Push(window);
            _visuals = 0;
            while (nodes.TryPop(out var node))
            {
                _visuals++;
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    if (VisualTreeHelper.GetChild(node, i) is { } child) nodes.Push(child);
            }
            _lastVisualTick = Stopwatch.GetTimestamp();
        }
        var history = window.FrameHistory;
        var samples = new FrameHistory.Sample[FrameHistory.Capacity];
        var count = history.CopyTo(samples);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write(Environment.ProcessId);
        writer.Write(Stopwatch.Frequency);
        writer.Write(_generation);
        writer.Write(_visuals);
        writer.Write(history.TotalFrames);
        var context = RenderContext.Current;
        writer.Write((int)(context?.Backend ?? RenderBackend.Auto));
        AdapterInfo? adapter = null;
        try { adapter = context?.GetAdapterInfo(); } catch (Exception) { }
        writer.Write(adapter.HasValue);
        if (adapter is { } info)
        {
            writer.Write(info.Name ?? "");
            writer.Write((int)info.AdapterType);
            writer.Write(info.DedicatedVideoMemory);
            writer.Write(info.SharedSystemMemory);
            writer.Write(info.VendorId);
            writer.Write(info.DeviceId);
        }
        writer.Write(count);
        for (int i = 0; i < count; i++)
        {
            var frame = samples[i];
            writer.Write(frame.TimestampTicks);
            writer.Write(frame.LayoutMs);
            writer.Write(frame.RenderMs);
            writer.Write(frame.PresentMs);
            writer.Write(frame.TotalMs);
            writer.Write(frame.DirtyElements);
        }
        if (version >= 2)
        {
            bool measured = window.TrySampleGpuTiming(out var timing);
            writer.Write(measured);
            if (measured)
            {
                writer.Write(timing.TotalGpuNs);
                writer.Write(timing.SdfRectNs);
                writer.Write(timing.TextNs);
                writer.Write(timing.BitmapNs);
                writer.Write(timing.PathNs);
                writer.Write(timing.BackdropNs);
                writer.Write(timing.LiquidGlassNs);
                writer.Write(timing.OtherNs);
                writer.Write(timing.BatchCount);
            }
        }
        return stream.ToArray();
    }
}
