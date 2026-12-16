using System.Diagnostics;
using System.Runtime.InteropServices;
using Jalium.UI.Core.Platform;
using Jalium.UI.Threading;

namespace Jalium.UI.Media;

/// <summary>
/// Provides rendering timing information and a centralized frame timer
/// for all animations. Instead of each Storyboard / UIElement creating
/// its own System.Threading.Timer, everyone subscribes to the static
/// <see cref="Rendering"/> event which fires once per frame on the UI thread.
///
/// This eliminates timer proliferation (N timers �?1) and ensures all
/// animation ticks happen in the same Dispatcher batch, so only ONE
/// render pass occurs per frame �?critical for integrated GPU performance.
/// </summary>
public abstract partial class CompositionTarget
{
    // EnumDisplaySettings documents 0 and 1 as "default hardware rate".
    // Hybrid-GPU/display hand-offs can briefly surface that sentinel while a
    // window is moving or interactively resizing. Treating 1 as 1 Hz would
    // globally reduce every frame-paced DispatcherTimer (including smooth
    // scrolling) to one tick per second.
    private const int MinimumPlausibleRefreshRate = 10;
    private const int MaximumPlausibleRefreshRate = 1000;

    private static volatile int _refreshRate = 60;
    private static Timer? _frameTimer;
    private static int _subscriberCount;
    private static int _renderableWindowCount;
    private static volatile bool _timerRunning;
    private static readonly object _timerLock = new();
    private static volatile bool _inRaiseRendering;
    // 0/1 latch: a RaiseRendering has been posted to the UI thread but has not
    // finished yet. The frame timer self-clocks on its own thread (re-armed in
    // OnFrameTick), so ticks keep coming at the refresh interval even while the
    // UI thread is busy rendering/presenting; this latch coalesces those ticks
    // to at most ONE in-flight RaiseRendering so a slow UI thread never piles up
    // a backlog of catch-up frames.
    private static int _framePosted;
    // A queued frame belongs to one dispatcher generation. A new UI host must
    // not wait for an old dispatcher that no longer pumps, and completion or
    // cancellation of that old operation must not release a newer frame.
    private static readonly object _frameDispatchGate = new();
    private static Dispatcher? _frameDispatchOwner;
    private static long _frameDispatchGeneration;
    // A request arms one dispatcher frame. Clear it before running callbacks so
    // an invalidation raised during the frame can arm the next one.
    private static int _frameRequested;
    // The frame loop keeps ticking until at least this Environment.TickCount64 even
    // with NO animation subscriber, so a one-off dirty change (hover, IsSelected,
    // a property update, a popup fade sample) still gets rendered at the refresh
    // rate without needing an input event to pump anything. Extended by
    // RequestFrame() and Subscribe(); once it lapses AND there are no subscribers
    // the loop PARKS (blocks with ~0 CPU) instead of tearing its thread down.
    private static long _keepAliveUntilTick;
    // Grace window kept alive after the last frame request / subscriber leave. Long
    // enough to bridge a subscriber that briefly drops to zero (the popup fade /
    // spring "settle then re-arm" churn that used to stop+start the whole timer
    // thread ~1x/second), short enough that a single hover repaint costs only a
    // few idle ticks before the loop parks again.
    private const int KeepAliveMs = 250;
    private static bool _highResolutionTimerRequested;

    // High-resolution waitable timer (Windows 10 1803+).
    // CREATE_WAITABLE_TIMER_HIGH_RESOLUTION provides sub-ms precision
    // without depending on timeBeginPeriod, which System.Threading.Timer
    // may ignore under NativeAOT (thread pool timers use their own resolution).
    private static nint _hrtHandle;
    private static Thread? _hrtThread;
    private static volatile bool _hrtRunning;

    // Cross-platform frame timer (non-Windows: timerfd on Linux, clock_nanosleep on Android)
    private static IFrameTimer? _nativeTimer;
    private static Thread? _nativeTimerThread;
    private static volatile bool _nativeTimerRunning;

    private static volatile bool _suspended;

    private static readonly bool s_isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    private const uint HighResolutionTimerPeriodMs = 1;

    /// <summary>
    /// Occurs before the animation callbacks for each frame.
    /// </summary>
    internal static event Action? FrameStarting;

    /// <summary>
    /// Occurs after the animation callbacks, when their changes can be drawn together.
    /// </summary>
    internal static event Action? FrameReady;

    /// <summary>
    /// Occurs once per frame interval on the UI thread.
    /// All animation systems (Storyboard, UIElement animations, spring physics)
    /// should subscribe to this event instead of creating their own timers.
    /// The event fires via Dispatcher.BeginInvoke, so handlers run on the UI thread.
    /// </summary>
    public static event EventHandler? Rendering;

    /// <summary>
    /// Gets whether the frame timer is active (at least one subscriber).
    /// When active, rendering is driven by the frame timer �?external callers
    /// (mouse drag, property changes) should not schedule extra renders.
    /// </summary>
    internal static bool IsActive => Volatile.Read(ref _subscriberCount) > 0;

    /// <summary>
    /// Gets whether we are currently inside the Rendering event invocation.
    /// Purely informational: the old behavior of blocking InvalidateWindow
    /// between frames was removed, so scheduling no longer consults this flag.
    /// </summary>
    internal static bool IsInRenderingPhase => _inRaiseRendering;

    internal static bool IsRenderingSuspended => _suspended;

    /// <summary>
    /// Gets the detected monitor refresh rate in Hz (e.g., 60, 120, 144).
    /// </summary>
    internal static int RefreshRate => _refreshRate;

    /// <summary>
    /// Gets the detected monitor refresh rate as the nominal target frame rate.
    /// The animation loop is uncapped �?actual FPS is determined by rendering speed.
    /// </summary>
    internal static int TargetFrameRate => _refreshRate;

    /// <summary>
    /// Gets the frame interval in milliseconds for the animation frame loop, capped
    /// to the display refresh rate.
    /// <para>
    /// This USED to be a hardcoded 1 ms ("uncapped, naturally throttled by rendering
    /// speed, like a game engine render loop"). That self-throttling relied on
    /// RenderFrame BLOCKING on vsync/present. Once external present pacing made
    /// RenderFrame non-blocking (present offloaded to a thread-pool credit wait), the
    /// 1 ms one-shot loop lost its only brake and free-spun at ~1000 Hz — even a single
    /// active animation then fired RaiseRendering ~590×/s, flooding the dispatcher
    /// (~2300 ProcessQueue/s) and starving input (measured: mouse-hover feedback delayed
    /// ~1 s) while the display only presented a handful of frames per second.
    /// </para>
    /// <para>
    /// Animating faster than the display can show is pure waste, so cap the loop to the
    /// refresh interval (e.g. 60 Hz → 16 ms, 165 Hz → 6 ms; 60 Hz fallback when unknown).
    /// </para>
    /// </summary>
    internal static int FrameIntervalMs => _refreshRate > 0 ? Math.Max(1, 1000 / _refreshRate) : 16;

    // Relative native waits support finer units than integer milliseconds.
    internal static long FrameIntervalTicks
    {
        get
        {
            int rate = _refreshRate;
            return (TimeSpan.TicksPerSecond + rate - 1) / rate;
        }
    }

    private static long FrameIntervalMicroseconds =>
        (FrameIntervalTicks + TimeSpan.TicksPerMicrosecond - 1) / TimeSpan.TicksPerMicrosecond;

    /// <summary>
    /// Gets the frame interval as a TimeSpan.
    /// </summary>
    internal static TimeSpan FrameInterval => TimeSpan.FromMilliseconds(FrameIntervalMs);

    /// <summary>
    /// Subscribes to the frame timer. The backing System.Threading.Timer is
    /// created on the first subscriber and disposed when the last one leaves.
    /// Call <see cref="Unsubscribe"/> to balance.
    /// </summary>
    internal static void Subscribe()
    {
        lock (_timerLock)
        {
            bool wake = !ShouldTick();
            _subscriberCount++;
            UpdateTimerState();
            // Re-arming an active one-shot advances a frame. Subscriptions
            // that start during a scroll join the existing cadence.
            if (wake)
                WakeLoopLocked();
        }
    }

    /// <summary>
    /// Unsubscribes from the frame timer. When the last subscriber leaves,
    /// the backing timer is disposed so there is zero overhead when idle.
    /// </summary>
    internal static void Unsubscribe()
    {
        lock (_timerLock)
        {
            _subscriberCount--;
            if (_subscriberCount < 0)
            {
                _subscriberCount = 0;
            }
            UpdateTimerState();
        }
    }

    /// <summary>
    /// Notifies the frame timer that a window has become renderable (visible
    /// and not minimized). Each call must be paired with
    /// <see cref="NotifyRenderableWindowRemoved"/>. When no renderable window
    /// remains, the frame timer thread is fully stopped — including the 1ms
    /// kernel waitable timer — even if subscribers are still registered.
    /// This is what makes a minimized app drop to ~0% CPU instead of paying
    /// the cost of dispatching frames that no surface can present.
    /// </summary>
    internal static void NotifyRenderableWindowAdded()
    {
        lock (_timerLock)
        {
            _renderableWindowCount++;
            UpdateTimerState();
        }
    }

    /// <summary>
    /// Notifies the frame timer that a previously renderable window has gone
    /// non-renderable (minimized, hidden, or destroyed). When the count
    /// reaches zero, the frame timer thread is stopped.
    /// </summary>
    internal static void NotifyRenderableWindowRemoved()
    {
        lock (_timerLock)
        {
            _renderableWindowCount--;
            if (_renderableWindowCount < 0)
            {
                _renderableWindowCount = 0;
            }
            UpdateTimerState();
        }
    }

    /// <summary>
    /// Asks the central frame loop to run for at least the next keep-alive window,
    /// waking it immediately if it was parked. This is the "render whenever content
    /// is dirty, with NO input needed" entry point: <c>Window.InvalidateWindow</c>
    /// calls it so a hover / property change / popup-fade sample repaints on the
    /// self-driven vsync loop instead of waiting for a mouse event to pump the
    /// dispatcher. Cheap and lock-free on the hot path (only pokes the loop on the
    /// parked→active edge); safe to call from any thread.
    /// </summary>
    internal static void RequestFrame()
    {
        Volatile.Write(ref _frameRequested, 1);
        long now = Environment.TickCount64;
        long previousDeadline = Interlocked.Exchange(ref _keepAliveUntilTick, now + KeepAliveMs);
        // Continuous invalidations extend the deadline without waking the timer.
        if (now >= previousDeadline)
        {
            bool postFirstFrame;
            lock (_timerLock)
            {
                // A concurrent first subscriber may already see the new
                // deadline and rely on this request to wake the parked timer.
                WakeLoopLocked();
                postFirstFrame = _subscriberCount == 0;
            }

            // A parked native loop wakes only to re-check ShouldTick, then its active branch
            // waits a full refresh interval before posting. Dispatch once on this idle-to-active
            // edge so a click-triggered repaint can reach the next present; _framePosted still
            // coalesces races with the timer, and continuous work remains refresh-rate paced.
            if (postFirstFrame)
                OnFrameTick(null);
        }
    }

    /// <summary>
    /// Posts a frame immediately even when the keep-alive loop is already active. Intended for
    /// rare, user-initiated bulk visual changes such as a theme switch; continuous invalidations
    /// must use <see cref="RequestFrame"/> so they remain refresh-rate paced.
    /// </summary>
    internal static void RequestImmediateFrame()
    {
        RequestFrame();
        OnFrameTick(null);
    }

    /// <summary>
    /// True when the frame loop should actively tick this instant: an animation
    /// subscriber is registered, OR a frame was requested within the keep-alive
    /// window. When false the loop parks (blocks with ~0 CPU) until woken.
    /// </summary>
    private static bool ShouldTick() =>
        Volatile.Read(ref _subscriberCount) > 0 ||
        Environment.TickCount64 < Interlocked.Read(ref _keepAliveUntilTick);

    /// <summary>
    /// Signals the timer object so a parked loop iteration returns at once and
    /// re-evaluates <see cref="ShouldTick"/>. Caller must hold <see cref="_timerLock"/>
    /// (so it cannot race the handle close in <see cref="StopTimer"/>).
    /// </summary>
    private static void WakeLoopLocked()
    {
        if (OperatingSystem.IsMacOS())
        {
            if (_timerRunning)
                QueueMacOSFrameTimerUpdate();
            return;
        }

        if (_hrtHandle != nint.Zero)
        {
            long immediate = -1;
            SetWaitableTimerEx(_hrtHandle, in immediate, 0, nint.Zero, nint.Zero, nint.Zero, 0);
        }
        else
        {
            _nativeTimer?.Arm(1);
        }
        // The pre-1803 fallback System.Threading.Timer fires periodically on its own
        // (OnFrameTick early-outs via ShouldTick when parked), so it needs no poke.
    }

    /// <summary>
    /// Decides whether the timer THREAD should exist and starts/stops it to match.
    /// The thread lives whenever a renderable window exists; whether it actively
    /// ticks or parks is decided per-iteration by <see cref="ShouldTick"/>. Tying
    /// the thread's lifetime to the window (not to the subscriber count) is what
    /// stops the ~1x/second stop+start thrash when a sole animation subscriber
    /// briefly drops to zero. Caller must hold <see cref="_timerLock"/>.
    /// </summary>
    private static void UpdateTimerState()
    {
        bool shouldRun = _renderableWindowCount > 0;
        if (shouldRun == _timerRunning) return;

        // Clear any stale in-flight latch from a previous run so the first
        // tick of this run is guaranteed to post a RaiseRendering.
        if (shouldRun)
            Volatile.Write(ref _framePosted, 0);

        if (OperatingSystem.IsMacOS())
        {
            _timerRunning = shouldRun;
            QueueMacOSFrameTimerUpdate();
        }
        else if (shouldRun)
        {
            StartTimer();
            _timerRunning = true;
        }
        else
        {
            StopTimer();
            _timerRunning = false;
        }
    }

    /// <summary>
    /// Suspends rendering. Frame tick callbacks are skipped while suspended.
    /// Used when the Android app is paused to save battery.
    /// </summary>
    internal static void SuspendRendering() => _suspended = true;

    /// <summary>
    /// Resumes rendering after a suspend. The next frame tick will dispatch normally.
    /// </summary>
    internal static void ResumeRendering() => _suspended = false;

    /// <summary>
    /// Clears a suspend that leaked across an Android UI-thread generation.
    /// Pause/Resume reach <see cref="SuspendRendering"/>/<see cref="ResumeRendering"/>
    /// through an async dispatch; when the old dispatcher is already stopping the
    /// Resume dispatch is silently dropped, so a Pause-set flag would park every
    /// frame tick of the NEXT session forever (black screen with a live process).
    /// A new session necessarily starts in the foreground, so its startup path
    /// (AndroidActivityBridge.MarkUiThreadReady) calls this unconditionally.
    /// Android-only entry point; desktop never re-generations its UI thread.
    /// </summary>
    internal static void ResetSuspendedForNewSession() => _suspended = false;

    /// <summary>
    /// Updates the detected refresh rate. Called by Window when the monitor changes.
    /// </summary>
    /// <param name="rate">The detected refresh rate in Hz.</param>
    /// <returns>
    /// <see langword="true"/> when <paramref name="rate"/> was accepted; otherwise
    /// <see langword="false"/> and the last known-good rate remains active.
    /// </returns>
    internal static bool UpdateRefreshRate(int rate)
    {
        // Keep the last known-good rate when a Windows display driver reports
        // dmDisplayFrequency=0/1 during a transient topology or GPU hand-off.
        // Falling back to the existing value is important: this setting is
        // process-wide, so accepting the sentinel makes every ScrollViewer,
        // animation and frame-paced DispatcherTimer appear permanently frozen
        // after moving/resizing any window.
        if (rate < MinimumPlausibleRefreshRate ||
            rate > MaximumPlausibleRefreshRate)
            return false;

        bool changed = rate != _refreshRate;
        _refreshRate = rate;
        if (changed && OperatingSystem.IsMacOS())
        {
            lock (_timerLock)
            {
                if (_timerRunning)
                    QueueMacOSFrameTimerUpdate();
            }
        }

        return true;
    }

    private static void StartTimer()
    {
        if (s_isWindows)
        {
            StartTimerWindows();
        }
        else
        {
            StartTimerNative();
        }
    }

    private static void StartTimerWindows()
    {
        // Try high-resolution waitable timer (Windows 10 1803+).
        // This provides guaranteed sub-ms one-shot timing independent of
        // timeBeginPeriod — critical for NativeAOT where System.Threading.Timer
        // may fire at the default ~15.6ms OS resolution, capping FPS to ~60.
        _hrtHandle = CreateWaitableTimerExW(nint.Zero, nint.Zero,
            CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
            TIMER_MODIFY_STATE | SYNCHRONIZE);

        if (_hrtHandle != nint.Zero)
        {
            _hrtRunning = true;
            // Negative waitable timer deadlines are relative, in 100ns units.
            long dueTime = -FrameIntervalTicks;
            SetWaitableTimerEx(_hrtHandle, in dueTime, 0, nint.Zero, nint.Zero, nint.Zero, 0);
            _hrtThread = new Thread(HighResTimerLoop)
            {
                IsBackground = true,
                Name = "Jalium.FrameTimer"
            };
            _hrtThread.Start();
            return;
        }

        // Fallback: timeBeginPeriod + System.Threading.Timer (pre-1803 or failure).
        RequestHighResolutionTimer();
        _frameTimer = new Timer(OnFrameTick, null, FrameIntervalMs, FrameIntervalMs); // periodic: self-clocks
    }

    private static void StartTimerNative()
    {
        // Cross-platform path: use jalium.native.platform timer (timerfd / clock_nanosleep)
        try
        {
            _nativeTimer = new NativeFrameTimer();
            _nativeTimerRunning = true;
            _nativeTimer.Arm(FrameIntervalMicroseconds);
            _nativeTimerThread = new Thread(NativeTimerLoop)
            {
                IsBackground = true,
                Name = "Jalium.FrameTimer"
            };
            _nativeTimerThread.Start();
        }
        catch
        {
            // Fallback to System.Threading.Timer
            _nativeTimer?.Dispose();
            _nativeTimer = null;
            _frameTimer = new Timer(OnFrameTick, null, FrameIntervalMs, FrameIntervalMs); // periodic: self-clocks
        }
    }

    private static void StopTimer()
    {
        // Stop native cross-platform timer
        if (_nativeTimer != null)
        {
            _nativeTimerRunning = false;
            _nativeTimer.Arm(1); // Arm with tiny value to unblock wait
            // The loop RE-ARMS this timer lock-free at the top of each iteration, so
            // Dispose() must not run while the loop thread might still touch it. Only
            // dispose once the thread has actually exited; on the (practically
            // impossible) Join timeout, leak the native timer rather than free it
            // under an active writer (use-after-free). _hrtRunning/_nativeTimerRunning
            // are volatile and the wait has a 1 s backstop, so the thread exits
            // promptly and the Join normally returns at once.
            bool exited = _nativeTimerThread == null || _nativeTimerThread.Join(500);
            _nativeTimerThread = null;
            if (exited)
            {
                _nativeTimer.Dispose();
            }
            _nativeTimer = null;
        }

        // Stop Windows high-resolution timer
        if (_hrtHandle != nint.Zero)
        {
            _hrtRunning = false;
            // Signal timer immediately to unblock the wait thread.
            long immediate = -1;
            SetWaitableTimerEx(_hrtHandle, in immediate, 0, nint.Zero, nint.Zero, nint.Zero, 0);
            // Same rule as the native path: the loop re-arms _hrtHandle lock-free, so
            // CloseHandle only after the thread has exited; leak the handle on the
            // impossible timeout rather than close it under an active writer.
            bool exited = _hrtThread == null || _hrtThread.Join(500);
            _hrtThread = null;
            if (exited)
            {
                CloseHandle(_hrtHandle);
            }
            _hrtHandle = nint.Zero;
        }
        else if (_frameTimer != null)
        {
            _frameTimer.Dispose();
            _frameTimer = null;
            if (s_isWindows) ReleaseHighResolutionTimer();
        }
    }

    /// <summary>
    /// Background thread loop for the high-resolution waitable timer path (Windows).
    /// Persistent: it lives for as long as a renderable window exists and PARKS (blocks)
    /// while there is no work, instead of being torn down and recreated every time the
    /// sole animation subscriber briefly drops to zero (which used to stop+start this
    /// thread ~1x/second and starve the popup fade / hover repaint). When active it
    /// self-clocks by re-arming the one-shot each iteration — decoupled from UI-thread /
    /// present latency. This thread owns <c>_hrtHandle</c> for its whole lifetime and
    /// <see cref="StopTimer"/> Join()s it BEFORE CloseHandle, so the handle is always
    /// valid here and no lock is taken in the hot path (avoiding a deadlock against
    /// StopTimer's Join under _timerLock).
    /// </summary>
    private static void HighResTimerLoop()
    {
        long deadline = 0;
        int scheduledRate = 0;
        while (_hrtRunning)
        {
            if (ShouldTick())
            {
                int rate = _refreshRate;
                long interval = (Stopwatch.Frequency + rate - 1) / rate;
                long now = Stopwatch.GetTimestamp();
                // Keep the next deadline on the frame cadence so wake and dispatch
                // overhead do not accumulate. Skip a deadline after a long delay
                // to leave room for the next frame instead of dispatching a burst.
                if (scheduledRate != rate || deadline - now < interval / 2)
                {
                    deadline = now + interval;
                    scheduledRate = rate;
                }

                long dueTime = -Math.Max(1L, Stopwatch.GetElapsedTime(now, deadline).Ticks);
                SetWaitableTimerEx(_hrtHandle, in dueTime, 0, nint.Zero, nint.Zero, nint.Zero, 0);
                WaitForSingleObject(_hrtHandle, 1000);
                if (!_hrtRunning) break;

                // An idle wake can race with arming the next active wait.
                if (Stopwatch.GetTimestamp() < deadline)
                    continue;

                deadline += interval;
                OnFrameTick(null);
            }
            else
            {
                deadline = 0;
                // Parked: nothing to render. Block on the handle — woken at once by
                // WakeLoopLocked's immediate SetWaitableTimerEx (Subscribe / RequestFrame),
                // or re-check after 1 s. An idle window costs ~0 CPU and this thread is
                // NOT destroyed, so a subscribe/dirty burst never pays thread teardown.
                WaitForSingleObject(_hrtHandle, 1000);
                if (!_hrtRunning) break;
            }
        }
    }

    /// <summary>
    /// Background thread loop for the native cross-platform timer (Linux/Android).
    /// </summary>
    private static void NativeTimerLoop()
    {
        while (_nativeTimerRunning)
        {
            if (ShouldTick())
            {
                // Active: re-arm on THIS thread before waiting, decoupled from the
                // UI-thread render round trip (see HighResTimerLoop for rationale).
                _nativeTimer?.Arm(FrameIntervalMicroseconds);
                bool fired = _nativeTimer?.Wait(1000) ?? false;
                if (!_nativeTimerRunning) break;
                if (fired)
                {
                    OnFrameTick(null);
                }
            }
            else
            {
                // Parked: arm a long interval; woken early by WakeLoopLocked's Arm(1).
                _nativeTimer?.Arm(1_000_000L); // ~1 s in microseconds

                // Close the check-then-park race: work can arrive after the
                // ShouldTick() decision above but before this thread arms the
                // parked deadline. In that ordering the long arm would overwrite
                // WakeLoopLocked's immediate arm. Re-check after publishing the
                // parked deadline so either this thread or the waking thread is
                // guaranteed to leave an immediate deadline installed.
                if (!_nativeTimerRunning || ShouldTick())
                {
                    _nativeTimer?.Arm(1);
                }

                _nativeTimer?.Wait(2000);
                if (!_nativeTimerRunning) break;
            }
        }
    }

    private static void OnFrameTick(object? state) => DispatchFrameTick(useCurrentUiTurn: false);

    private static void DispatchFrameTick(bool useCurrentUiTurn)
    {
        Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.TICK);
        Jalium.UI.Diagnostics.HoverTrace.Gauge(Jalium.UI.Diagnostics.HoverTrace.G_TIMER_RUNNING, _timerRunning ? 1 : 0);
        Jalium.UI.Diagnostics.HoverTrace.Gauge(Jalium.UI.Diagnostics.HoverTrace.G_SUBS, _subscriberCount);
        Jalium.UI.Diagnostics.HoverTrace.Gauge(Jalium.UI.Diagnostics.HoverTrace.G_FRAME_INTERVAL_MS, FrameIntervalMs);

        // Skip dispatching while suspended (e.g. Android app paused). The owning
        // timer loop keeps clocking, so rendering resumes immediately when
        // ResumeRendering clears the flag.
        if (_suspended)
        {
            return;
        }

        // Nothing to drive this frame (no subscriber and the keep-alive window has
        // lapsed). Covers the pre-1803 periodic fallback Timer, which fires every
        // interval regardless, and a keep-alive that expired during the wait.
        if (!ShouldTick())
        {
            return;
        }

        // Keep the timer ready during the grace period. Post to the dispatcher
        // when there is pending frame work or a rendering subscriber.
        if (Volatile.Read(ref _frameRequested) == 0 &&
            Volatile.Read(ref _subscriberCount) == 0 && Rendering is null)
        {
            return;
        }

        var dispatcher = Jalium.UI.Threading.Dispatcher.MainDispatcher;
        if (dispatcher != null)
        {
            FrameDispatch dispatch;
            lock (_frameDispatchGate)
            {
                // Coalesce on the current owner. A former main dispatcher's
                // outstanding operation cannot prevent the replacement host
                // from receiving its first frame.
                if (Volatile.Read(ref _framePosted) != 0 && ReferenceEquals(_frameDispatchOwner, dispatcher))
                    return;

                _frameDispatchOwner = dispatcher;
                dispatch = new FrameDispatch(dispatcher, unchecked(++_frameDispatchGeneration), useCurrentUiTurn);
                Volatile.Write(ref _framePosted, 1);
            }

            try
            {
                Action callback = dispatch.Invoke;
                if (useCurrentUiTurn && dispatcher.CoreDispatcher.TryInvokeIdleCallback(callback))
                    return;

                // Recheck the queue after entering the dispatcher. The work that
                // prevented an inline display-link tick may already have run.
                var op = dispatcher.BeginInvoke(callback);
                dispatch.Observe(op);
                return;
            }
            catch
            {
                // Dispatcher unavailable (shutdown race): release the latch so a
                // later tick can retry.
                ReleaseFrame(dispatch);
                return;
            }
        }
    }

    private static void RaiseRendering() => RunFrame(useCurrentUiTurn: false);

    private sealed class FrameDispatch(Dispatcher owner, long generation, bool useCurrentUiTurn)
    {
        internal Dispatcher Owner { get; } = owner;
        internal long Generation { get; } = generation;

        internal void Invoke()
        {
            lock (_frameDispatchGate)
            {
                if (Volatile.Read(ref _framePosted) == 0 || Generation != _frameDispatchGeneration ||
                    !ReferenceEquals(Owner, _frameDispatchOwner) ||
                    !ReferenceEquals(Owner, Dispatcher.MainDispatcher))
                {
                    ReleaseFrame(this);
                    return;
                }
            }

            RunFrame(useCurrentUiTurn, this);
        }

        internal void Observe(DispatcherOperation operation)
        {
            // Shutdown can abort an already queued operation after BeginInvoke
            // returned. Its callback/finally will never execute in that case.
            operation.Aborted += OnOperationFinished;
            operation.Completed += OnOperationFinished;
            // Close the race where termination happened before subscription.
            if (operation.Status is DispatcherOperationStatus.Aborted or DispatcherOperationStatus.Completed)
                OnOperationFinished(operation, EventArgs.Empty);
        }

        private void OnOperationFinished(object? sender, EventArgs args)
        {
            if (sender is not DispatcherOperation operation)
                return;

            operation.Aborted -= OnOperationFinished;
            operation.Completed -= OnOperationFinished;
            if (operation.Status == DispatcherOperationStatus.Aborted)
                ReleaseFrame(this);
        }
    }

    private static void ReleaseFrame(FrameDispatch dispatch)
    {
        lock (_frameDispatchGate)
        {
            if (dispatch.Generation != _frameDispatchGeneration || !ReferenceEquals(dispatch.Owner, _frameDispatchOwner))
                return;

            _frameDispatchOwner = null;
            Volatile.Write(ref _framePosted, 0);
        }
    }

    private static void RunFrame(bool useCurrentUiTurn, FrameDispatch? dispatch = null)
    {
        Interlocked.Exchange(ref _frameRequested, 0);
        Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.RAISE);
        try
        {
            InvokeFrameHandlers(FrameStarting);

            // Mark that we're inside Rendering event invocation.
            _inRaiseRendering = true;
            try
            {
                InvokeRenderingHandlers();
            }
            finally
            {
                _inRaiseRendering = false;
            }

            t_renderInCurrentUiTurn = useCurrentUiTurn;
            try
            {
                InvokeFrameHandlers(FrameReady);
            }
            finally
            {
                t_renderInCurrentUiTurn = false;
            }

            // Safety net: if all Rendering subscribers have been removed but the
            // subscriber count leaked (e.g. Subscribe without matching Unsubscribe),
            // stop the timer to prevent an empty frame loop burning CPU/GPU.
            // UpdateTimerState -> StopTimer sets _hrtRunning / _nativeTimerRunning
            // false, so the self-clocking loop exits on its next iteration.
            if (Rendering is null)
            {
                lock (_timerLock)
                {
                    if (_subscriberCount > 0)
                    {
                        _subscriberCount = 0;
                        UpdateTimerState();
                    }
                }
            }
        }
        finally
        {
            // Release the in-flight latch so the next timer tick may post a fresh
            // frame. Re-arm is NOT done here anymore — the timer self-clocks on its
            // own thread (see OnFrameTick), decoupled from this UI-thread round trip.
            if (dispatch is not null)
                ReleaseFrame(dispatch);
        }
    }

    private static void InvokeFrameHandlers(Action? handlers)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler();
            }
            catch
            {
                // Keep the frame loop alive even if one subscriber fails.
            }
        }
    }

    private static void InvokeRenderingHandlers()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(Rendering))
        {
            try
            {
                handler(null, EventArgs.Empty);
            }
            catch
            {
                // Keep the frame loop alive even if one subscriber fails.
            }
        }
    }

    private static void RequestHighResolutionTimer()
    {
        if (_highResolutionTimerRequested)
        {
            return;
        }

        if (TimeBeginPeriod(HighResolutionTimerPeriodMs) == 0)
        {
            _highResolutionTimerRequested = true;
        }
    }

    private static void ReleaseHighResolutionTimer()
    {
        if (!_highResolutionTimerRequested)
        {
            return;
        }

        _ = TimeEndPeriod(HighResolutionTimerPeriodMs);
        _highResolutionTimerRequested = false;
    }

    [LibraryImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static partial uint TimeBeginPeriod(uint uPeriod);

    [LibraryImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static partial uint TimeEndPeriod(uint uPeriod);

    // ── High-resolution waitable timer (kernel32) ──

    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_MODIFY_STATE = 0x0002;
    private const uint SYNCHRONIZE = 0x00100000;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateWaitableTimerExW(
        nint lpTimerAttributes, nint lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimerEx(
        nint hTimer, in long lpDueTime, int lPeriod,
        nint pfnCompletionRoutine, nint lpArgToCompletionRoutine,
        nint wakeContext, uint tolerableDelay);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);
}
