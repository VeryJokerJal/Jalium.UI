using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Jalium.UI.Core.Platform;
using Jalium.UI.Threading;

namespace Jalium.UI.Media;

public abstract partial class CompositionTarget
{
    private static IFrameTimer? _macOSFrameTimer;
    private static int _macOSFrameTimerRate;
    private static bool _macOSFrameTimerUpdateQueued;
    private static bool _macOSFrameTimerDisplayChanged;

    [ThreadStatic]
    private static bool t_renderInCurrentUiTurn;

    internal static void ScheduleRenderForFrame(Dispatcher dispatcher, Action render)
    {
        // Submit during the display tick's UI turn when the animation callbacks
        // and any earlier dispatcher work have finished.
        if (!t_renderInCurrentUiTurn ||
            !dispatcher.CoreDispatcher.TryInvokeIdleCallback(render, deferCriticalFailure: true))
        {
            dispatcher.BeginInvokeCritical(render);
        }
    }

    internal static void NotifyMacOSFrameTimerDisplayChanged()
    {
        lock (_timerLock)
        {
            _macOSFrameTimerDisplayChanged = true;
            if (_timerRunning)
                QueueMacOSFrameTimerUpdate();
        }
    }

    // The Apple timer creates and invalidates its display link on the main
    // thread. Queue that work because frame requests can originate on any thread.
    // All callers hold _timerLock.
    private static void QueueMacOSFrameTimerUpdate()
    {
        if (_macOSFrameTimerUpdateQueued || Dispatcher.MainDispatcher is not { } dispatcher)
            return;

        _macOSFrameTimerUpdateQueued = true;
        if (dispatcher.BeginInvokeCritical(UpdateMacOSFrameTimer).Status == DispatcherOperationStatus.Aborted)
            _macOSFrameTimerUpdateQueued = false;
    }

    private static unsafe void UpdateMacOSFrameTimer()
    {
        lock (_timerLock)
        {
            _macOSFrameTimerUpdateQueued = false;
            bool displayChanged = _macOSFrameTimerDisplayChanged;
            _macOSFrameTimerDisplayChanged = false;
            if (!_timerRunning)
            {
                _macOSFrameTimer?.Dispose();
                _macOSFrameTimer = null;
                _frameTimer?.Dispose();
                _frameTimer = null;
                _fallbackFrameTimer = null;
                _macOSFrameTimerRate = 0;
                return;
            }

            if (!ShouldTick())
            {
                if (_macOSFrameTimerRate != 0)
                {
                    _macOSFrameTimer?.Disarm();
                    DisarmFallbackTimerLocked();
                    _macOSFrameTimerRate = 0;
                }

                return;
            }

            int rate = TargetFrameRate;
            if (_frameTimer is not null)
            {
                ArmFallbackTimerLocked(reset: _macOSFrameTimerRate != rate);
                _macOSFrameTimerRate = rate;
                return;
            }

            // The display link stays attached to the screen that created it,
            // including when the next screen reports the same refresh rate.
            if (_macOSFrameTimerRate == rate && (!displayChanged || _macOSFrameTimer is null))
                return;

            if (_frameTimer is null)
            {
                try
                {
                    if (_macOSFrameTimer is null)
                    {
                        var timer = new NativeFrameTimer();
                        _macOSFrameTimer = timer;
                        timer.SetCallback(&OnMacOSFrameTimerTick);
                    }

                    // Only the repeating Apple timer uses CADisplayLink.
                    _macOSFrameTimer.ArmRepeating((1_000_000L + rate / 2) / rate);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Unable to start the macOS display link: {ex}");
                    _macOSFrameTimer?.Dispose();
                    _macOSFrameTimer = null;
                    StartFallbackTimerLocked();
                }
            }

            _macOSFrameTimerRate = rate;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnMacOSFrameTimerTick(nint userData)
    {
        OnMacOSFrameTick();
    }

    private static void OnMacOSFrameTick()
    {
        if (!_timerRunning)
            return;

        if (ShouldTick())
        {
            // CADisplayLink already fires on the UI thread. Start animation
            // during this turn when no dispatcher work is waiting.
            DispatchFrameTick(useCurrentUiTurn: true);
            return;
        }

        // Disarm after returning from the native callback. An input packet
        // arriving meanwhile is accounted for when the queued update runs.
        lock (_timerLock)
        {
            if (_timerRunning)
                QueueMacOSFrameTimerUpdate();
        }
    }
}
