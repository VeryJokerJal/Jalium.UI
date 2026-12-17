using System.Diagnostics;

namespace Jalium.UI.Media;

public abstract partial class CompositionTarget
{
    private static FallbackFrameTimer? _fallbackFrameTimer;

    // Each fallback lifetime owns its callback state. A callback already queued
    // when the window closes cannot re-arm a replacement window's timer.
    private sealed class FallbackFrameTimer
    {
        internal readonly Timer Timer;
        internal FrameCadence Cadence;
        internal long Deadline;

        internal FallbackFrameTimer() => Timer = new Timer(
            OnFallbackFrameTick, this, Timeout.Infinite, Timeout.Infinite);
    }

    // These methods are called with _timerLock held.
    private static void StartFallbackTimerLocked()
    {
        var clock = new FallbackFrameTimer();
        _fallbackFrameTimer = clock;
        _frameTimer = clock.Timer;
        ArmFallbackTimerLocked(reset: true);
    }

    private static void ArmFallbackTimerLocked(bool reset = false, long? timestamp = null)
    {
        if (_fallbackFrameTimer is not { } clock || !ReferenceEquals(_frameTimer, clock.Timer))
            return;

        if (reset)
            clock.Cadence.Reset();

        if (!ShouldTick())
        {
            DisarmFallbackTimerLocked();
            return;
        }

        long now = timestamp ?? Stopwatch.GetTimestamp();
        clock.Deadline = clock.Cadence.GetNextDeadline(now, Stopwatch.Frequency, TargetFrameRate);
        long remainingTicks = Stopwatch.GetElapsedTime(now, clock.Deadline).Ticks;
        int delayMs = (int)Math.Max(1, (remainingTicks + TimeSpan.TicksPerMillisecond - 1) /
            TimeSpan.TicksPerMillisecond);
        clock.Timer.Change(delayMs, Timeout.Infinite);
    }

    private static void DisarmFallbackTimerLocked()
    {
        _fallbackFrameTimer?.Cadence.Reset();
        _frameTimer?.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private static void OnFallbackFrameTick(object? state)
    {
        var clock = (FallbackFrameTimer)state!;
        bool due;
        lock (_timerLock)
        {
            if (!ReferenceEquals(_frameTimer, clock.Timer))
                return;

            if (!ShouldTick())
            {
                clock.Cadence.Reset();
                return; // One-shot timer stays parked until new work arrives.
            }

            long now = Stopwatch.GetTimestamp();
            due = now >= clock.Deadline;
            ArmFallbackTimerLocked(timestamp: now);
        }

        if (due && ReferenceEquals(Volatile.Read(ref _frameTimer), clock.Timer))
            OnFrameTick(null);
    }

    private static void RefreshFrameTimerRateLocked()
    {
        if (!_timerRunning)
            return;

        if (OperatingSystem.IsMacOS())
            QueueMacOSFrameTimerUpdate();
        else if (_frameTimer is not null)
            ArmFallbackTimerLocked(reset: true);
        // Native workers read the target when calculating their next deadline.
    }
}
