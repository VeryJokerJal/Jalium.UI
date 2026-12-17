using System.Diagnostics;
using Jalium.UI.Interop;

namespace Jalium.UI;

public partial class Window
{
    private sealed record WindowGpuSample(long CollectedAt, GpuTimingStats Timing);

    private WindowGpuSample? _gpuSample;
    private long _gpuRequestedAt;

    /// <summary>
    /// Requests a non-blocking GPU timing query after the next successful submission and returns
    /// the last recent hardware sample for this window. The first request normally returns false.
    /// A result describes completed GPU work and may lag behind the CPU frame history.
    /// </summary>
    public bool TrySampleGpuTiming(out GpuTimingStats timing)
    {
        var now = Stopwatch.GetTimestamp();
        Volatile.Write(ref _gpuRequestedAt, now);
        var sample = Volatile.Read(ref _gpuSample);
        timing = default;
        if (sample == null || now - sample.CollectedAt > 2 * Stopwatch.Frequency) return false;
        timing = sample.Timing;
        return true;
    }

    private bool HasGpuTimingRequest => Volatile.Read(ref _gpuRequestedAt) != 0;

    // Only the current render owner can query the native command buffer. Do not introduce a
    // GPU wait, request a frame, or turn on global DevTools instrumentation to service a poll.
    private bool QueryWindowGpuTiming(RenderTarget target, bool publishDiagnostics, out GpuTimingStats timing)
    {
        timing = default;
        var request = Volatile.Read(ref _gpuRequestedAt);
        if (request != 0) Interlocked.CompareExchange(ref _gpuRequestedAt, 0, request);
        bool requested = request != 0 && Stopwatch.GetTimestamp() - request <= 2 * Stopwatch.Frequency;
        if (!requested && !publishDiagnostics) return false;
        bool reported;
        try { reported = target.TryQueryGpuTiming(out timing); }
        catch (Exception ex) when (ex is EntryPointNotFoundException or NotSupportedException) { reported = false; }
        if (requested)
            Volatile.Write(ref _gpuSample, reported && timing.TimingValid && timing.TotalGpuNs > 0
                ? new WindowGpuSample(Stopwatch.GetTimestamp(), timing) : null);
        return reported;
    }
}
