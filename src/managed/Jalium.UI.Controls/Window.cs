using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Controls.Themes;
using Jalium.UI.Diagnostics;
using Jalium.UI.Documents;
using Jalium.UI.Input;
using Jalium.UI.Input.StylusPlugIns;
using Jalium.UI.Input.TextInput;
using Jalium.UI.Interop;
using Jalium.UI.Interop.Win32;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.UI.Rendering;
using Jalium.UI.Threading;
using Jalium.UI.Controls.DevTools;
using System.Diagnostics;
using RenderTargetDrawingContext = Jalium.UI.Interop.RenderTargetDrawingContext;
using static Jalium.UI.Interop.Win32.Win32Constants;
using static Jalium.UI.Interop.Win32.Win32Methods;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Jalium.UI;

/// <summary>
/// Represents a window in the Jalium.UI framework.
/// </summary>
public partial class Window : ContentControl, IWindowHost, ILayoutManagerHost, IInputDispatcherHost, IAdornerLayerHost, IInputTreeLifetimeHost
{
    bool IWindowHost.ShouldTrackLayoutDirtyBounds =>
        !_elideUiThreadDirtyRectsDuringFullLayout;

    static Window()
    {
        // Platform windows (Linux/Android) enforce Min/Max size in the window
        // system (WM_NORMAL_HINTS / xdg_toplevel hints); re-push whenever the
        // constraint properties change. Win32 windows enforce these in
        // WM_GETMINMAXINFO and ignore this path.
        var pushConstraints = new PropertyChangedCallback(
            static (d, _) => (d as Window)?.UpdatePlatformSizeConstraints());
        MinWidthProperty.OverrideMetadata(typeof(Window), new PropertyMetadata(pushConstraints));
        MinHeightProperty.OverrideMetadata(typeof(Window), new PropertyMetadata(pushConstraints));
        MaxWidthProperty.OverrideMetadata(typeof(Window), new PropertyMetadata(pushConstraints));
        MaxHeightProperty.OverrideMetadata(typeof(Window), new PropertyMetadata(pushConstraints));
        var pushSize = new PropertyChangedCallback(
            static (d, _) => (d as Window)?.UpdatePlatformWindowSize());
        WidthProperty.OverrideMetadata(typeof(Window), new PropertyMetadata(800d, pushSize));
        HeightProperty.OverrideMetadata(typeof(Window), new PropertyMetadata(600d, pushSize));
        // Binding, style and animation updates bypass the CLR setter. Preserve
        // UIElement's composition metadata and forward the effective value.
        OpacityProperty.OverrideMetadata(typeof(Window), new FrameworkPropertyMetadata(OnWindowOpacityChanged));
        if (PlatformFactory.IsMacOS)
        {
            VisibilityProperty.OverrideMetadata(typeof(Window), new PropertyMetadata(
                Visibility.Collapsed, OnMacOSWindowVisibilityChanged, CoerceMacOSWindowVisibility));
            System.ComponentModel.DesignerProperties.IsInDesignModeProperty.OverrideMetadata(typeof(Window),
                new FrameworkPropertyMetadata(OnMacOSWindowDesignModeChanged));
        }
        else if (PlatformFactory.IsLinux)
        {
            // Linux retains its logical-root default, while effective binding
            // and style changes must drive the same native display lifecycle.
            VisibilityProperty.OverrideMetadata(typeof(Window), new PropertyMetadata(
                Visibility.Visible, OnMacOSWindowVisibilityChanged, CoerceMacOSWindowVisibility));
        }
    }

    private static readonly bool ForceFullReplayForD3D12 = IsEnvironmentSwitchEnabled("JALIUM_D3D12_FORCE_FULL_REPLAY");
    // Same escape hatch for Vulkan: every rendered frame repaints the whole
    // scene (damage tracking still throttles idle frames, but nothing renders
    // partially). Diagnosis bisector + mitigation for partial-present
    // artifacts such as stale hover highlights.
    private static readonly bool ForceFullReplayForVulkan = IsEnvironmentSwitchEnabled("JALIUM_VULKAN_FORCE_FULL_REPLAY");
    private static readonly bool DebugRender = IsEnvironmentSwitchEnabled("JALIUM_DEBUG_RENDER");

    // RC2 逃生门：JALIUM_DIRTY_PROMOTE_LEGACY=1 恢复重写前的 promote 管线——
    // fold 后面积做判定 + ring 在 fold 时（present 前）推进 + promote 成功前
    // SeedDirtyHistoryFullWindow 全 ring 重播。刻意不加 readonly：环境变量在测试
    // 进程内不可变，测试需要就地开关（bool 写入原子，运行期只有测试改它）。
    internal static bool LegacyPromoteBehavior = IsEnvironmentSwitchEnabled("JALIUM_DIRTY_PROMOTE_LEGACY");

    // VSync 默认是否禁用（env 缓存，运行期不变）。EnsureRenderTarget 与 WM_EXITSIZEMOVE
    // 共用这唯一来源，避免魔法字符串重复，也保证 resize 结束后不会无视用户的 opt-out。
    private static readonly bool VSyncDisabledByEnv = IsEnvironmentSwitchEnabled("JALIUM_DISABLE_VSYNC");

    /// <inheritdoc />
    protected override Jalium.UI.Automation.Peers.AutomationPeer? OnCreateAutomationPeer()
    {
        return new Jalium.UI.Automation.Peers.WindowAutomationPeer(this);
    }

    /// <summary>
    /// Returns the <see cref="Window"/> that hosts the specified <see cref="DependencyObject"/>,
    /// by walking up the visual tree.
    /// </summary>
    /// <param name="dependencyObject">The element whose host window is to be found.</param>
    /// <returns>The hosting <see cref="Window"/>, or <c>null</c> if not found.</returns>
    public static Window? GetWindow(DependencyObject dependencyObject)
    {
        if (dependencyObject is Window w)
            return w;

        if (dependencyObject is Visual visual)
        {
            Visual? current = visual;
            while (current != null)
            {
                if (current is Window window)
                    return OperatingSystem.IsMacOS() ? window.MacOSInputOwner : window;
                current = current.VisualParent;
            }
        }
        return null;
    }

    private readonly LayoutManager _layoutManager = new();
    private Queue<WeakReference<ScrollViewer>>? _scrollDragCommits;
    private long _lastRenderFrameStart;
    private Queue<WeakReference<VirtualizingStackPanel>>? _scrollCacheRefills;
    private readonly WindowInputDispatcher _inputDispatcher;
    private double _dpiScale = 1.0;
    private nint _refreshRateMonitor;
    private volatile int _monitorRefreshRate;
    private Dispatcher? _dispatcher; // UI thread Dispatcher, captured in Show()

    private int CurrentWindowFrameRate => Math.Min(
        _monitorRefreshRate > 0 ? _monitorRefreshRate : CompositionTarget.RefreshRate,
        CompositionTarget.TargetFrameRate);

    // Android platform state
    private bool _focusVisibilityPending;
    private Thickness _safeAreaInsets;
    private bool _softKeyboardVisible;
    private double _softKeyboardHeight;
    private DeviceOrientation _deviceOrientation;
    // SurfaceHolder.surfaceDestroyed is a hard ownership boundary on Android:
    // once it returns no frame may touch the old ANativeWindow.  This flag is
    // checked at both render-target creation and frame entry so already-queued
    // render work becomes harmless while the Activity swaps surfaces.
    private volatile bool _androidSurfaceAvailable = true;
    private bool IsAndroidRenderingPaused =>
        !_androidSurfaceAvailable || (CompositionTarget.IsRenderingSuspended && PlatformFactory.IsAndroid);
    private const int AndroidLowMemoryCooldownMs = 5000;
    private RenderTarget? _detachedAndroidTarget;
    private long _androidDeviceRetentionBlockedUntil;

    // Render state machine — all flags packed into a single int for atomic access.
    // Prevents race conditions where multiple threads check-then-set individual bools.
    private int _renderState; // Bitfield of RenderStateFlags, accessed via Interlocked
    private const int RenderFlag_Scheduled      = 1 << 0; // A Dispatcher-based render is pending
    private const int RenderFlag_Rendering       = 1 << 1; // Inside RenderFrame execution
    private const int RenderFlag_Requested       = 1 << 2; // InvalidateWindow called during rendering
    private const int RenderFlag_DirtyBetween    = 1 << 3; // InvalidateWindow blocked between frames
    private const int RenderFlag_ElementRequested = 1 << 4; // Element damage registered by the UI thread during rendering
    private const int RenderRequestsDuringFrame = RenderFlag_Requested | RenderFlag_ElementRequested;

    // The refresh-rate render cap was removed: rendering now rides the self-driven
    // CompositionTarget frame loop (InvalidateWindow -> RequestFrame), which is
    // already refresh-rate paced, so a hover burst coalesces to one render per tick
    // without a separate cap timer.

    /// <summary>Atomically sets a flag if it was not already set. Returns true if this call set it.</summary>
    private bool TrySetRenderFlag(int flag)
    {
        int prev, next;
        do
        {
            prev = Volatile.Read(ref _renderState);
            if ((prev & flag) != 0) return false;
            next = prev | flag;
        } while (Interlocked.CompareExchange(ref _renderState, next, prev) != prev);
        return true;
    }

    /// <summary>Atomically sets a flag (unconditionally).</summary>
    private void SetRenderFlag(int flag)
    {
        int prev, next;
        do
        {
            prev = Volatile.Read(ref _renderState);
            next = prev | flag;
        } while (Interlocked.CompareExchange(ref _renderState, next, prev) != prev);
    }

    /// <summary>Atomically clears a flag.</summary>
    private void ClearRenderFlag(int flag)
    {
        int prev, next;
        do
        {
            prev = Volatile.Read(ref _renderState);
            next = prev & ~flag;
        } while (Interlocked.CompareExchange(ref _renderState, next, prev) != prev);
    }

    /// <summary>Reads whether a flag is currently set.</summary>
    private bool HasRenderFlag(int flag) => (Volatile.Read(ref _renderState) & flag) != 0;

    // ── Debug HUD ──
    private readonly RenderDebugHud _debugHud = new();
    private DebugHudOverlay? _debugHudOverlay;
    private sealed class RenderDebugHud
    {
        // ── Enabled flag (off by default, toggle with F3) ──
        public bool Enabled { get; set; }

        private int _shutdown;

        // ── Timing ──
        private readonly System.Diagnostics.Stopwatch _intervalSw = System.Diagnostics.Stopwatch.StartNew();
        private readonly System.Diagnostics.Stopwatch _frameSw = new();
        private int _frameCount;
        private double _lastFrameMs, _worstFrameMs;
        private double _layoutMs, _renderMs, _presentMs;

        // ── Counters (accumulated per interval) ──
        private int _renderFrameCalls, _paintCalls, _processRenderCalls;
        private int _beginDrawFails, _resizeCount;
        private int _fullFrames, _partialFrames, _skippedFrames;
        private int _promotedFrames;      // Partial dirty region that exceeded the area threshold → promoted to full
        private int _capacityExceeded;    // Aggregator hit its soft capacity and performed a forced merge
        private int _dirtyElementCount;
        private int _dirtyRectCount;      // Rects submitted to the native RT on the most recent partial frame
        private double _dirtyCoverageRatio; // Real covered pixel ratio (0-1) of the most recent partial frame

        // ── Snapshot (displayed values, updated once per second) ──
        private double _dFps, _dWorstMs;
        private double _dLayoutMs, _dRenderMs, _dPresentMs;
        private int _dRenderFrameCalls, _dPaintCalls, _dProcessRenderCalls;
        private int _dBeginDrawFails, _dResizeCount;
        private int _dFullFrames, _dPartialFrames, _dSkippedFrames;
        private int _dPromotedFrames, _dCapacityExceeded;
        private int _dDirtyElements, _dDirtyRectCount;
        private double _dDirtyCoverageRatio;

        // ── State ──
        private string _renderPath = "—";
        private string _backendName = "?";
        private string _engineName = "?";
        private int _windowWidth, _windowHeight;
        private float _dpiScale;
        private Rect _dirtyRegion = Rect.Empty;
        private long _gcTotalBytes;
        private int _gcGen0, _gcGen1, _gcGen2;

        // ── Events ──
        public void OnRenderFrame()
        {
            if (Volatile.Read(ref _shutdown) != 0) return;
            _renderFrameCalls++;
            _frameSw.Restart();
        }
        public void OnPaint() => _paintCalls++;
        public void OnProcessRender() => _processRenderCalls++;
        public void OnBeginFail() => _beginDrawFails++;
        public void OnResize() => _resizeCount++;
        public void OnSkipped() => _skippedFrames++;
        public void OnFull() { _fullFrames++; _renderPath = "Full"; }
        public void OnPartial() { _partialFrames++; _renderPath = "Partial"; }
        public void OnCached() => _renderPath = "Cached pixels";
        public void OnPromoted() { _promotedFrames++; _renderPath = "Promoted→Full"; }
        public void OnCapacityExceeded() => _capacityExceeded++;
        public void MarkLayout() => _layoutMs = _frameSw.Elapsed.TotalMilliseconds;
        public void MarkRender() => _renderMs = _frameSw.Elapsed.TotalMilliseconds;
        public void SetBackend(string b) => _backendName = b;
        public void SetEngine(string e) => _engineName = e;
        public void SetWindowSize(int w, int h) { _windowWidth = w; _windowHeight = h; }
        public void SetDpiScale(float s) => _dpiScale = s;
        public void SetDirtyInfo(int elementCount, Rect region) { _dirtyElementCount = elementCount; _dirtyRegion = region; }
        // 口径注意（排障时勿混读，两值取自不同阶段）：rectCount = fold(dirty-history)
        // 之后实际提交给本次 present 的 rect 数；coverageRatio = promote 判定所用面积
        // 比——默认为本帧 raw（fold 前）真实覆盖面积/窗口面积，JALIUM_DIRTY_PROMOTE_LEGACY=1
        // 或 flush 帧时为 fold/ring 重建后的口径。动画期间 Promote%（可由
        // PartialRenderSnapshot 的 promoted/(full+partial+promoted) 推导）应趋近 0。
        public void SetDirtyRegionStats(int rectCount, double coverageRatio)
        {
            _dirtyRectCount = rectCount;
            _dirtyCoverageRatio = coverageRatio;
        }

        /// <summary>
        /// 区间累计计数的直读版本（非 1s 快照）——测试钩子（HUD 关闭时累计器不会被
        /// FlushInterval 复位，单调可断言）。
        /// </summary>
        public (int full, int partial, int promoted, int skipped) CurrentCounters =>
            (_fullFrames, _partialFrames, _promotedFrames, _skippedFrames);

        public readonly Jalium.UI.Diagnostics.FrameHistory FrameHistory = new();

        // Render-thread path only. The present runs on the worker long after
        // RenderFrame returned, so OnEndDraw's UI-thread stopwatch cannot time it and
        // was never reached at all — FrameHistory therefore stayed empty for every
        // window using the render thread (the DEFAULT on Windows), which is exactly why
        // the DevTools FPS readout sat frozen on the single inline frame drawn during
        // startup. The worker hands back the split it was given at capture time plus its
        // own present duration. Deliberately does NOT touch _layoutMs/_renderMs/_presentMs:
        // the UI thread is already timing the NEXT frame into those.
        private double _deferredLayoutMs, _deferredRenderMs, _deferredPresentMs;

        public (double LayoutMs, double RenderMs) CaptureSplitForDeferredPresent()
            => (_layoutMs, Math.Max(0, _renderMs - _layoutMs));

        public void OnDeferredPresent(double layoutMs, double renderMs, double presentMs, int dirtyElements,
            long captureTimestampTicks, long replayTimestampTicks)
        {
            if (Volatile.Read(ref _shutdown) != 0) return;

            double total = layoutMs + renderMs + presentMs;
            _deferredLayoutMs = layoutMs;
            _deferredRenderMs = layoutMs + renderMs;
            _deferredPresentMs = total;
            _lastFrameMs = total;
            if (total > _worstFrameMs) _worstFrameMs = total;
            Interlocked.Increment(ref _frameCount);
            FrameHistory.Push(new Jalium.UI.Diagnostics.FrameHistory.Sample(
                layoutMs, renderMs, presentMs, total, dirtyElements, 0, captureTimestampTicks, replayTimestampTicks));
        }

        public void OnEndDraw()
        {
            if (Volatile.Read(ref _shutdown) != 0) return;

            _deferredPresentMs = 0;
            _presentMs = _frameSw.Elapsed.TotalMilliseconds;
            _lastFrameMs = _presentMs;
            if (_lastFrameMs > _worstFrameMs) _worstFrameMs = _lastFrameMs;
            _frameCount++;

            double layoutMs = _layoutMs;
            double renderMs = Math.Max(0, _renderMs - _layoutMs);
            double presentMs = Math.Max(0, _presentMs - _renderMs);
            FrameHistory.Push(new Jalium.UI.Diagnostics.FrameHistory.Sample(
                layoutMs, renderMs, presentMs, _presentMs, _dirtyElementCount));
        }

        private void FlushInterval()
        {
            if (_intervalSw.Elapsed.TotalSeconds < 1.0) return;

            _dFps = _frameCount / _intervalSw.Elapsed.TotalSeconds;
            _dWorstMs = _worstFrameMs;
            // Prefer the worker's split when this window presents off the UI thread:
            // _layoutMs/_renderMs/_presentMs only describe a frame that ended inline.
            bool deferred = _deferredPresentMs > 0;
            _dLayoutMs = deferred ? _deferredLayoutMs : _layoutMs;
            _dRenderMs = deferred ? _deferredRenderMs : _renderMs;
            _dPresentMs = deferred ? _deferredPresentMs : _presentMs;
            _dRenderFrameCalls = _renderFrameCalls;
            _dPaintCalls = _paintCalls;
            _dProcessRenderCalls = _processRenderCalls;
            _dBeginDrawFails = _beginDrawFails;
            _dResizeCount = _resizeCount;
            _dFullFrames = _fullFrames;
            _dPartialFrames = _partialFrames;
            _dSkippedFrames = _skippedFrames;
            _dPromotedFrames = _promotedFrames;
            _dCapacityExceeded = _capacityExceeded;
            _dDirtyElements = _dirtyElementCount;
            _dDirtyRectCount = _dirtyRectCount;
            _dDirtyCoverageRatio = _dirtyCoverageRatio;

            // Sample GC stats
            _gcTotalBytes = GC.GetTotalMemory(false);
            _gcGen0 = GC.CollectionCount(0);
            _gcGen1 = GC.CollectionCount(1);
            _gcGen2 = GC.CollectionCount(2);

            // Reset accumulators
            _frameCount = 0;
            _renderFrameCalls = 0;
            _paintCalls = 0;
            _processRenderCalls = 0;
            _beginDrawFails = 0;
            _resizeCount = 0;
            _fullFrames = 0;
            _partialFrames = 0;
            _skippedFrames = 0;
            _promotedFrames = 0;
            _capacityExceeded = 0;
            _worstFrameMs = 0;
            _intervalSw.Restart();
        }

        /// <summary>
        /// Readonly snapshot of the partial-render diagnostics.
        /// Exposed so DevTools / custom HUDs can render their own summary.
        /// </summary>
        public (int full, int partial, int promoted, int skipped, int capacityExceeded,
                int dirtyRects, double coverageRatio) PartialRenderSnapshot() =>
            (_dFullFrames, _dPartialFrames, _dPromotedFrames, _dSkippedFrames,
             _dCapacityExceeded, _dDirtyRectCount, _dDirtyCoverageRatio);

        public void UpdateOverlay(DebugHudOverlay? overlay)
        {
            if (Volatile.Read(ref _shutdown) != 0 || !Enabled || overlay == null) return;
            FlushInterval();

            double layoutMs = _dLayoutMs;
            double renderMs = Math.Max(0, _dRenderMs - _dLayoutMs);
            double presentMs = Math.Max(0, _dPresentMs - _dRenderMs);
            string dirtyStr = _dirtyRegion.IsEmpty ? "none"
                : $"{_dirtyRegion.X:F0},{_dirtyRegion.Y:F0} {_dirtyRegion.Width:F0}x{_dirtyRegion.Height:F0}";

            overlay.Update(
                _dFps, _dWorstMs,
                layoutMs, renderMs, presentMs, _dPresentMs,
                _renderPath, _backendName, _engineName,
                _dFullFrames, _dPartialFrames, _dSkippedFrames, _dBeginDrawFails,
                _dDirtyElements, dirtyStr,
                _windowWidth, _windowHeight, _dpiScale,
                _gcTotalBytes, _gcGen0, _gcGen1, _gcGen2,
                _dPromotedFrames, _dCapacityExceeded,
                _dDirtyRectCount, _dDirtyCoverageRatio);
        }

        public void Shutdown()
        {
            Enabled = false;
            if (Interlocked.Exchange(ref _shutdown, 1) != 0) return;

            _intervalSw.Stop();
            _frameSw.Stop();
        }
    }

    private void ReleaseDebugHudResources()
    {
        _debugHud.Shutdown();

        var overlay = _debugHudOverlay;
        _debugHudOverlay = null;
        if (overlay != null)
        {
            overlay.Visibility = Visibility.Collapsed;
            OverlayLayer.Children.Remove(overlay);
        }

        // OverlayLayer can outlive a closed Window when retained by user code.
        // Drop its callback so that external references cannot keep the Window
        // rooted or re-latch rendering demand after teardown.
        OverlayLayer.RenderingDemanded = null;
        _emptyRenderingDemand &= ~EmptyRenderingDemand.DeveloperOverlay;
    }

    private bool _isFirstLayout = true;
    private bool _renderRecoveryInProgress;
    private DispatcherTimer? _renderRecoveryRetryTimer;
    private int _consecutiveRecoverableRenderFailures;
    private int _renderRecoveryRetryDelayMs = RenderRecoveryRetryInitialDelayMs;
    // Consecutive EndDraw InvalidState frames (Interlocked — bumped/cleared on
    // whichever thread presents: UI inline or the render worker) and whether
    // the CURRENT failure run already consumed its one render-target rebuild.
    private int _consecutiveEndDrawInvalidStateFrames;
    private bool _endDrawInvalidStateRebuildAttempted;
    // Consecutive EndDraw PresentFailed frames — same Interlocked discipline
    // and escalation ladder as the InvalidState pair above. Only the UI inline
    // present path produces PresentFailed (native surfaces it exclusively
    // under external pacing, which is never active while the render worker
    // owns the target), but the reset runs on whichever thread presents.
    private int _consecutivePresentFailedFrames;
    private bool _presentFailedRebuildAttempted;
    private long _lastFrameClockRenderTargetAttemptTicks;
    private RenderBackend _renderBackendOverride = RenderBackend.Auto;
    // Backends this window has already burned through, so the fallback ladder
    // never revisits one that failed. Reset only with the window's lifetime.
    private readonly HashSet<RenderBackend> _exhaustedRenderBackends = [];
    private bool _fullInvalidation = true;  // First frame is always full
    // FLIP_SEQUENTIAL with N buffers: buffer K's non-dirty area still has content
    // from frame K-N.  We must repaint the union of the last N-1 dirty regions
    // to cover all stale buffers.  With FrameCount=3, track 2 previous regions.
    // Store per-frame region snapshots (array of rects) instead of a single
    // bounding rect so that scattered small dirty patches across frames don't
    // ratchet the Union into a giant bounding box.
    private const int DirtyHistoryCount = 2;
    private readonly Rect[][] _dirtyHistory = new Rect[DirtyHistoryCount][];
    private int _dirtyHistoryIndex;
    // ── FLIP_SEQUENTIAL follow-up flush ──────────────────────────────────
    // A one-shot present (partial OR full) refreshes only the CURRENT swap-chain
    // back buffer; the other buffer(s) keep stale/blank pixels. The dirty-history
    // fold only repairs them on a SUBSEQUENT rendered frame, which the idle-frame-
    // skip (see RenderFrame) suppresses once activity settles — so the last change
    // shows through as intermittent blank nav text / page cards until a resize
    // forces a full present. After a successful non-empty present we arm this
    // counter with (swapBufferCount - 1) follow-up "flush" frames that re-present
    // the dirty-history union so every back buffer converges. Drained one-per-frame
    // in RenderFrame; a flush frame NEVER re-arms it (isFlushFrame guard), so it
    // decreases strictly to 0 — no render loop. UI-thread only (RenderFrame).
    private int _partialPresentsToFlush;
    // Alternate-buffer convergence uses a short idle grace outside live resize.
    // A real frame replaces the armed timer, so continuous hover/animation work
    // does not spend an extra Present after every useful Present. Once activity
    // settles, the final dirty-history replay still converges the remaining
    // buffers. Live resize keeps the immediate path because exposed resize bands
    // must become coherent without waiting for a quiet period.
    private long _backBufferConvergenceDeadline;
    private long _lastScrollOffsetChange;

    // Zero until the first successful D3D12 present on the current swap chain.
    // Its buffer count stays fixed for the lifetime of that chain.
    private const int DefaultSwapBufferCount = 2;
    private int _lastSwapBufferCount;
    // ── Full-frame witness, for the idle-resource reclaimer ──────────────
    // Wall-clock tick at which the most recent SUCCESSFULLY PRESENTED whole-window frame BEGAN
    // rendering (full or promoted; a partial frame never counts).
    //
    // The reclaimer needs to know whether a visual is still on screen, and asks
    // Visual.LastRenderedTickMs — "when did this element last paint". Under partial presents that
    // question does not answer the one being asked: an element that is perfectly visible but has
    // not CHANGED is outside every dirty rect and therefore paints on no frame at all, for as long
    // as the user leaves it alone. Left on its own the reclaimer reads that as "off screen" and
    // frees the element's resources — for an Image, the decoded pixels and GPU upload of a bitmap
    // the window is displaying right now.
    //
    // Pairing the two stamps restores the intended meaning: a whole-window frame that began AFTER
    // the element last painted, and still did not paint it, is proof the element was not on screen
    // during that frame — whether it was collapsed, detached, or scrolled out of the viewport. The
    // frame's START is recorded rather than its end so an element painted during a frame that
    // straddles a tick boundary is never mistaken for one the frame skipped.
    private long _lastFullFramePaintStartTickMs;

    /// <summary>
    /// Tick at which this window's most recent presented whole-window frame started rendering, or
    /// 0 when it has never presented one.
    /// </summary>
    internal long LastFullFramePaintStartTickMs => Volatile.Read(ref _lastFullFramePaintStartTickMs);

    private void MarkFullFramePainted(long frameStartTickMs) =>
        Volatile.Write(ref _lastFullFramePaintStartTickMs, frameStartTickMs);

    private long _lastRenderTicks;          // Timestamp of last completed render (for rate-limiting)
    // Monotonic count of frames that reached a successful Present. Unlike
    // _lastRenderTicks it cannot alias when two fast frames finish in the same
    // millisecond, so startup can prove that the hidden first-frame render
    // populated the swap chain before making the native window visible.
    private long _successfulPresentCount;
    internal long SuccessfulPresentCount => Interlocked.Read(ref _successfulPresentCount);
    private long _lastSuccessfulPresentTickMs;
    private long _lastBackendReclaimedPresentCount = -1;

    private void RecordSuccessfulPresent()
    {
        Volatile.Write(ref _lastSuccessfulPresentTickMs, Environment.TickCount64);
        NoteSuccessfulPresent();
    }

    internal bool BackendResourcesMayBeReclaimed(long nowMs, int idleTimeoutMs)
    {
        long frames = Interlocked.Read(ref _successfulPresentCount);
        return frames > 0 && frames != _lastBackendReclaimedPresentCount &&
            nowMs - Volatile.Read(ref _lastSuccessfulPresentTickMs) >= idleTimeoutMs;
    }

    // ── Frame-presented handshake ──────────────────────────────────────────
    // Opt-in. Successful Present calls are queued by serial; the swap-chain
    // frame-latency waitable's retire signal pops the oldest serial and raises
    // FramePresented. That waitable is the only cross-platform/public signal
    // Jalium has for "the compositor finished with this frame"; it does not
    // expose the display's vertical-blank timestamp. When the backend has no
    // waitable (Vulkan/software/older runtime), no serial is queued and the
    // event never fires, so callers must keep a timeout fallback.
    private static readonly bool PresentHandshakeEnabledByDefault =
        IsEnvironmentSwitchEnabled("JALIUM_PRESENT_HANDSHAKE");
    private PresentCompletionTracker? _presentHandshakeTracker;
    private volatile bool _presentHandshakeEnabled = PresentHandshakeEnabledByDefault;
    // Last render target the handshake refused to track (no waitable, or a
    // frame latency the FIFO pairing cannot model). Cached so an enabled-but-
    // unsupported window pays one reference compare per Present instead of a
    // capability P/Invoke; cleared wherever the tracker is reset, which is
    // exactly where the render target (or its swap chain) changes identity.
    private RenderTarget? _presentHandshakeRejectedTarget;
    // Adaptive native latency can change while this target is presenting.
    // Once that breaks an active FIFO pairing, wait for a target/queue reset.
    private RenderTarget? _presentHandshakeInvalidatedTarget;

    /// <summary>
    /// Occurs on the UI thread when the compositor has retired a frame that
    /// this window successfully presented. The event is raised from the
    /// swap-chain frame-latency waitable, so it is a retirement notification,
    /// not a per-frame display timestamp. Subscribers that need to avoid a
    /// wet-to-dry gap should keep their wet ink until the event whose
    /// <see cref="FramePresentedEventArgs.PresentSerial"/> covers the frame
    /// that contains the dry ink.
    /// </summary>
    /// <remarks>
    /// Disabled by default. Enable with <see cref="IsPresentHandshakeEnabled"/>
    /// or the <c>JALIUM_PRESENT_HANDSHAKE=1</c> environment variable. When the
    /// active backend has no DXGI frame-latency waitable, or the swap chain's
    /// maximum frame latency is not 1, <see cref="IsPresentHandshakeSupported"/>
    /// is false and the event does not fire.
    /// <para>
    /// Timing by rendering mode: with the D3D12 render worker (the Windows
    /// default) the retire of the final frame of an idle period is observed by
    /// a pixel-identical follow-up present, so the event still fires after the
    /// last real frame. On the inline non-pacing path (vsync disabled or after
    /// a render-worker fallback) the waitable is consumed by the next frame's
    /// BeginDraw, so a retire is reported at the START of the next frame at
    /// the earliest — an idle window reports nothing until new content
    /// renders. Subscribers must keep a timeout fallback for both cases, and
    /// for the event being dropped entirely during window teardown.
    /// </para>
    /// <para>
    /// The symbol names of this event, its argument type, and the handshake
    /// properties are an external reflection contract (the ink layer bridges
    /// them by name); renames are breaking changes for those consumers.
    /// </para>
    /// </remarks>
    public event EventHandler<FramePresentedEventArgs>? FramePresented;

    /// <summary>
    /// Gets or sets whether this window tracks successful Presents and raises
    /// <see cref="FramePresented"/> when their retire signal arrives.
    /// Defaults to the <c>JALIUM_PRESENT_HANDSHAKE</c> environment switch,
    /// which is off when unset. Disabling drops queued-but-not-yet-retired
    /// serials without raising further events.
    /// </summary>
    public bool IsPresentHandshakeEnabled
    {
        get => _presentHandshakeEnabled;
        set
        {
            if (_presentHandshakeEnabled == value)
            {
                return;
            }

            _presentHandshakeEnabled = value;
            if (!value)
            {
                Interlocked.Exchange(ref _presentHandshakeTracker, null)?.Clear();
            }
        }
    }

    /// <summary>
    /// Gets whether the active render target exposes a frame-latency waitable
    /// that can report compositor retirement, with a maximum frame latency of
    /// 1 (the FIFO serial pairing assumes one retire signal per queued
    /// Present; the waitable is created with <c>MaxFrameLatency</c> pre-armed
    /// capacity signals, so a higher latency would pop serials early and
    /// report frames as presented while they are still in flight). False on
    /// backends without a waitable; callers must fall back to a timeout or
    /// keep the current wet-ink policy. If native adaptive latency breaks an
    /// active pairing, support remains false until resize or target recreation
    /// resets the queue. Use <c>JALIUM_MAX_FRAME_LATENCY=1</c> for fixed depth.
    /// </summary>
    public bool IsPresentHandshakeSupported
    {
        get
        {
            var renderTarget = RenderTarget;
            if (renderTarget is not { IsValid: true } ||
                ReferenceEquals(renderTarget, Volatile.Read(ref _presentHandshakeInvalidatedTarget)) ||
                renderTarget.GetFrameLatencyWaitable() == nint.Zero)
            {
                return false;
            }

            // A missing PresentInfo means an older native runtime: those
            // predate the JALIUM_MAX_FRAME_LATENCY knob and always created
            // the waitable with latency 1, so treat them as supported.
            return renderTarget.GetPresentInfo() is not { } info ||
                info.MaxFrameLatency <= 1;
        }
    }

    /// <summary>
    /// Gets the serial of the most recent successful Present, or 0 when the
    /// handshake is disabled or unsupported, or after a render-target rebuild
    /// (serials resume from the window-lifetime monotonic count on the next
    /// Present). Capture this value at a wet-to-dry commit and wait for a
    /// <see cref="FramePresented"/> event with a serial greater than it.
    /// </summary>
    public long LastQueuedFrameSerial =>
        Volatile.Read(ref _presentHandshakeTracker)?.LastQueuedSerial ?? 0;

    /// <summary>
    /// Gets the serial of the most recent Present whose retire signal arrived,
    /// or 0 when none has been observed.
    /// </summary>
    public long LastPresentedFrameSerial =>
        Volatile.Read(ref _presentHandshakeTracker)?.LastPresentedSerial ?? 0;

    private PresentCompletionTracker? EnsurePresentHandshakeTracker()
    {
        var tracker = Volatile.Read(ref _presentHandshakeTracker);
        if (tracker != null)
        {
            if (!_presentHandshakeEnabled)
            {
                return null;
            }

            if (IsPresentHandshakeSupported)
            {
                return tracker;
            }

            // The native worker can adapt its queue depth in BeginDraw/EndDraw.
            // Re-check before queueing or retiring: pre-armed capacity signals
            // from a deeper queue cannot safely confirm these pending serials.
            var invalidatedTarget = RenderTarget;
            Volatile.Write(ref _presentHandshakeInvalidatedTarget, invalidatedTarget);
            Volatile.Write(ref _presentHandshakeRejectedTarget, invalidatedTarget);
            Interlocked.Exchange(ref _presentHandshakeTracker, null)?.Clear();
            if (invalidatedTarget != null)
            {
                LogPresentHandshakeUnsupported(invalidatedTarget);
            }
            return null;
        }

        if (!_presentHandshakeEnabled)
        {
            return null;
        }

        var renderTarget = RenderTarget;
        if (renderTarget == null ||
            ReferenceEquals(renderTarget, Volatile.Read(ref _presentHandshakeRejectedTarget)))
        {
            return null;
        }

        if (!IsPresentHandshakeSupported)
        {
            // Cache the refusal per render target: reset sites detach the
            // tracker exactly where the target changes identity, so a fallback
            // to a backend without a waitable cannot keep queueing serials
            // against a swap chain that will never produce retire signals.
            Volatile.Write(ref _presentHandshakeRejectedTarget, renderTarget);
            LogPresentHandshakeUnsupported(renderTarget);
            return null;
        }

        var created = new PresentCompletionTracker();
        tracker = Interlocked.CompareExchange(ref _presentHandshakeTracker, created, null) ?? created;
        if (!_presentHandshakeEnabled)
        {
            // Disabling raced the attach; undo it so no tracker outlives the
            // disabled state.
            Interlocked.CompareExchange(ref _presentHandshakeTracker, null, tracker);
            return null;
        }

        return tracker;
    }

    private void LogPresentHandshakeUnsupported(RenderTarget renderTarget)
    {
        // One line per refused render target: cheap enough to leave
        // unconditional, and it is the diagnosable answer to "why does
        // FramePresented never fire here?".
        string reason;
        if (renderTarget.GetFrameLatencyWaitable() == nint.Zero)
        {
            reason = "backend has no frame-latency waitable";
        }
        else
        {
            int maxFrameLatency = renderTarget.GetPresentInfo()?.MaxFrameLatency ?? 0;
            reason =
                $"swap-chain MaxFrameLatency is {maxFrameLatency}, " +
                "but the handshake requires 1 (JALIUM_MAX_FRAME_LATENCY)";
        }

        Debug.WriteLine($"[PresentHandshake] Not tracking this render target: {reason}.");
    }

    private void NoteSuccessfulPresent()
    {
        long serial = Interlocked.Increment(ref _successfulPresentCount);
        if (serial == 1 && OperatingSystem.IsAndroid())
            Application.Current?.AndroidStartupFrame?.TrySetResult();
        EnsurePresentHandshakeTracker()?.Queue(serial);
    }

    private void NotePresentRetired()
    {
        var tracker = EnsurePresentHandshakeTracker();
        if (tracker == null)
        {
            return;
        }

        long? serial = tracker.Retire();
        if (serial is null)
        {
            return;
        }

        RaiseFramePresented(new FramePresentedEventArgs(serial.Value, Environment.TickCount64));
    }

    private void ResetPresentHandshakeQueue()
    {
        // Reset sites are exactly where the render target (or its swap chain)
        // changes identity: target rebuilds, composition promotion, discarding
        // resizes, pacing restarts. Pending serials belong to the old swap
        // chain, and support must be re-evaluated for the new one, so drop the
        // tracker entirely — the next successful Present re-creates it after a
        // fresh capability check.
        Interlocked.Exchange(ref _presentHandshakeTracker, null)?.Clear();
        Volatile.Write(ref _presentHandshakeRejectedTarget, null);
        Volatile.Write(ref _presentHandshakeInvalidatedTarget, null);
        Volatile.Write(ref _lastSwapBufferCount, 0);
    }

    private void RaiseFramePresented(FramePresentedEventArgs args)
    {
        var handlers = FramePresented;
        if (handlers == null)
        {
            return;
        }

        var dispatcher = _dispatcher ?? Dispatcher.MainDispatcher;
        if (dispatcher == null)
        {
            // Teardown (or a dispatcher-less window): the documented contract
            // is a UI-thread event, and calling subscribers synchronously on
            // the retire-harvesting thread would violate it. Drop the
            // notification — callers keep their timeout fallback.
            return;
        }

        if (!dispatcher.CheckAccess())
        {
            try
            {
                dispatcher.BeginInvokeCritical(() => InvokeFramePresented(handlers, args));
            }
            catch
            {
                // Window teardown raced the retire callback. Keeping wet ink
                // on the caller's timeout path is safer than throwing here.
            }
            return;
        }

        InvokeFramePresented(handlers, args);
    }

    private void InvokeFramePresented(
        EventHandler<FramePresentedEventArgs> handlers,
        FramePresentedEventArgs args)
    {
        foreach (EventHandler<FramePresentedEventArgs> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, args);
            }
            catch
            {
                // A subscriber failure must not tear down the present path.
            }
        }
    }

    private Timer? _renderThrottleTimer;    // Deferred render when rate-limited or waiting for the GPU
    private long _suppressEscapeUntilTick;

    // ── Frame-latency-waitable scheduling ────────────────────────────────
    // When the underlying render target supports an OS-level frame-latency
    // waitable HANDLE (currently: D3D12 with FRAME_LATENCY_WAITABLE_OBJECT
    // flag), a background thread blocks on it and pokes the dispatcher
    // every time the swap chain releases a back buffer. ScheduleDeferredRender
    // is then a near-no-op — the pacer fires the next render exactly at the
    // moment the GPU pipeline can accept it, so the BeginDraw fast-fail
    // retry loop disappears. Falls back to timer-based scheduling when
    // _frameLatencyWaitable is zero (older platforms / non-D3D12 backends).
    private nint _frameLatencyWaitable;
    private Thread? _framePacerThread;
    private int _framePending; // 0 = idle, 1 = a frame is queued for the next waitable signal
    private const uint FRAME_PACER_TIMEOUT_MS = 1000;
    private const uint WAIT_OBJECT_0_CONST = 0;
    private const uint WAIT_TIMEOUT_CONST = 0x00000102;
    // Per-dirty-element state.  PreLayoutBounds captures where the element WAS
    // when AddDirtyElement was first called in this frame (before UpdateLayout).
    // PreciseLocalRects (optional) lets callers mark only a sub-rectangle of the
    // element dirty — caret blink, focus ring, progress-bar fill — instead of
    // the whole control. Post-layout bounds are computed at render time.
    // Both dictionaries retain their backing arrays across frames. Storing the
    // damage as a value avoids allocating an object on every registration.
    private struct DirtyElementEntry
    {
        public Rect PreLayoutBounds;
        public List<Rect>? PreciseLocalRects;
        // RC4-a：本帧无法 present 该条目（bounds 为空且 layout 仍无效）时保留重试的
        // 次数；上限 3 防恒无效元素自旋（见 RetainOrDropFrameDirty）。
        public byte RetryCount;
        // RC4-c：注册时元素上一次真实被 present 覆盖的屏幕 AABB（UIElement.LastDirtyBounds
        // 快照）。与 PreLayoutBounds 一起提交，封住"先改值后失效 + 长空闲后不连续跳变"
        // 留下的残影（连续动画的上一帧位置本由 dirty-history fold 覆盖）。
        public Rect PrevPaintedBounds;
    }
    // 活动脏集（非 readonly：RenderFrame 以引用互换方式把它换成捕获集，见
    // SwapDirtyForFrame）。后台线程只经 AddDirtyElement/AddDirtyRect 在 _dirtyLock
    // 下触碰当前活动实例。
    private Dictionary<UIElement, DirtyElementEntry> _dirtyElements = new();
    // Free-floating dirty rects in window (screen) coordinates. Populated by
    // AddDirtyRect — used when an animation / compositor system knows a region
    // changed but doesn't own a single UIElement.
    private List<Rect> _dirtyFreeRects = new();
    // ── RC4-a 事务化消费：帧捕获容器 ──
    // RenderFrame 开帧时（锁内）与活动容器引用互换；此后到帧收尾为止由 UI 线程独占
    // （读不加锁），帧内新到的 AddDirtyElement 落入换上来的空活动集，不再被"计算后
    // Clear"竞窗吞掉。收尾三选一：present 成功 → DiscardFrameDirty；空 aggregator
    // 早退 → RetainOrDropFrameDirty；其余一切未 present 的退出（BeginDraw 重试、
    // EndDraw 失败、异常）→ finally 兜底 MergeBackFrameDirty。帧间不变量：两个捕获
    // 容器恒为空。
    private Dictionary<UIElement, DirtyElementEntry> _frameDirtyElements = new();
    private List<Rect> _frameDirtyFreeRects = new();
    // Used by one RenderFrame at a time. Back-buffer history keeps its own snapshots.
    private DirtyRegionAggregator? _frameDirtyRegions;
    // 每次 full-invalidation 请求自增；帧在 swap 时快照，DiscardFrameDirty 仅当序列
    // 未变才清 _fullInvalidation——帧中到达的 RequestFullInvalidation 不会被成功
    // present 的提交顺手吞掉。受 _dirtyLock 保护。
    private long _fullInvalidationSeq;
    private readonly object _dirtyLock = new(); // Protects _dirtyElements from cross-thread access
    // A full frame will cover every layout displacement. This scope is enabled
    // only around UI-thread UpdateLayout, before dirty capture, so arrange-time
    // free rects can be skipped without dropping late or background changes.
    private bool _elideUiThreadDirtyRectsDuringFullLayout;
    private int _appliedDwmTopMarginPhysical = -1;
    private bool _attemptedAutoWindowIcon;
    private bool _contentRendered;
    private int _startupFramesTraced;
    private bool _isSyncingPosition;
    private Rect _restoreBounds;
    // Pre-fullscreen snapshot: bounds (screen px), WS style, and WindowState to restore.
    private bool _isFullScreen;
    private RECT _fullScreenSavedRect;
    private uint _fullScreenSavedStyle;
    private WindowState _fullScreenPreviousState;
    private readonly List<Window> _ownedWindows = [];
    private readonly Jalium.UI.WindowCollection _ownedWindowCollection;
    private const double DefaultTitleBarHeightDip = 32.0;
    private const int GpuBusyRetryDelayMs = 1;
    // Consecutive TryBeginDraw failures. The first few retries stay at
    // GpuBusyRetryDelayMs (a one-frame GPU hiccup must not add latency); a
    // longer streak backs off geometrically up to one refresh interval so a
    // surface that keeps refusing frames (throttled GPU, WSI repair window)
    // cannot turn the retry into a ~1 kHz layout + dirty-region spin — on a
    // phone that is a positive thermal feedback loop (hotter → GPU throttles
    // → more failures → faster spin). Reset by every successful BeginDraw.
    private int _beginDrawFailureStreak;
    private const int GpuBusyRetryFastAttempts = 4;
    private const int RenderRecoveryRetryInitialDelayMs = 120;
    private const int RenderRecoveryRetryMaxDelayMs = 2000;
    private const int DeviceLostBackendFallbackThreshold = 2;
    // EndDraw returning InvalidState is normally a one-frame drop on a healthy
    // device, but a driver that persistently fails lazy pipeline/shader creation
    // (Vulkan folds those into INVALID_STATE) reports it EVERY frame and plain
    // per-frame retry would spin black forever. Unit: consecutive FAILED FRAMES
    // (any successfully presented frame resets the run). One full run rebuilds
    // the render target; a second full run after that rebuild advances the
    // backend fallback order (e.g. Vulkan → Software).
    private const int EndDrawInvalidStateEscalationFrames = 30;
    // EndDraw returning PresentFailed is normally a one-frame hiccup (mode
    // change, resize race) on a healthy device, but a software backend whose
    // per-present buffer lock keeps failing — or any other endless
    // PRESENT_FAILED source — reports it EVERY frame, and the plain
    // retry-without-escalation branch would loop black forever with zero log
    // output. Same unit and escalation ladder as InvalidState above (rebuild,
    // then backend fallback; a presented frame resets the run). The Vulkan
    // swapchain-repair window emits PRESENT_FAILED for only a bounded handful
    // of frames (≤8) before escalating itself to DEVICE_LOST, so this
    // threshold can never preempt the dedicated device-loss recovery.
    private const int PresentFailedEscalationFrames = 30;
    // Frame-clock driven render-target recovery (see OnFrameStarting): minimum
    // milliseconds between EnsureRenderTarget attempts while the target is
    // missing. The DispatcherTimer retry chain bottoms out in
    // System.Threading.Timer (thread pool) and never fires under pool
    // starvation; the frame clock runs on its own dedicated thread and cannot.
    private const int FrameClockRenderTargetRetryIntervalMs = 1000;
    private const string D3D12ForceWarpEnvironmentVariable = "JALIUM_D3D12_FORCE_WARP";
    private const string D3D12AllowBasicDisplayRouteEnvironmentVariable =
        "JALIUM_D3D12_ALLOW_BASIC_DISPLAY_ROUTE";

    private static bool IsEnvironmentSwitchEnabled(string variableName)
    {
        var value = Environment.GetEnvironmentVariable(variableName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || value.Equals("on", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets the layout manager for this window.
    /// </summary>
    LayoutManager ILayoutManagerHost.LayoutManager => _layoutManager;


    /// <summary>
    /// Identifies the Title dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Content)]
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(Window),
            new PropertyMetadata("Window", OnTitleChanged));

    /// <summary>
    /// Identifies the WindowState dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public static readonly DependencyProperty WindowStateProperty =
        DependencyProperty.Register(nameof(WindowState), typeof(WindowState), typeof(Window),
            new PropertyMetadata(WindowState.Normal, OnWindowStateChanged, CoercePlatformWindowState));

    /// <summary>
    /// Identifies the TitleBarStyle dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public static readonly DependencyProperty TitleBarStyleProperty =
        DependencyProperty.Register(nameof(TitleBarStyle), typeof(WindowTitleBarStyle), typeof(Window),
            new PropertyMetadata(WindowTitleBarStyle.Custom, OnTitleBarStyleChanged));

    /// <summary>
    /// Identifies the <see cref="TitleBarStyleKey"/> dependency property.
    /// </summary>
    /// <remarks>
    /// When set, the value is used as a resource key to look up a <see cref="UI.Style"/>
    /// from the window's resource tree (via <see cref="FrameworkElement.TryFindResource"/>).
    /// The resolved style is applied to the application <see cref="TitleBar"/>,
    /// including the Linux fallback when native decorations are unavailable.
    /// If <see cref="CustomTitleBarStyle"/> is also set, that wins over the keyed lookup.
    /// </remarks>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public static readonly DependencyProperty TitleBarStyleKeyProperty =
        DependencyProperty.Register(nameof(TitleBarStyleKey), typeof(object), typeof(Window),
            new PropertyMetadata(null, OnTitleBarStyleResolutionChanged));

    /// <summary>
    /// Identifies the <see cref="CustomTitleBarStyle"/> dependency property.
    /// </summary>
    /// <remarks>
    /// Directly assigns a <see cref="UI.Style"/> to the custom <see cref="TitleBar"/>.
    /// Takes precedence over <see cref="TitleBarStyleKey"/> and applies to the
    /// Linux native-decoration fallback as well.
    /// </remarks>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public static readonly DependencyProperty CustomTitleBarStyleProperty =
        DependencyProperty.Register(nameof(CustomTitleBarStyle), typeof(Style), typeof(Window),
            new PropertyMetadata(null, OnTitleBarStyleResolutionChanged));

    /// <summary>
    /// Identifies the SystemBackdrop dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public static readonly DependencyProperty SystemBackdropProperty =
        DependencyProperty.Register(nameof(SystemBackdrop), typeof(WindowBackdropType), typeof(Window),
            new PropertyMetadata(WindowBackdropType.None, OnSystemBackdropChanged));

    /// <summary>
    /// Identifies the Topmost dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public static readonly DependencyProperty TopmostProperty =
        DependencyProperty.Register(nameof(Topmost), typeof(bool), typeof(Window),
            new PropertyMetadata(false, OnTopmostChanged));

    /// <summary>
    /// Identifies the SizeToContent dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Behavior)]
    public static readonly DependencyProperty SizeToContentProperty =
        DependencyProperty.Register(nameof(SizeToContent), typeof(SizeToContent), typeof(Window),
            new PropertyMetadata(SizeToContent.Manual, static (d, _) => ((Window)d).InvalidateMeasure()));

    /// <summary>
    /// Identifies the ResizeMode dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Behavior)]
    public static readonly DependencyProperty ResizeModeProperty =
        DependencyProperty.Register(nameof(ResizeMode), typeof(ResizeMode), typeof(Window),
            new PropertyMetadata(ResizeMode.CanResize, OnResizeModeChanged));

    /// <summary>
    /// Identifies the WindowStyle dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public static readonly DependencyProperty WindowStyleProperty =
        DependencyProperty.Register(nameof(WindowStyle), typeof(WindowStyle), typeof(Window),
            new PropertyMetadata(WindowStyle.SingleBorderWindow, OnWindowStyleChanged));

    /// <summary>
    /// Identifies the LeftWindowCommands dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public static readonly DependencyProperty LeftWindowCommandsProperty =
        DependencyProperty.Register(nameof(LeftWindowCommands), typeof(FrameworkElement), typeof(Window),
            new PropertyMetadata(null, OnWindowTitleBarPresentationChanged));

    /// <summary>
    /// Identifies the RightWindowCommands dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public static readonly DependencyProperty RightWindowCommandsProperty =
        DependencyProperty.Register(nameof(RightWindowCommands), typeof(FrameworkElement), typeof(Window),
            new PropertyMetadata(null, OnWindowTitleBarPresentationChanged));

    /// <summary>
    /// Identifies the IsShowIcon dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public static readonly DependencyProperty IsShowIconProperty =
        DependencyProperty.Register(nameof(IsShowIcon), typeof(bool), typeof(Window),
            new PropertyMetadata(true, OnWindowTitleBarPresentationChanged));

    /// <summary>
    /// Identifies the IsShowTitle dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public static readonly DependencyProperty IsShowTitleProperty =
        DependencyProperty.Register(nameof(IsShowTitle), typeof(bool), typeof(Window),
            new PropertyMetadata(true, OnWindowTitleBarPresentationChanged));

    /// <summary>
    /// Identifies the IsShowTitleBar dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public static readonly DependencyProperty IsShowTitleBarProperty =
        DependencyProperty.Register(nameof(IsShowTitleBar), typeof(bool), typeof(Window),
            new PropertyMetadata(true, OnWindowTitleBarPresentationChanged));

    /// <summary>
    /// Identifies the IsShowMinimizeButton dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public static readonly DependencyProperty IsShowMinimizeButtonProperty =
        DependencyProperty.Register(nameof(IsShowMinimizeButton), typeof(bool), typeof(Window),
            new PropertyMetadata(true, OnWindowTitleBarPresentationChanged));

    /// <summary>
    /// Identifies the IsShowMaximizeButton dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public static readonly DependencyProperty IsShowMaximizeButtonProperty =
        DependencyProperty.Register(nameof(IsShowMaximizeButton), typeof(bool), typeof(Window),
            new PropertyMetadata(true, OnWindowTitleBarPresentationChanged));

    /// <summary>
    /// Identifies the IsShowCloseButton dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public static readonly DependencyProperty IsShowCloseButtonProperty =
        DependencyProperty.Register(nameof(IsShowCloseButton), typeof(bool), typeof(Window),
            new PropertyMetadata(true, OnWindowTitleBarPresentationChanged));

    /// <summary>
    /// Identifies the HasSystemMenu dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public static readonly DependencyProperty HasSystemMenuProperty =
        DependencyProperty.Register(nameof(HasSystemMenu), typeof(bool), typeof(Window),
            new PropertyMetadata(true));

    /// <summary>
    /// Identifies the TitleBarFontSize dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Typography)]
    public static readonly DependencyProperty TitleBarFontSizeProperty =
        DependencyProperty.Register(nameof(TitleBarFontSize), typeof(double), typeof(Window),
            new PropertyMetadata(14.0, OnWindowTitleBarPresentationChanged));

    /// <summary>
    /// Identifies the TitleBarHeight dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public static readonly DependencyProperty TitleBarHeightProperty =
        DependencyProperty.Register(nameof(TitleBarHeight), typeof(double), typeof(Window),
            new PropertyMetadata(DefaultTitleBarHeightDip, OnWindowTitleBarPresentationChanged));

    /// <summary>
    /// Identifies the WindowIcon dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public static readonly DependencyProperty WindowIconProperty =
        DependencyProperty.Register(nameof(WindowIcon), typeof(ImageSource), typeof(Window),
            new PropertyMetadata(null, OnWindowTitleBarPresentationChanged));

    /// <summary>
    /// WPF-compatible alias for the historical <see cref="WindowIconProperty"/>.
    /// </summary>
    public static readonly DependencyProperty IconProperty = WindowIconProperty;

    /// <summary>
    /// Identifies the Left dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public static readonly DependencyProperty LeftProperty =
        DependencyProperty.Register(nameof(Left), typeof(double), typeof(Window),
            new PropertyMetadata(double.NaN, OnPositionChanged));

    /// <summary>
    /// Identifies the Top dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public static readonly DependencyProperty TopProperty =
        DependencyProperty.Register(nameof(Top), typeof(double), typeof(Window),
            new PropertyMetadata(double.NaN, OnPositionChanged));

    /// <summary>
    /// Identifies the WindowStartupLocation dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public static readonly DependencyProperty WindowStartupLocationProperty =
        DependencyProperty.Register(nameof(WindowStartupLocation), typeof(WindowStartupLocation), typeof(Window),
            new PropertyMetadata(WindowStartupLocation.Manual));

    /// <summary>
    /// Identifies the ShowInTaskbar dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public static readonly DependencyProperty ShowInTaskbarProperty =
        DependencyProperty.Register(nameof(ShowInTaskbar), typeof(bool), typeof(Window),
            new PropertyMetadata(true, OnShowInTaskbarChanged));

    /// <summary>
    /// Identifies the ShowActivated dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public static readonly DependencyProperty ShowActivatedProperty =
        DependencyProperty.Register(nameof(ShowActivated), typeof(bool), typeof(Window),
            new PropertyMetadata(true));



    /// <summary>
    /// Gets or sets the window title.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Content)]
    public string Title
    {
        get => (string)(GetValue(TitleProperty) ?? "Window");
        set => SetValue(TitleProperty, value);
    }

    /// <summary>
    /// Gets or sets the window state.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public WindowState WindowState
    {
        get => (WindowState)GetValue(WindowStateProperty)!;
        set => SetValue(WindowStateProperty, value);
    }

    /// <summary>
    /// Gets or sets the title bar style.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public WindowTitleBarStyle TitleBarStyle
    {
        get => (WindowTitleBarStyle)(GetValue(TitleBarStyleProperty) ?? WindowTitleBarStyle.Custom);
        set => SetValue(TitleBarStyleProperty, value);
    }

    /// <summary>
    /// Gets or sets a resource key used to look up the <see cref="UI.Style"/> applied to
    /// the custom <see cref="TitleBar"/>. The key is resolved against this window's
    /// resource tree; common choices are a string key or <c>typeof(TitleBar)</c>.
    /// Ignored when the window system supplies native decorations,
    /// and overridden when <see cref="CustomTitleBarStyle"/> is set.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public object? TitleBarStyleKey
    {
        get => GetValue(TitleBarStyleKeyProperty);
        set => SetValue(TitleBarStyleKeyProperty, value);
    }

    /// <summary>
    /// Gets or sets the <see cref="UI.Style"/> directly applied to the custom
    /// <see cref="TitleBar"/>. Takes precedence over <see cref="TitleBarStyleKey"/>.
    /// Ignored when the window system supplies native decorations.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public Style? CustomTitleBarStyle
    {
        get => (Style?)GetValue(CustomTitleBarStyleProperty);
        set => SetValue(CustomTitleBarStyleProperty, value);
    }

    /// <summary>
    /// Gets or sets the system backdrop type for the window.
    /// This blurs content behind the window (desktop, other applications) using Windows DWM APIs.
    /// Requires Windows 11 22H2+ for Mica and Acrylic effects.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public WindowBackdropType SystemBackdrop
    {
        get => (WindowBackdropType)(GetValue(SystemBackdropProperty) ?? WindowBackdropType.None);
        set => SetValue(SystemBackdropProperty, value);
    }

    /// <summary>
    /// Gets the native window handle.
    /// </summary>
    public nint Handle { get; private set; }

    /// <summary>
    /// The cross-platform window implementation (null on Windows, which uses
    /// the existing Win32 code path directly).
    /// </summary>
    private IPlatformWindow? _platformWindow;
    private Controls.Automation.MacOS.MacOSAccessibilityBridge? _macOSAccessibility;
    private PlatformImeContext _lastPlatformImeContext;
    private bool _hasLastPlatformImeContext;
    private UIElement? _lastMacOSImeTarget;
    private UIElement? _lastLinuxImeTarget;
    private int _linuxImeRefreshGeneration;
    private bool _pendingMacOSTitleBarDoubleClick;
    private ContextMenu? _fallbackSystemMenu;

    internal uint BeginPlatformDrag(ReadOnlySpan<NativeDragDataItem> items, uint allowedEffects) =>
        _platformWindow is NativePlatformWindow native
            ? native.BeginDrag(items, allowedEffects)
            : 0;

    internal uint BeginPlatformDrag(
        ReadOnlySpan<NativeDragDataItem> items,
        uint allowedEffects,
        Action<uint>? feedback,
        Func<uint, bool, PlatformDragContinueAction>? queryContinue) =>
        BeginPlatformDrag(items, allowedEffects, feedback, queryContinue, null);

    internal uint BeginPlatformDrag(
        ReadOnlySpan<NativeDragDataItem> items,
        uint allowedEffects,
        Action<uint>? feedback,
        Func<uint, bool, PlatformDragContinueAction>? queryContinue,
        NativeDragImage? dragImage) =>
        _platformWindow is NativePlatformWindow native
            ? native.BeginDrag(items, allowedEffects, feedback, queryContinue, dragImage)
            : 0;

    internal void SetPlatformDragEffect(ulong sessionId, uint effect)
    {
        if (_platformWindow is NativePlatformWindow native)
            native.SetDragEffect(sessionId, effect);
    }

    internal byte[]? GetPlatformDragData(ulong sessionId, string mimeType) =>
        _platformWindow is NativePlatformWindow native ? native.GetMacOSDragData(sessionId, mimeType) : null;

    internal nint GetPlatformDragSource(ulong sessionId) =>
        _platformWindow is NativePlatformWindow native ? native.GetMacOSDragSource(sessionId) : 0;

    internal void CompletePlatformDragInput() => CapturePlatformDragInputCompletion()();

    internal Action CapturePlatformDragInputCompletion()
    {
        long press = Mouse.PressEpoch, windowPress = _inputDispatcher.MousePressEpoch;
        bool completed = false;
        return () =>
        {
            if (completed) return;
            completed = true;
            Exception? error = null;
            void Notify(Action action)
            {
                try { action(); } catch (Exception failure) { error ??= failure; }
            }
            Action? cancelPointer = null;
            if (_inputDispatcher.MousePressEpoch == windowPress)
                Notify(() => cancelPointer = _inputDispatcher.PrepareNativeMouseDragCompletion(inputLifetime: () => Mouse.PressEpoch == press));
            if (Mouse.PressEpoch == press) Notify(() => CompletePlatformDragInputCore(() => Mouse.PressEpoch == press));
            if (cancelPointer is not null) Notify(cancelPointer);
            // A callback may start a successor press in another surface.
            // Retire this source's old chain without clearing that press.
            if (_inputDispatcher.MousePressEpoch == windowPress) Notify(_inputDispatcher.ClearMousePressedChain);
            if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        };
    }

    private void CompletePlatformDragInputCore(Func<bool>? current)
    {
        // AppKit consumes the terminating release/Escape while tracking a drag.
        // End the owned press/capture without synthesizing a Button.Click.
        bool ownedCapture = Mouse.Captured is not Visual capturedAtEntry ||
            ReferenceEquals(GetMacOSPhysicalWindow(capturedAtEntry), this);
        try
        {
            if (ownedCapture)
            {
                if (current == null) _inputDispatcher.HandleNativeCaptureChanged(0, Handle);
                else _inputDispatcher.HandleNativeCaptureChangedIfCurrent(0, Handle, current);
            }
        }
        finally
        {
            // LostMouseCapture handlers may throw or move capture to another
            // window. Always clear this source's press, preserving a new owner.
            try { if (current?.Invoke() != false) _inputDispatcher.ClearMousePressedChain(); }
            finally
            {
                if (current?.Invoke() != false && ownedCapture)
                    Mouse.UpdateState(Mouse.Position, UIElement.MouseDirectlyOverElement, MouseButtonStates.AllReleased);
            }
        }
    }

    /// <summary>
    /// Gets the render target for this window.
    /// </summary>
    public RenderTarget? RenderTarget { get; private set; }

    /// <summary>
    /// Gets the DPI scale factor for this window (1.0 = 96 DPI = 100%).
    /// </summary>
    public new double DpiScale => _dpiScale;

    /// <summary>
    /// Gets the safe area insets (in DIPs) for notch/cutout/status bar avoidance on mobile.
    /// </summary>
    public Thickness SafeAreaInsets => _safeAreaInsets;

    /// <summary>
    /// Gets whether the soft keyboard is currently visible.
    /// </summary>
    public bool IsSoftKeyboardVisible => _softKeyboardVisible;

    /// <summary>
    /// Gets the soft keyboard height in DIPs (0 when hidden).
    /// </summary>
    public double SoftKeyboardHeight => _softKeyboardVisible ? _softKeyboardHeight : 0;

    /// <summary>
    /// Gets the current device orientation.
    /// </summary>
    public DeviceOrientation DeviceOrientation => _deviceOrientation;

    /// <summary>Raised when safe area insets change.</summary>
    public event EventHandler? SafeAreaInsetsChanged;

    internal void UpdateSafeAreaInsets(Thickness insets)
    {
        if (_safeAreaInsets == insets) return;
        _safeAreaInsets = insets;
        SafeAreaInsetsChanged?.Invoke(this, EventArgs.Empty);
        InvalidateMeasure();
        if (Styling.CssEngine.IsActive)
            Styling.CssEvaluationScheduler.InvalidateSubtree(Styling.CssNode.Get(this));
    }

    /// <summary>Raised when soft keyboard visibility or height changes.</summary>
    public event EventHandler? SoftKeyboardVisibilityChanged;

    /// <summary>Raised when device orientation changes.</summary>
    public event EventHandler? OrientationChanged;

    /// <summary>
    /// Gets the overlay layer for hosting popup content within the window's visual tree.
    /// </summary>
    internal OverlayLayer OverlayLayer { get; private set; }

    /// <summary>
    /// Gets the adorner layer that hosts keyboard focus indicators and other decorations
    /// targeting elements in this window. Positioned above all content but below popups.
    /// </summary>
    public AdornerLayer? AdornerLayer { get; private set; }

    /// <summary>
    /// Gets or sets the TaskbarItemInfo object that provides taskbar integration features.
    /// </summary>
    public Jalium.UI.Shell.TaskbarItemInfo? TaskbarItemInfo
    {
        get => (Jalium.UI.Shell.TaskbarItemInfo?)GetValue(TaskbarItemInfoProperty);
        set => SetValue(TaskbarItemInfoProperty, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether this window appears on top of all other windows.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public bool Topmost
    {
        get => (bool)GetValue(TopmostProperty)!;
        set => SetValue(TopmostProperty, value);
    }

    /// <summary>
    /// Gets or sets a value that indicates whether a window automatically sizes itself to fit the size of its content.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Behavior)]
    public SizeToContent SizeToContent
    {
        get => (SizeToContent)GetValue(SizeToContentProperty)!;
        set => SetValue(SizeToContentProperty, value);
    }

    /// <summary>
    /// Gets or sets a value that indicates whether a window can be resized.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Behavior)]
    public ResizeMode ResizeMode
    {
        get => (ResizeMode)GetValue(ResizeModeProperty)!;
        set => SetValue(ResizeModeProperty, value);
    }

    /// <summary>
    /// Gets or sets a window's border style.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public WindowStyle WindowStyle
    {
        get => (WindowStyle)GetValue(WindowStyleProperty)!;
        set => SetValue(WindowStyleProperty, value);
    }

    /// <summary>
    /// Gets or sets the content rendered on the left side of the title bar.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public FrameworkElement? LeftWindowCommands
    {
        get => (FrameworkElement?)GetValue(LeftWindowCommandsProperty);
        set => SetValue(LeftWindowCommandsProperty, value);
    }

    /// <summary>
    /// Gets or sets the content rendered on the right side of the title bar.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public FrameworkElement? RightWindowCommands
    {
        get => (FrameworkElement?)GetValue(RightWindowCommandsProperty);
        set => SetValue(RightWindowCommandsProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the title bar icon is visible.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public bool IsShowIcon
    {
        get => (bool)GetValue(IsShowIconProperty)!;
        set => SetValue(IsShowIconProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the title text is visible.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public bool IsShowTitle
    {
        get => (bool)GetValue(IsShowTitleProperty)!;
        set => SetValue(IsShowTitleProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the custom title bar is visible.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public bool IsShowTitleBar
    {
        get => (bool)GetValue(IsShowTitleBarProperty)!;
        set => SetValue(IsShowTitleBarProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the minimize button is visible.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public bool IsShowMinimizeButton
    {
        get => (bool)GetValue(IsShowMinimizeButtonProperty)!;
        set => SetValue(IsShowMinimizeButtonProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the maximize button is visible.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public bool IsShowMaximizeButton
    {
        get => (bool)GetValue(IsShowMaximizeButtonProperty)!;
        set => SetValue(IsShowMaximizeButtonProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the close button is visible.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public bool IsShowCloseButton
    {
        get => (bool)GetValue(IsShowCloseButtonProperty)!;
        set => SetValue(IsShowCloseButtonProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the system menu (right-click menu on title bar) is enabled.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public bool HasSystemMenu
    {
        get => (bool)GetValue(HasSystemMenuProperty)!;
        set => SetValue(HasSystemMenuProperty, value);
    }

    /// <summary>
    /// Gets or sets the font size of the custom title bar text, in DIPs.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Typography)]
    public double TitleBarFontSize
    {
        get => (double)GetValue(TitleBarFontSizeProperty)!;
        set => SetValue(TitleBarFontSizeProperty, value);
    }

    public double TitleBarHeight
    {
        get => (double)GetValue(TitleBarHeightProperty)!;
        set => SetValue(TitleBarHeightProperty, value);
    }

    /// <summary>
    /// Gets or sets the icon displayed in the custom title bar.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public ImageSource? WindowIcon
    {
        get => (ImageSource?)GetValue(WindowIconProperty);
        set => SetValue(WindowIconProperty, value);
    }

    /// <summary>Gets or sets the window icon.</summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Appearance)]
    public ImageSource? Icon
    {
        get => (ImageSource?)GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    /// <summary>
    /// Gets or sets the position of the window's left edge, in DIPs, relative to the desktop.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public double Left
    {
        get => (double)GetValue(LeftProperty)!;
        set => SetValue(LeftProperty, value);
    }

    /// <summary>
    /// Gets or sets the position of the window's top edge, in DIPs, relative to the desktop.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public double Top
    {
        get => (double)GetValue(TopProperty)!;
        set => SetValue(TopProperty, value);
    }

    /// <summary>
    /// Gets or sets the position of the window when first shown.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public WindowStartupLocation WindowStartupLocation
    {
        get => (WindowStartupLocation)GetValue(WindowStartupLocationProperty)!;
        set => SetValue(WindowStartupLocationProperty, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether the window has a task bar button.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public bool ShowInTaskbar
    {
        get => (bool)GetValue(ShowInTaskbarProperty)!;
        set => SetValue(ShowInTaskbarProperty, value);
    }

    /// <summary>
    /// Gets or sets a value that indicates whether a window is activated when first shown.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    public bool ShowActivated
    {
        get => (bool)GetValue(ShowActivatedProperty)!;
        set => SetValue(ShowActivatedProperty, value);
    }

    /// <summary>
    /// Gets or sets the opacity of the window (0.0 to 1.0).
    /// Controls native window opacity on macOS, and on other platforms when
    /// <see cref="AllowsTransparency"/> is <c>true</c>.
    /// </summary>
    public override double Opacity
    {
        get => base.Opacity;
        set
        {
            base.Opacity = value;
            if (!PlatformFactory.IsMacOS)
                ApplyLayeredWindowOpacity(value);
        }
    }

    /// <summary>
    /// Gets the size and location of a window before being either minimized or maximized.
    /// </summary>
    public Rect RestoreBounds
    {
        get
        {
            if (OperatingSystem.IsMacOS())
            {
                if (Handle == nint.Zero || _platformWindow == null) return Rect.Empty;
                // Normal windows can be moved or tiled without ever maximizing.
                // Query AppKit's current normal frame or saved restore frame.
                CaptureRestoreBounds();
            }
            return _restoreBounds;
        }
    }

    /// <summary>
    /// Gets a collection of windows that are owned by this window.
    /// </summary>
    public Jalium.UI.WindowCollection OwnedWindows => _ownedWindowCollection;

    /// <summary>
    /// Gets or sets a value that indicates whether the window allows transparency.
    /// Must be set before the window is shown on Windows. On macOS it can also
    /// be changed while the window is open.
    /// </summary>
    /// <remarks>
    /// 设为 <c>true</c> 时窗口走 DirectComposition 渲染路径（<c>WS_EX_NOREDIRECTIONBITMAP</c>），
    /// 半透明 / 透明的 <see cref="UIElement.Background"/> 会被真实合成到桌面：
    /// <list type="bullet">
    /// <item><see cref="UIElement.Background"/>=半透明色 → 保留 alpha，DWM 直接合成下方桌面 / 应用</item>
    /// <item><see cref="UIElement.Background"/>=null → ClearBackground 走 <c>Clear(0,0,0,0)</c> 透明路径</item>
    /// </list>
    /// 设为 <c>false</c> 时，若 Window 因内嵌 WebView 等被动进入合成路径，框架会把半透明
    /// <see cref="UIElement.Background"/>（A&lt;255 的 SolidColorBrush 或 null）强制改成不透明，
    /// 避免 PREMULTIPLIED swap chain 与桌面合成时的"鬼影"伪影（侧边栏文字重影、桌面内容透过控件可见）。
    /// </remarks>
    public bool AllowsTransparency
    {
        get => (bool)(GetValue(AllowsTransparencyProperty) ?? false);
        set => SetValue(AllowsTransparencyProperty, value);
    }

    /// <summary>
    /// Gets or sets the window that owns this window.
    /// </summary>
    public Window? Owner
    {
        get => _owner;
        set
        {
            if (_owner == value) return;
            for (var ancestor = value; ancestor != null; ancestor = ancestor.Owner)
                if (ReferenceEquals(ancestor, this))
                    throw new ArgumentException("A window cannot own itself or one of its owners.", nameof(value));
            if (IsDesktopModalPlatform && _isModal && Handle != nint.Zero && !_nativeWindowHidden)
                throw new InvalidOperationException("The owner of a visible dialog cannot be changed.");
            _owner?.RemoveOwnedWindow(this);
            _owner = value;
            _owner?.AddOwnedWindow(this);
            if (_platformWindow != null)
                _ = _platformWindow.SetOwner(value?.Handle ?? nint.Zero);
        }
    }
    private Window? _owner;

    /// <summary>
    /// Gets or sets the dialog result value, which is the return value of the ShowDialog method.
    /// </summary>
    public bool? DialogResult
    {
        get => _dialogResult;
        set
        {
            _dialogResult = value;
            if (_isModal && value.HasValue) Close();
        }
    }
    private bool? _dialogResult;



    public override event SizeChangedEventHandler? SizeChanged;
    public event EventHandler<System.ComponentModel.CancelEventArgs>? Closing;
    public event EventHandler? Closed;
    public event EventHandler? LocationChanged;
    public event EventHandler? Activated;
    public event EventHandler? Deactivated;
    public event EventHandler? StateChanged;
    public event EventHandler? ContentRendered;
    public event EventHandler? SourceInitialized;
    public event DpiChangedEventHandler DpiChanged
    {
        add => AddHandler(DpiChangedEvent, value);
        remove => RemoveHandler(DpiChangedEvent, value);
    }
    public event EventHandler? SystemSettingsChanged;
    public event EventHandler<SessionEndingCancelEventArgs>? SessionEnding;
    public event EventHandler? Shown;
    public event EventHandler? Hiding;

    public bool IsActive => (bool)(GetValue(IsActiveProperty) ?? false);



    protected virtual void OnActivated(EventArgs e) => Activated?.Invoke(this, e);
    protected virtual void OnDeactivated(EventArgs e) => Deactivated?.Invoke(this, e);
    protected virtual void OnStateChanged(EventArgs e)
    {
        // Pause / resume the global frame timer when this window goes
        // minimized / restored — see UpdateRenderableRegistration.
        UpdateRenderableRegistration();
        StateChanged?.Invoke(this, e);
    }
    protected virtual void OnContentRendered(EventArgs e) => ContentRendered?.Invoke(this, e);
    protected virtual void OnSourceInitialized(EventArgs e) => SourceInitialized?.Invoke(this, e);
    protected virtual void OnLocationChanged(EventArgs e) => LocationChanged?.Invoke(this, e);
    protected virtual void OnClosing(System.ComponentModel.CancelEventArgs e) => Closing?.Invoke(this, e);
    protected virtual void OnClosed(EventArgs e) => Closed?.Invoke(this, e);
    protected virtual void OnDpiChanged(DpiChangedEventArgs e)
    {
        NotifyDpiChangedRecursive(e.OldDpi, e.NewDpi);
        e.RoutedEvent = DpiChangedEvent;
        RaiseEvent(e);
    }
    protected virtual void OnSizeChanged(SizeChangedEventArgs e) => SizeChanged?.Invoke(this, e);
    protected virtual void OnSystemSettingsChanged(EventArgs e) => SystemSettingsChanged?.Invoke(this, e);
    internal void RaisePlatformSystemSettingsChanged() => OnSystemSettingsChanged(EventArgs.Empty);
    protected virtual void OnSessionEnding(SessionEndingCancelEventArgs e) => SessionEnding?.Invoke(this, e);
    internal void RaisePlatformSessionEnding(SessionEndingCancelEventArgs e) => OnSessionEnding(e);
    protected virtual void OnShown(EventArgs e) => Shown?.Invoke(this, e);
    protected virtual void OnHiding(EventArgs e) => Hiding?.Invoke(this, e);
    protected virtual bool OnPreviewWindowKeyDown(Key key, ModifierKeys modifiers, bool isRepeat) => false;
    protected virtual bool OnPreviewWindowKeyUp(Key key, ModifierKeys modifiers) => false;
    protected virtual bool OnPreviewWindowMouseDown(MouseButton button, Point position, int clickCount) => false;
    protected virtual bool OnPreviewWindowMouseUp(MouseButton button, Point position)
    {
        return button == MouseButton.Right && TryShowSystemMenuAtClient(position);
    }
    protected virtual bool OnPreviewWindowMouseMove(Point position) => false;
    protected virtual bool OnPreviewWindowMouseWheel(int delta, Point position) => false;



    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == VisibilityProperty || e.Property == IsEnabledProperty)
            _platformTaskbarIntegration?.Refresh();
    }
    internal override void OnEffectiveValueSourceChanged(DependencyProperty property)
    {
        base.OnEffectiveValueSourceChanged(property);
        if (property == ScrollViewer.CssScrollBarWidthProperty ||
            property == ScrollViewer.CssScrollBarGutterProperty ||
            property == ScrollViewer.CssScrollBarColorsProperty)
            ScrollViewer.RefreshViewportScrollBarStyle(this, property);
    }
    internal override Geometry? GetLayoutClip() => null;
    public override string ToString() => $"Window: \"{Title}\" ({Width:F0}x{Height:F0})";

    protected override void OnContentChanged(object? oldContent, object? newContent)
    {
        var oldElement = ContentElement;
        base.OnContentChanged(oldContent, newContent);
        if (oldElement is Control oldOwner)
            ScrollViewer.RefreshTemplateViewportStyle(oldOwner);
        if (ContentElement is Control newOwner)
            ScrollViewer.RefreshTemplateViewportStyle(newOwner);
        if (oldElement != null && !IsElementAttachedToThisWindow(oldElement))
        {
            if (_hitMemoElement != null && WindowInputDispatcher.IsDescendantOf(_hitMemoElement, oldElement))
            {
                _hitMemoElement = null;
                _hitMemoLayoutGeneration = -1;
            }
            _inputDispatcher.HandleSubtreeDetached(oldElement);
        }
        if (newContent != null)
        {
            RequestFullRendering(EmptyRenderingDemand.Content);
        }
        else
        {
            RequestAutomaticEmptyRenderingIfEligible();
        }
        InvalidateMeasure();
        RequestFullInvalidation();
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (Template != null || HasCustomWindowTemplateLifecycle())
        {
            RequestFullRendering(EmptyRenderingDemand.CustomDrawing);
        }
        InvalidateMeasure();
    }

    /// <inheritdoc />
    protected override void OnTemplateChanged(ControlTemplate oldTemplate, ControlTemplate newTemplate)
    {
        base.OnTemplateChanged(oldTemplate, newTemplate);
        if (newTemplate != null)
            UseTemplateContentManagement();
        else
            UseDirectContentManagement();
    }

    protected override void OnIsEnabledChanged(bool oldValue, bool newValue)
    {
        if (IsDesktopModalPlatform && !_updatingDesktopModalEnabled &&
            _desktopModalEnabledStates.ContainsKey(this))
        {
            _desktopModalEnabledStates[this] = newValue;
            ApplyDesktopModalEnabled(this);
            if (IsEnabled != newValue) return;
        }
        base.OnIsEnabledChanged(oldValue, newValue);
        if (!newValue && !PlatformFactory.IsWindows) NativeDropTarget.RevokeWindow(this);
        if (IsEnabled != newValue) return;
        if (Handle == nint.Zero)
            return;

        if (_platformWindow != null)
            _ = _platformWindow.SetEnabled(newValue);
        else
            _ = EnableWindow(Handle, newValue);
    }

    protected override void OnDataContextChanged(object? oldValue, object? newValue)
    {
        base.OnDataContextChanged(oldValue, newValue);
        if (TitleBar != null)
            TitleBar.DataContext = newValue;
        if (_macOSWindowCommands != null)
            _macOSWindowCommands.DataContext = newValue;
    }

    protected override void OnResourcesChanged()
    {
        base.OnResourcesChanged();
        if (Handle != nint.Zero)
        {
            EnsureImplicitStyles();
            // Re-resolve TitleBarStyleKey against the (potentially) new resource scope
            // so theme swaps pick up updated styles even after the explicit assignment.
            ResolveAndApplyTitleBarStyle();
            InvalidateMeasure();
            RequestFullInvalidation();
        }
    }

    protected override void OnIsMouseOverChanged(bool oldValue, bool newValue)
    {
        base.OnIsMouseOverChanged(oldValue, newValue);
        if (!newValue && UsesManagedTitleBar)
            ClearTitleBarInteractionState();
    }

    protected override void OnIsKeyboardFocusWithinChanged(bool isFocusWithin)
    {
        base.OnIsKeyboardFocusWithinChanged(isFocusWithin);
        RequestFullInvalidation();
    }

    public override Visibility Visibility
    {
        get => base.Visibility;
        set
        {
            base.Visibility = value;
            // Effective property updates, including binding and style changes,
            // use the metadata callback on desktop platform windows.
            if (PlatformFactory.IsMacOS || PlatformFactory.IsLinux) return;
            if (Handle == nint.Zero)
            {
                if (value != Visibility.Visible) EndMacOSDialogOnHide();
                return;
            }
            if (_platformWindow is { } platformWindow)
            {
                if (value == Visibility.Visible)
                {
                    ApplyMacOSWindowOwner(platformWindow);
                    if (OperatingSystem.IsMacOS() &&
                        !CanContinueMacOSDisplay(platformWindow, Visibility.Visible)) return;
                    platformWindow.Show(ShowActivated);
                }
                else platformWindow.Hide();
                if (OperatingSystem.IsMacOS() && !CanContinueMacOSDisplay(platformWindow, value)) return;
            }
            else
            {
                _ = ShowWin32WindowState(value == Visibility.Visible
                    ? (ShowActivated ? SW_SHOW : SW_SHOWNA)
                    : SW_HIDE);
            }

            // Keep the global frame timer in step with the surface's
            // visibility — see UpdateRenderableRegistration.
            _nativeWindowHidden = value != Visibility.Visible;
            UpdateAppBarRegistration();
            UpdateRenderableRegistration();
            if (_nativeWindowHidden) EndMacOSDialogOnHide();
        }
    }

    private Visibility? _macOSVisibilityBeingUpdated;
    private DispatcherOperation? _pendingMacOSVisibilityShow;
    private bool _macOSDesignDefaultVisibility;

    private static void OnMacOSWindowDesignModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var window = (Window)d;
        window.CancelPendingMacOSVisibilityShow();
        if (window._managedTeardownStarted || window._managedTeardownCompleted) return;
        var source = DependencyPropertyHelper.GetValueSource(window, VisibilityProperty);
        if (e.NewValue is true)
        {
            // A designer's logical Window is part of its canvas, rather than an unshown
            // AppKit surface. Keep explicitly authored visibility and its value source.
            if (source.BaseValueSource == BaseValueSource.Default && window.Visibility == Visibility.Collapsed)
            {
                window._macOSDesignDefaultVisibility = true;
                window.SetCurrentValue(VisibilityProperty, Visibility.Visible);
            }
        }
        else
        {
            if (window._macOSDesignDefaultVisibility && source.BaseValueSource == BaseValueSource.Default)
                window.SetCurrentValue(VisibilityProperty, Visibility.Collapsed);
            window._macOSDesignDefaultVisibility = false;
            window.ApplyMacOSWindowVisibility(window.Visibility);
        }
    }

    private static object? CoerceMacOSWindowVisibility(DependencyObject d, object? value)
    {
        if (value is Visibility.Visible && d is Window window &&
            window._managedTeardownCompleted)
            throw new InvalidOperationException("A closing or closed window cannot be shown again.");
        return value;
    }

    private static void OnMacOSWindowVisibilityChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var window = (Window)d;
        unchecked { window._macOSAccessibilityPresentationGeneration++; }
        var visibility = (Visibility)e.NewValue!;
        if (window._macOSVisibilityBeingUpdated == visibility) return;
        window.ApplyMacOSWindowVisibility(visibility);
    }

    private void SetMacOSVisibilityForDisplay(Visibility visibility)
    {
        var previous = _macOSVisibilityBeingUpdated;
        _macOSVisibilityBeingUpdated = visibility;
        try { SetCurrentValue(VisibilityProperty, visibility); }
        finally { _macOSVisibilityBeingUpdated = previous; }
    }

    private void CancelPendingMacOSVisibilityShow()
    {
        var pending = _pendingMacOSVisibilityShow;
        _pendingMacOSVisibilityShow = null;
        _ = pending?.Abort();
    }

    private void ApplyMacOSWindowVisibility(Visibility visibility)
    {
        CancelPendingMacOSVisibilityShow();
        if (System.ComponentModel.DesignerProperties.GetIsInDesignMode(this)) return;
        if (visibility != Visibility.Visible) NativeDropTarget.RevokeWindow(this);
        if (base.Visibility != visibility) return;
        if (_managedTeardownStarted || _managedTeardownCompleted) return;
        if (visibility == Visibility.Visible && IsHostedApplicationStopping)
        {
            // Reject binding/style display requests through an effective update.
            // Coercing the old value during a read would suppress IsVisible change.
            SetMacOSVisibilityForDisplay(Visibility.Collapsed);
            return;
        }
        if (visibility == Visibility.Visible)
        {
            if (_isClosing) return;
            if (Handle != nint.Zero)
            {
                // An existing handle can belong to a startup hidden by
                // SourceInitialized. Resume the complete display lifecycle.
                if (!IsLoaded || _platformWindow == null) Show();
                else
                {
                    TrackDesktopModalWindow(this);
                    var shownPlatform = _platformWindow;
                    ApplyMacOSWindowOwner(shownPlatform);
                    if (!CanContinueMacOSDisplay(shownPlatform, Visibility.Visible)) return;
                    TrackDesktopModalWindow(this);
                    if (!CanContinueMacOSDisplay(shownPlatform, Visibility.Visible)) return;
                    shownPlatform.Show(ShowActivated);
                    if (!CanContinueMacOSDisplay(shownPlatform, Visibility.Visible)) return;
                    _nativeWindowHidden = false;
                    UpdateRenderableRegistration();
                    _platformTaskbarIntegration?.Refresh();
                }
                return;
            }
            var dispatcher = _dispatcher ?? Dispatcher.CurrentDispatcher;
            _pendingMacOSVisibilityShow = dispatcher.BeginInvoke(() =>
            {
                _pendingMacOSVisibilityShow = null;
                if (!_isClosing && !_managedTeardownStarted && !_managedTeardownCompleted &&
                    !System.ComponentModel.DesignerProperties.GetIsInDesignMode(this) &&
                    base.Visibility == Visibility.Visible)
                    Show();
            });
            return;
        }

        if (_platformWindow is { } platformWindow && Handle != nint.Zero)
        {
            platformWindow.Hide();
            if (!CanContinueMacOSDisplay(platformWindow, visibility)) return;
        }
        _nativeWindowHidden = true;
        UpdateRenderableRegistration();
        EndMacOSDialogOnHide();
    }

    protected override void OnVisualChildrenChanged(Visual? visualAdded, Visual? visualRemoved)
    {
        base.OnVisualChildrenChanged(visualAdded, visualRemoved);
        if (UsesAutomaticEmptySoftwareContext &&
            VisualChildrenCount > (TitleBar == null ? 2 : 3))
        {
            RequestFullRendering(EmptyRenderingDemand.CustomDrawing);
        }
        InvalidateMeasure();
    }

    protected override void OnIsKeyboardFocusedChanged(bool isFocused)
    {
        base.OnIsKeyboardFocusedChanged(isFocused);
        RequestFullInvalidation();
    }

    protected override void OnIsFocusedChanged(bool oldValue, bool newValue)
    {
        base.OnIsFocusedChanged(oldValue, newValue);
        RequestFullInvalidation();
    }

    protected override void OnLostMouseCapture()
    {
        base.OnLostMouseCapture();
        if (UsesManagedTitleBar)
            ClearTitleBarInteractionState();
    }

    protected override void OnBackdropEffectChanged(IBackdropEffect? oldValue, IBackdropEffect? newValue)
    {
        base.OnBackdropEffectChanged(oldValue, newValue);
        if (newValue != null)
        {
            RequestFullRendering(EmptyRenderingDemand.Effect);
        }
        RequestFullInvalidation();
    }

    protected override void OnEffectChanged(object? oldValue, object? newValue)
    {
        base.OnEffectChanged(oldValue, newValue);
        if (newValue != null)
        {
            RequestFullRendering(EmptyRenderingDemand.Effect);
        }
        RequestFullInvalidation();
    }


    /// <summary>
    /// Gets the application title bar, including the Linux native-decoration fallback.
    /// </summary>
    public TitleBar? TitleBar { get; private set; }

    private const uint MousePointerId = 1;
    private readonly Dictionary<uint, UIElement?> _activePointerTargets = [];
    private readonly Dictionary<uint, PointerPoint> _lastPointerPoints = [];
    private readonly Dictionary<uint, StylusDevice> _activeStylusDevices = [];
    private readonly Dictionary<uint, PointerManipulationSession> _activeManipulationSessions = [];
    private readonly RealTimeStylus _realTimeStylus;

    /// <summary>
    /// External popup windows that are currently open and owned by this window.
    /// Used for light-dismiss coordination.
    /// </summary>
    internal List<Popup> ActiveExternalPopups { get; } = [];

    /// <summary>
    /// Gets or sets the active modal content dialog hosted by this window (Popup mode only).
    /// </summary>
    private ContentDialog? _activeContentDialog;
    private ulong _modalInputRevision;
    internal ContentDialog? ActiveContentDialog
    {
        get => _activeContentDialog;
        set
        {
            if (ReferenceEquals(_activeContentDialog, value)) return;
            _activeContentDialog = value;
            unchecked { _modalInputRevision++; }
            AndroidActivityBridge.RefreshBackNavigation();
        }
    }

    /// <summary>
    /// Tracks in-place content dialogs that are currently open in this window.
    /// Multiple in-place dialogs can coexist because they each occupy their own
    /// position in the visual tree.
    /// </summary>
    internal List<ContentDialog> ActiveInPlaceDialogs { get; } = [];

    public Window()
    {
        EnsureHostedApplicationCanDisplay();
        _inputDispatcher = new WindowInputDispatcher(this);
        _ownedWindowCollection = new Jalium.UI.WindowCollection(() => _ownedWindows);
        ResourcesChanged += OnWindowThemeResourcesChanged;

        if (PlatformFactory.IsWindows || PlatformFactory.IsLinux || PlatformFactory.IsMacOS)
            DragDropPlatform.EnsureInitialized();

        if (OperatingSystem.IsMacOS())
        {
            FocusManager.SetIsFocusScope(this, true);
            KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        }

        // Create adorner layer first so it sits below the popup layer in the visual order.
        // Adorners (including focus visuals) paint above content but must remain below
        // popups like dropdowns and ContextMenus.
        AdornerLayer = new AdornerLayer();
        AddVisualChild(AdornerLayer);

        // Create overlay layer for popup hosting (must be created before title bar)
        OverlayLayer = new OverlayLayer
        {
            RenderingDemanded = () =>
                RequestFullRendering(EmptyRenderingDemand.DeveloperOverlay),
        };
        AddVisualChild(OverlayLayer);

        // Ensure keyboard focus visuals materialize as adorners whenever focus moves.
        FocusVisualManager.EnsureInitialized();

        _realTimeStylus = new RealTimeStylus(this);
        AddHandler(GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnWindowKeyboardFocusChanged), handledEventsToo: true);
        AddHandler(LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnWindowKeyboardFocusChanged), handledEventsToo: true);

        CreateTitleBar();

        EnsureImageContentInvalidationHook();
        EnsureOrphanedFocusImeHook();
        if (OperatingSystem.IsMacOS()) UpdateIsVisibleFromTree();
        Application.Current?.TrackHostedWindow(this);
    }

    /// <summary>
    /// Set once the process-wide image-content repaint hook has been installed.
    /// </summary>
    private static int s_imageContentHookInstalled;

    /// <summary>
    /// Set once the process-wide orphaned-focus IME hook has been installed.
    /// </summary>
    private static int s_orphanedFocusImeHookInstalled;

    /// <summary>
    /// The routed Got/LostKeyboardFocus handlers keep each window's IME association in step
    /// with focus changes that route through that window. Focus dropped from an element that has
    /// already left its window — the deferred revalidation after a page swap or template rebuild —
    /// routes through nothing, so without this a text control's IME context would stay attached
    /// to the window while nothing can receive the composition. Process-wide and never
    /// unsubscribed for the same reason as the image hook: it holds no window reference and
    /// re-snapshots the live window set on every call.
    /// </summary>
    private static void EnsureOrphanedFocusImeHook()
    {
        if (Interlocked.CompareExchange(ref s_orphanedFocusImeHookInstalled, 1, 0) != 0)
        {
            return;
        }

        UIElement.IsKeyboardFocusedChangedStatic += OnAnyKeyboardFocusedChanged;
    }

    private static void OnAnyKeyboardFocusedChanged(UIElement element, bool isFocused)
    {
        // The provider assigns the new focused element before raising the old one's
        // transition, so this only fires when focus was cleared outright — the one case the
        // routed handlers cannot cover when the old element sits outside every window.
        if (isFocused || Keyboard.FocusedElement is not null)
            return;

        var windows = SnapshotOpenWindows();
        for (var i = 0; i < windows.Length; i++)
        {
            windows[i].UpdateInputMethodAssociation();
        }
    }

    /// <summary>
    /// Installs the one process-wide handler that turns "a batch of images finished decoding" into
    /// a repaint of every open window.
    /// </summary>
    /// <remarks>
    /// <para>This is the leg that makes a bitmap consumer with no element-level hook — an
    /// <c>ImageBrush</c> on a Border background, an <c>ImageDrawing</c> inside a
    /// <c>DrawingImage</c>, a <c>Shape.Fill</c> — repaint when its deferred source finally
    /// publishes pixels. Only <c>Image</c> subscribes to a source's load event, so before this
    /// existed every other consumer decoded successfully and then sat there blank waiting for an
    /// invalidation nobody was going to raise.</para>
    /// <para>Installed once per process rather than per window, and deliberately never
    /// unsubscribed: it holds no window reference (it re-snapshots the live window set on every
    /// call), so windows opened after the first one are covered and closed ones simply drop out of
    /// the snapshot. Registering per instance would either leak closed windows or need teardown
    /// ordering that <c>Window.Close</c> does not guarantee.</para>
    /// <para><c>ImageSource.ContentChangedBatchCompleted</c> is raised once per notifier drain,
    /// not once per image, so a page of thirty images that all land in the same dispatcher turn
    /// costs one full invalidation, not thirty.</para>
    /// </remarks>
    private static void EnsureImageContentInvalidationHook()
    {
        if (Interlocked.CompareExchange(ref s_imageContentHookInstalled, 1, 0) != 0)
        {
            return;
        }

        Jalium.UI.Media.ImageSource.ContentChangedBatchCompleted +=
            OnImageContentChangedBatchCompleted;
    }

    private static void OnImageContentChangedBatchCompleted()
    {
        var windows = SnapshotOpenWindows();
        for (var i = 0; i < windows.Length; i++)
        {
            var window = windows[i];

            // Both calls are required and they are not redundant: RequestFullInvalidation records
            // that the next frame must redraw every pixel, and InvalidateWindow is what actually
            // asks the composition loop for that frame. Marking without waking leaves the newly
            // decoded image unpainted until some unrelated event happens to schedule a render.
            window.RequestFullInvalidation();
            window.InvalidateWindow();
        }
    }

    /// <summary>
    /// Recursively applies implicit styles to this window and all descendant elements
    /// that don't yet have a style applied. This ensures elements created before the
    /// theme was loaded (e.g., TitleBar) get properly styled before the window is shown.
    /// </summary>
    private void EnsureImplicitStyles()
    {
        ApplyImplicitStylesRecursive(this);

        static void ApplyImplicitStylesRecursive(Visual visual)
        {
            if (visual is FrameworkElement fe)
            {
                fe.ApplyImplicitStyleIfNeeded();
            }

            for (int i = 0; i < visual.InternalVisualChildrenCount; i++)
            {
                var child = visual.InternalGetVisualChild(i);
                if (child != null)
                    ApplyImplicitStylesRecursive(child);
            }
        }
    }

    private void CreateTitleBar()
    {
        if (!UsesManagedTitleBar || TitleBar != null)
        {
            return;
        }

        TitleBar = new TitleBar();
        ResolveAndApplyTitleBarStyle();
        ApplyTitleBarPresentation();

        TitleBar.MinimizeClicked += OnTitleBarMinimizeClicked;
        TitleBar.MaximizeRestoreClicked += OnTitleBarMaximizeRestoreClicked;
        TitleBar.CloseClicked += OnTitleBarCloseClicked;

        AddVisualChild(TitleBar);
    }

    private void RemoveTitleBar()
    {
        var titleBar = TitleBar;
        if (titleBar == null)
        {
            return;
        }

        titleBar.MinimizeClicked -= OnTitleBarMinimizeClicked;
        titleBar.MaximizeRestoreClicked -= OnTitleBarMaximizeRestoreClicked;
        titleBar.CloseClicked -= OnTitleBarCloseClicked;

        // Visual.RemoveVisualChild synchronizes DependencyObject's historical public
        // VisualChildrenCount compatibility field from this Window's virtual count.
        // Clear the state first so that synchronization no longer counts the title bar
        // that is being removed; otherwise callers see one phantom child afterwards.
        titleBar.LeftWindowCommands = null;
        titleBar.RightWindowCommands = null;
        TitleBar = null;
        RemoveVisualChild(titleBar);
    }

    private void ApplyTitleBarPresentation()
    {
        if (OperatingSystem.IsMacOS())
        {
            _platformWindow?.SetExtendedTitleBar(UsesExtendedMacOSTitleBar);
            // The toolbar's bottom divider is outside the controls' content box.
            _platformWindow?.SetTitleBarContentHeight(Math.Max(1, GetEffectiveTitleBarHeightDip() - 1));
        }
        UpdateMacOSWindowCommands();
        if (TitleBar == null)
        {
            return;
        }

        // Object initializers can still select native chrome or hide the icon
        // after Window's constructor. Only load custom-chrome pixels once a
        // native window exists and those pixels can actually be displayed.
        if (Handle != nint.Zero && IsShowTitleBar && IsShowIcon)
        {
            using (StartupDiagnostics.Begin("Window.AutoIconInitialize", blocksUiThread: true))
            {
                EnsureAutoWindowIcon();
            }
        }

        TitleBar.Height = GetEffectiveTitleBarHeightDip();
        TitleBar.FontSize = TitleBarFontSize;
        TitleBar.Title = Title;
        TitleBar.IsMaximized = WindowState == WindowState.Maximized;
        // Derive the caption buttons from ResizeMode as well (WPF parity):
        // NoResize hides both minimize and maximize; CanMinimize hides maximize
        // (WPF grays it — this framework's TitleBar has no disabled state, so it is
        // collapsed instead). CanResize/CanResizeWithGrip show both.
        TitleBar.ShowMinimizeButton = IsShowMinimizeButton && ResizeMode != ResizeMode.NoResize &&
            IsLinuxCapabilityAvailable(PlatformWindowCapabilities.Minimize);
        TitleBar.ShowMaximizeButton = IsShowMaximizeButton && CanUserResize &&
            (WindowState == WindowState.Maximized || IsLinuxCapabilityAvailable(PlatformWindowCapabilities.Maximize));
        TitleBar.ShowCloseButton = IsShowCloseButton && IsLinuxCapabilityAvailable(PlatformWindowCapabilities.Close);
        TitleBar.LeftWindowCommands = LeftWindowCommands;
        TitleBar.RightWindowCommands = RightWindowCommands;
        TitleBar.IsShowIcon = IsShowIcon;
        TitleBar.IsShowTitle = IsShowTitle;
        TitleBar.WindowIcon = WindowIcon;
        bool showTitleBar = IsShowTitleBar && WindowState != WindowState.FullScreen;
        TitleBar.Visibility = showTitleBar ? Visibility.Visible : Visibility.Collapsed;

        if (!showTitleBar)
        {
            ClearTitleBarInteractionState();
        }
    }

    private void ClearTitleBarInteractionState()
    {
        _nonClientMouseLeaveWindow = nint.Zero;
        UpdateNativeCaptionForSnapHover(false);
        _inputDispatcher.ClearTitleBarInteractionState();
    }

    private void EnsureAutoWindowIcon()
    {
        if (WindowIcon != null || _attemptedAutoWindowIcon)
        {
            return;
        }

        _attemptedAutoWindowIcon = true;
        var dispatcher = Dispatcher;
        var extractionTask = s_defaultWindowIconPixels.Value;
        _ = QueueAutoWindowIconApplyAsync(
            extractionTask,
            dispatcher,
            new WeakReference<Window>(this));
    }

    // The executable's icon is identical for every window. Share the extraction
    // and immutable source pixels; each WindowIcon still owns its BitmapImage so
    // replacing or disposing it cannot affect another window.
    private static readonly Lazy<Task<Controls.Helpers.ProcessIconPixels?>> s_defaultWindowIconPixels =
        new(CreateDefaultWindowIconPixelsTask);

    private static Task<Controls.Helpers.ProcessIconPixels?> CreateDefaultWindowIconPixelsTask()
    {
        // There is no file extraction work to offload for an executable without
        // an icon group. Keep application of the bitmap queued on the dispatcher
        // below, but avoid starting the thread pool solely to fetch the stock icon.
        using (StartupDiagnostics.Begin("Window.AutoIconFastProbe", blocksUiThread: true))
        {
            if (Controls.Helpers.IconHelper.TryGetDefaultProcessIconPixelsSynchronously(out var pixels))
                return Task.FromResult(pixels);
        }

        return Task.Run(static () =>
        {
            using var extraction = StartupDiagnostics.Begin(
                "Window.AutoIconExtract",
                blocksUiThread: false);
            return TryExtractDefaultWindowIconPixels();
        });
    }

    private static async Task QueueAutoWindowIconApplyAsync(
        Task<Controls.Helpers.ProcessIconPixels?> extractionTask,
        Dispatcher dispatcher,
        WeakReference<Window> windowReference)
    {
        Controls.Helpers.ProcessIconPixels? iconPixels;
        try
        {
            iconPixels = await extractionTask.ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        if (iconPixels == null || iconPixels.Value.Pixels.Length == 0)
            return;

        try
        {
            _ = dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                () =>
                {
                    if (windowReference.TryGetTarget(out var window))
                        window.ApplyAutoWindowIcon(iconPixels.Value);
                });
        }
        catch
        {
            // The dispatcher may already be shutting down. The icon is non-critical.
        }
    }

    private void ApplyAutoWindowIcon(Controls.Helpers.ProcessIconPixels iconPixels)
    {
        if (WindowIcon != null || _managedTeardownStarted || _isClosing)
            return;

        using var apply = StartupDiagnostics.Begin(
            "Window.AutoIconDecodeAndApply",
            blocksUiThread: true);
        try
        {
            var icon = BitmapImage.FromPixels(
                iconPixels.Pixels,
                iconPixels.Width,
                iconPixels.Height,
                iconPixels.Stride);
            if (WindowIcon == null)
                SetValue(WindowIconProperty, icon);
        }
        catch
        {
            // Default icon discovery is best-effort and must not affect the window.
        }
    }

    private static Controls.Helpers.ProcessIconPixels? TryExtractDefaultWindowIconPixels()
    {
        try
        {
            var processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath) || !System.IO.File.Exists(processPath))
                return null;

            return Controls.Helpers.IconHelper.ExtractProcessIconPixels(processPath);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// True when <see cref="ResizeMode"/> permits the user to resize the window
    /// (and therefore to maximize it) — i.e. <see cref="ResizeMode.CanResize"/> or
    /// <see cref="ResizeMode.CanResizeWithGrip"/>. Mirrors WPF, where NoResize and
    /// CanMinimize forbid both edge resize and maximize.
    /// </summary>
    private bool CanUserResize =>
        ResizeMode == ResizeMode.CanResize || ResizeMode == ResizeMode.CanResizeWithGrip;

    private void OnTitleBarMinimizeClicked(object? sender, EventArgs e)
    {
        if (Handle != nint.Zero)
        {
            WindowState = WindowState.Minimized;
        }
    }

    private void OnTitleBarMaximizeRestoreClicked(object? sender, EventArgs e)
    {
        if (Handle == nint.Zero)
        {
            return;
        }

        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
        }
        else
        {
            // ResizeMode governs the user-facing maximize affordance (WPF parity):
            // a NoResize / CanMinimize window cannot be maximized from the title bar
            // (button click or caption double-click). Programmatic WindowState changes
            // are unaffected — this only gates the interactive path.
            if (!CanUserResize || !IsLinuxCapabilityAvailable(PlatformWindowCapabilities.Maximize))
            {
                return;
            }
            WindowState = WindowState.Maximized;
        }
    }

    private void OnTitleBarCloseClicked(object? sender, EventArgs e)
    {
        Close();
    }

    /// <summary>
    /// Shows the system menu (right-click menu) at the specified screen coordinates.
    /// </summary>
    private void ShowWin32SystemMenu(int screenX, int screenY)
    {
        if (!HasSystemMenu || Handle == nint.Zero)
            return;

        nint hMenu = GetSystemMenu(Handle, false);
        if (hMenu == nint.Zero)
            return;

        // Update menu item states to match current window state
        bool isMaximized = WindowState == WindowState.Maximized;
        bool isMinimized = WindowState == WindowState.Minimized;
        bool canResize = ResizeMode == ResizeMode.CanResize || ResizeMode == ResizeMode.CanResizeWithGrip;
        bool canMinimize = ResizeMode != ResizeMode.NoResize;

        EnableMenuItem(hMenu, SC_RESTORE, MF_BYCOMMAND | (isMaximized || isMinimized ? MF_ENABLED : MF_GRAYED));
        EnableMenuItem(hMenu, SC_MOVE, MF_BYCOMMAND | (isMaximized ? MF_GRAYED : MF_ENABLED));
        EnableMenuItem(hMenu, SC_SIZE, MF_BYCOMMAND | (isMaximized || !canResize ? MF_GRAYED : MF_ENABLED));
        EnableMenuItem(hMenu, SC_MINIMIZE, MF_BYCOMMAND | (canMinimize ? MF_ENABLED : MF_GRAYED));
        EnableMenuItem(hMenu, SC_MAXIMIZE, MF_BYCOMMAND | (!isMaximized && canResize ? MF_ENABLED : MF_GRAYED));

        // Set the default menu item (double-click action)
        SetMenuDefaultItem(hMenu, isMaximized ? SC_RESTORE : SC_MAXIMIZE, 0);

        int cmd = TrackPopupMenu(hMenu, TPM_RETURNCMD | TPM_LEFTBUTTON, screenX, screenY, 0, Handle, nint.Zero);
        if (cmd != 0)
        {
            PostMessage(Handle, WM_SYSCOMMAND, (nint)cmd, nint.Zero);
        }
    }

    private int HandleNcHitTest(nint lParam)
    {
        // Get cursor position in screen coordinates (physical pixels)
        int screenX = (short)(lParam.ToInt64() & 0xFFFF);
        int screenY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);

        // Check if window is maximized
        bool isMaximized = IsZoomed(Handle);

        // Convert screen coordinates to client-area coordinates (physical pixels).
        POINT pt = new() { X = screenX, Y = screenY };
        _ = ScreenToClient(Handle, ref pt);

        // Convert to DIPs for comparison with layout values.
        double x = pt.X / _dpiScale;
        double y = pt.Y / _dpiScale;

        return ComputeNcHitTestFromClientDip(x, y, isMaximized);
    }

    // Extracted for deterministic tests without a live HWND.
    internal int ComputeNcHitTestFromClientDip(double x, double y, bool isMaximized)
    {
        double windowWidth = Width;
        double windowHeight = Height;

        var titleBarHeight = GetCurrentTitleBarHeightDip();
        bool canResize = !isMaximized &&
            (ResizeMode == ResizeMode.CanResize || ResizeMode == ResizeMode.CanResizeWithGrip);
        const int resizeBorder = 6;

        bool isLeft = false;
        bool isRight = false;
        bool isTop = false;
        bool isBottom = false;

        if (canResize)
        {
            // Custom chrome covers all four edges. Keep its resize strips inside
            // the client rect; native chrome still sizes from outside that rect.
            bool clientOwnsAllResizeEdges = WindowStyle == WindowStyle.None ||
                TitleBarStyle == WindowTitleBarStyle.Custom;
            bool clientOwnsTopResizeEdge =
                clientOwnsAllResizeEdges || UsesManagedTitleBar;

            isLeft = clientOwnsAllResizeEdges
                ? x >= 0 && x < resizeBorder
                : x < 0 && x >= -resizeBorder;
            isRight = clientOwnsAllResizeEdges
                ? x >= windowWidth - resizeBorder && x < windowWidth
                : x >= windowWidth && x < windowWidth + resizeBorder;
            isTop = clientOwnsTopResizeEdge
                ? y >= -resizeBorder && y < resizeBorder
                : y < 0 && y >= -resizeBorder;
            isBottom = clientOwnsAllResizeEdges
                ? y >= windowHeight - resizeBorder && y < windowHeight
                : y >= windowHeight && y < windowHeight + resizeBorder;

            if (isTop && isLeft)
            {
                return HTTOPLEFT;
            }

            if (isTop && isRight)
            {
                return HTTOPRIGHT;
            }

            if (isBottom && isLeft)
            {
                return HTBOTTOMLEFT;
            }

            if (isBottom && isRight)
            {
                return HTBOTTOMRIGHT;
            }

            if (isLeft)
            {
                return HTLEFT;
            }

            if (isRight)
            {
                return HTRIGHT;
            }

            if (isTop)
            {
                return HTTOP;
            }

            if (isBottom)
            {
                return HTBOTTOM;
            }
        }

        if (!IsTitleBarVisible())
        {
            return IsExtendedMacOSTitleBarCaption(new Point(x, y)) ? HTCAPTION : HTCLIENT;
        }

        var button = GetTitleBarButtonAtPoint(new Point(x, y), windowWidth);
        if (button != null)
        {
            return button.Kind switch
            {
                TitleBarButtonKind.Minimize => HTMINBUTTON,
                TitleBarButtonKind.Maximize or TitleBarButtonKind.Restore => HTMAXBUTTON,
                TitleBarButtonKind.Close => HTCLOSE,
                _ => HTCLIENT
            };
        }

        if (IsTitleBarWindowCommandsHit(new Point(x, y)))
        {
            return HTCLIENT;
        }

        if (y < titleBarHeight)
        {
            return HTCAPTION;
        }

        return HTCLIENT;
    }

    private static bool IsResizeHitTestResult(int hit)
    {
        return hit is HTLEFT or HTRIGHT or HTTOP or HTTOPLEFT or HTTOPRIGHT
            or HTBOTTOM or HTBOTTOMLEFT or HTBOTTOMRIGHT;
    }

    private bool IsTitleBarVisible()
    {
        return UsesManagedTitleBar &&
               IsShowTitleBar &&
               TitleBar != null &&
               TitleBar.Visibility == Visibility.Visible;
    }

    private double GetEffectiveTitleBarHeightDip()
    {
        double height = TitleBarHeight;
        if (double.IsNaN(height) || double.IsInfinity(height) || height <= 0)
        {
            return DefaultTitleBarHeightDip;
        }

        return height;
    }

    private double GetCurrentTitleBarHeightDip()
    {
        if (!IsTitleBarVisible())
        {
            return 0;
        }

        if (TitleBar == null)
        {
            return GetEffectiveTitleBarHeightDip();
        }

        return GetElementHeightDip(TitleBar, GetEffectiveTitleBarHeightDip());
    }

    private bool IsTitleBarWindowCommandsHit(Point point)
    {
        if (!IsTitleBarVisible() || TitleBar == null)
        {
            return false;
        }

        var titleBarBounds = TitleBar.VisualBounds;
        var localPoint = new Point(point.X - titleBarBounds.X, point.Y - titleBarBounds.Y);
        return TitleBar.IsPointInWindowCommands(localPoint);
    }

    private TitleBarButton? GetTitleBarButtonAtPoint(Point point, double windowWidth = 0)
    {
        if (!IsTitleBarVisible() || TitleBar == null)
        {
            return null;
        }

        var closeButton = GetTitleBarButtonByKind(TitleBarButtonKind.Close);
        if (IsTitleBarButtonHit(point, closeButton, windowWidth))
        {
            return closeButton;
        }

        var maximizeButton = GetTitleBarButtonByKind(TitleBar.IsMaximized ? TitleBarButtonKind.Restore : TitleBarButtonKind.Maximize);
        if (IsTitleBarButtonHit(point, maximizeButton, windowWidth))
        {
            return maximizeButton;
        }

        var minimizeButton = GetTitleBarButtonByKind(TitleBarButtonKind.Minimize);
        if (IsTitleBarButtonHit(point, minimizeButton, windowWidth))
        {
            return minimizeButton;
        }

        return null;
    }

    private bool IsTitleBarButtonHit(Point point, TitleBarButton? button, double windowWidth)
    {
        if (!TryGetTitleBarButtonClientBoundsDip(button, out var bounds, windowWidth))
        {
            return false;
        }

        return point.X >= bounds.left && point.X < bounds.right &&
               point.Y >= bounds.top && point.Y < bounds.bottom;
    }

    private static double GetTitleBarButtonHitWidth(TitleBarButton button)
    {
        double width = 0;

        if (button.ActualWidth > 0)
        {
            width = Math.Max(width, button.ActualWidth);
        }

        if (button.DesiredSize.Width > 0)
        {
            width = Math.Max(width, button.DesiredSize.Width);
        }

        if (!double.IsNaN(button.Width) && button.Width > 0)
        {
            width = Math.Max(width, button.Width);
        }

        return width > 0 ? width : 46.0;
    }

    private static double GetTitleBarButtonHitHeight(TitleBarButton button)
    {
        double height = 0;

        if (button.ActualHeight > 0)
        {
            height = Math.Max(height, button.ActualHeight);
        }

        if (button.DesiredSize.Height > 0)
        {
            height = Math.Max(height, button.DesiredSize.Height);
        }

        if (!double.IsNaN(button.Height) && button.Height > 0)
        {
            height = Math.Max(height, button.Height);
        }

        return height > 0 ? height : DefaultTitleBarHeightDip;
    }

    private TitleBarButton? GetTitleBarButtonByKind(TitleBarButtonKind kind)
    {
        return TitleBar?.GetButtonByKind(kind);
    }

    private TitleBarButton? GetTitleBarButtonByNcHit(int hitTest)
    {
        return hitTest switch
        {
            HTMINBUTTON => GetTitleBarButtonByKind(TitleBarButtonKind.Minimize),
            HTMAXBUTTON => GetTitleBarButtonByKind(TitleBar?.IsMaximized == true ? TitleBarButtonKind.Restore : TitleBarButtonKind.Maximize),
            HTCLOSE => GetTitleBarButtonByKind(TitleBarButtonKind.Close),
            _ => null
        };
    }

    private static bool IsNcHitMatchingButtonKind(int hitTest, TitleBarButtonKind kind)
    {
        return (hitTest == HTMINBUTTON && kind == TitleBarButtonKind.Minimize) ||
               (hitTest == HTMAXBUTTON && (kind == TitleBarButtonKind.Maximize || kind == TitleBarButtonKind.Restore)) ||
               (hitTest == HTCLOSE && kind == TitleBarButtonKind.Close);
    }

    private static bool IsCaptionButtonNcHit(int hitTest)
    {
        return hitTest == HTMINBUTTON || hitTest == HTMAXBUTTON || hitTest == HTCLOSE;
    }

    private nint _nonClientMouseLeaveWindow;

    private void OnNcMouseMove(nint wParam, nint lParam)
    {
        _ = wParam;

        // While a light-dismiss popup is open the caption buttons must not light up
        // either — the popup owns the pointer until it is dismissed.
        if (!IsTitleBarVisible() || HasOpenLightDismissPopup())
        {
            UpdateNativeCaptionForSnapHover(false);
            _inputDispatcher.UpdateTitleBarButtonHover(null);
            return;
        }

        int x = (short)(lParam.ToInt64() & 0xFFFF);
        int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        POINT pt = new() { X = x, Y = y };
        _ = ScreenToClient(Handle, ref pt);

        var button = GetTitleBarButtonAtPoint(new Point(pt.X / _dpiScale, pt.Y / _dpiScale));
        UpdateNativeCaptionForSnapHover(button?.Kind is TitleBarButtonKind.Maximize or TitleBarButtonKind.Restore);
        _inputDispatcher.UpdateTitleBarButtonHover(button);

        // Only request TME_LEAVE so the button hover state can be cleared when
        // the cursor exits the NC area. Do NOT request TME_HOVER here — that
        // would continually reset the DefWindowProc-owned hover timer that
        // Windows 11 uses to arm the Snap Layouts flyout. DefWindowProc will
        // register its own hover tracking via the standard message flow.
        if (_nonClientMouseLeaveWindow == Handle && Handle != nint.Zero)
            return;

        TRACKMOUSEEVENT tme = new()
        {
            cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
            dwFlags = TME_LEAVE | TME_NONCLIENT,
            hwndTrack = Handle,
            dwHoverTime = HOVER_DEFAULT
        };
        if (TrackMouseEvent(ref tme))
            _nonClientMouseLeaveWindow = Handle;
    }

    private void OnNcMouseLeave()
    {
        _nonClientMouseLeaveWindow = nint.Zero;
        UpdateNativeCaptionForSnapHover(false);
        _inputDispatcher.UpdateTitleBarButtonHover(null);
    }

    private bool TryInjectSnapProxyNcMouseMessage(uint msg, nint lParam)
    {
        _ = msg;
        _ = lParam;
        // Disabled: synthetic NC proxy routing proved unstable
        // (button click regressions and resize jitter) and did not reliably
        // improve Snap flyout behavior across custom caption geometries.
        return false;
    }

    private bool TryBuildMaxButtonProxyLParam(
        nint lParam,
        out nint proxyLParam,
        out (int x, int y) realScreenPoint,
        out (int x, int y) proxyScreenPoint)
    {
        proxyLParam = nint.Zero;
        realScreenPoint = default;
        proxyScreenPoint = default;

        if (!ShouldUseWin11SnapNcRouting() || Handle == nint.Zero)
        {
            return false;
        }

        realScreenPoint = UnpackScreenPointFromLParam(lParam);
        if (!TryGetCustomMaxButtonScreenBounds(out var customMaxRect) ||
            !ContainsPoint(customMaxRect, realScreenPoint))
        {
            return false;
        }

        if (!TryGetDwmMaxButtonBounds(out var dwmMaxRect) ||
            !TryBuildMaxButtonProxyScreenPoint(realScreenPoint, customMaxRect, dwmMaxRect, out proxyScreenPoint))
        {
            return false;
        }

        proxyLParam = PackScreenPointToLParam(proxyScreenPoint);
        return true;
    }

    private bool TryGetDwmMaxButtonBounds(out (int left, int top, int right, int bottom) dwmMaxRect)
    {
        dwmMaxRect = default;
        if (!TryGetDwmCaptionButtonBounds(Handle, out var captionBounds))
        {
            return false;
        }

        bool showMinimize = TitleBar?.ShowMinimizeButton ?? true;
        bool showMaximize = TitleBar?.ShowMaximizeButton ?? true;
        bool showClose = TitleBar?.ShowCloseButton ?? true;
        return TryGetDwmMaxButtonBounds(captionBounds, showMinimize, showMaximize, showClose, out dwmMaxRect);
    }

    private bool TryGetCustomMaxButtonScreenBounds(out (int left, int top, int right, int bottom) customMaxRect)
    {
        customMaxRect = default;
        if (Handle == nint.Zero || TitleBarStyle != WindowTitleBarStyle.Custom || TitleBar == null)
        {
            return false;
        }

        var maxButton = GetTitleBarButtonByKind(TitleBar.IsMaximized ? TitleBarButtonKind.Restore : TitleBarButtonKind.Maximize);
        if (!TryGetTitleBarButtonClientBoundsDip(maxButton, out var customMaxClientRectDip))
        {
            return false;
        }

        POINT clientOrigin = new() { X = 0, Y = 0 };
        if (!ClientToScreen(Handle, ref clientOrigin))
        {
            return false;
        }

        return TryGetCustomMaxButtonScreenBounds(customMaxClientRectDip, _dpiScale, (clientOrigin.X, clientOrigin.Y), out customMaxRect);
    }

    private bool TryGetTitleBarButtonClientBoundsDip(
        TitleBarButton? button,
        out (double left, double top, double right, double bottom) clientRect,
        double windowWidth = 0)
    {
        clientRect = default;
        if (TitleBar == null || button == null || button.Visibility != Visibility.Visible)
        {
            return false;
        }

        var titleBarBounds = TitleBar.VisualBounds;
        var buttonBounds = button.VisualBounds;
        double left;
        double top;
        double width;
        double height;

        if (buttonBounds.Width > 0 && buttonBounds.Height > 0)
        {
            width = Math.Max(buttonBounds.Width, GetTitleBarButtonHitWidth(button));
            height = Math.Max(buttonBounds.Height, GetTitleBarButtonHitHeight(button));
            if (TitleBar.IsAncestorOf(button))
            {
                // Template parts may sit inside padded or offset containers. Their
                // VisualBounds are parent-relative, not title-bar-relative.
                var bounds = Rect.Transform(new Rect(0, 0, width, height), button.GetRenderMatrixTo(this));
                clientRect = (bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                return bounds.Width > 0 && bounds.Height > 0;
            }

            left = titleBarBounds.X + buttonBounds.X;
            top = titleBarBounds.Y + buttonBounds.Y;
        }
        else
        {
            // Only unarranged buttons use a width fallback. An arranged button
            // must not leave a second, invisible hit region at its old position.
            double titleBarWidth = windowWidth > 0 ? windowWidth :
                (TitleBar.ActualWidth > 0 ? TitleBar.ActualWidth :
                    (TitleBar.DesiredSize.Width > 0 ? TitleBar.DesiredSize.Width : Width));
            if (titleBarWidth <= 0)
            {
                return false;
            }

            double buttonX = titleBarBounds.X + titleBarWidth;
            if (button.Kind != TitleBarButtonKind.Close && TitleBar.ShowCloseButton)
            {
                var closeButton = GetTitleBarButtonByKind(TitleBarButtonKind.Close);
                if (closeButton != null && closeButton.Visibility == Visibility.Visible)
                {
                    buttonX -= GetTitleBarButtonHitWidth(closeButton);
                }
            }

            if (button.Kind == TitleBarButtonKind.Minimize && TitleBar.ShowMaximizeButton)
            {
                var maximizeButton = GetTitleBarButtonByKind(TitleBarButtonKind.Maximize);
                if (maximizeButton != null && maximizeButton.Visibility == Visibility.Visible)
                {
                    buttonX -= GetTitleBarButtonHitWidth(maximizeButton);
                }
            }

            width = GetTitleBarButtonHitWidth(button);
            height = GetTitleBarButtonHitHeight(button);
            buttonX -= width;
            left = buttonX;
            top = titleBarBounds.Y;
        }

        if (width <= 0 || height <= 0)
        {
            return false;
        }

        clientRect = (left, top, left + width, top + height);
        return true;
    }

    private static (int x, int y) UnpackScreenPointFromLParam(nint lParam)
    {
        int x = (short)(lParam.ToInt64() & 0xFFFF);
        int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        return (x, y);
    }

    private static nint PackScreenPointToLParam((int x, int y) point)
    {
        ushort x = unchecked((ushort)(short)point.x);
        ushort y = unchecked((ushort)(short)point.y);
        int packed = x | (y << 16);
        return new nint(packed);
    }

    private static bool ContainsPoint((int left, int top, int right, int bottom) rect, (int x, int y) point)
    {
        return point.x >= rect.left && point.x < rect.right && point.y >= rect.top && point.y < rect.bottom;
    }

    private bool OnNcLButtonDown(nint wParam, nint lParam)
    {
        if (!IsTitleBarVisible())
        {
            return false;
        }

        // Use actual pointer position instead of relying on wParam hit-test.
        // During/after resize, NC hit-test values can drift while the button
        // geometry is still correct, which leads to hover working but clicks ignored.
        int x = (short)(lParam.ToInt64() & 0xFFFF);
        int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        POINT pt = new() { X = x, Y = y };
        _ = ScreenToClient(Handle, ref pt);

        int hitTest = (int)wParam.ToInt64();
        var button = GetTitleBarButtonAtPoint(new Point(pt.X / _dpiScale, pt.Y / _dpiScale)) ??
                     GetTitleBarButtonByNcHit(hitTest);
        if (button == null)
        {
            // Not on a custom caption button: let Windows handle caption drag/resize.
            return false;
        }

        _inputDispatcher.PressedTitleBarButtonField = button;
        button.SetIsPressed(true);
        return true;
    }

    private bool OnNcLButtonUp(nint wParam, nint lParam)
    {
        if (!IsTitleBarVisible())
            return false;

        int x = (short)(lParam.ToInt64() & 0xFFFF);
        int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        POINT pt = new() { X = x, Y = y };
        _ = ScreenToClient(Handle, ref pt);

        int hitTest = (int)wParam.ToInt64();
        var button = GetTitleBarButtonAtPoint(new Point(pt.X / _dpiScale, pt.Y / _dpiScale)) ??
                     GetTitleBarButtonByNcHit(hitTest);

        var pressedButton = _inputDispatcher.PressedTitleBarButtonField;
        if (pressedButton != null)
        {
            pressedButton.SetIsPressed(false);

            bool isReleaseOnPressedButton = button == pressedButton ||
                                            (button == null && IsNcHitMatchingButtonKind(hitTest, pressedButton.Kind));
            if (isReleaseOnPressedButton)
            {
                switch (pressedButton.Kind)
                {
                    case TitleBarButtonKind.Minimize:
                        TitleBar?.RaiseMinimizeClicked();
                        break;
                    case TitleBarButtonKind.Maximize:
                    case TitleBarButtonKind.Restore:
                        TitleBar?.RaiseMaximizeRestoreClicked();
                        break;
                    case TitleBarButtonKind.Close:
                        TitleBar?.RaiseCloseClicked();
                        break;
                }
            }

            _inputDispatcher.PressedTitleBarButtonField = null;
            return true;
        }

        return false;
    }

    private bool OnNcLButtonDblClk(nint wParam, nint lParam)
    {
        if (!IsTitleBarVisible())
        {
            return false;
        }

        int hitTest = (int)wParam.ToInt64();

        // Get cursor position (physical pixels) 鈫?client 鈫?DIPs
        int x = (short)(lParam.ToInt64() & 0xFFFF);
        int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        POINT pt = new() { X = x, Y = y };
        _ = ScreenToClient(Handle, ref pt);

        // If over a button, don't handle double-click as caption maximize.
        var button = GetTitleBarButtonAtPoint(new Point(pt.X / _dpiScale, pt.Y / _dpiScale));
        if (button != null)
        {
            return true;
        }

        if (hitTest != HTCAPTION)
        {
            return false;
        }

        // Double-click on title bar (caption area) to maximize/restore
        if (hitTest == HTCAPTION && TitleBar != null && TitleBar.ShowMaximizeButton)
        {
            TitleBar.RaiseMaximizeRestoreClicked();
            return true;
        }

        return false;
    }

    private void UpdateTitleBarButtonHover(TitleBarButton? newHoveredButton)
    {
        _inputDispatcher.UpdateTitleBarButtonHover(newHoveredButton);
    }


    /// <inheritdoc />
    protected override int VisualChildrenCount
    {
        get
        {
            int count = base.VisualChildrenCount;
            if (TitleBar != null) count++;
            if (_macOSWindowCommands != null) count++;
            count++; // AdornerLayer is always present
            count++; // OverlayLayer is always present
            return count;
        }
    }

    /// <inheritdoc />
    protected override Visual? GetVisualChild(int index)
    {
        // Order: ContentElement(s) → TitleBar/commands → AdornerLayer → OverlayLayer
        // (last = rendered on top, hit-tested first). Adorners paint above content but
        // below popups so that dropdowns and context menus naturally cover focus rects.
        int baseCount = base.VisualChildrenCount;

        if (index < baseCount)
        {
            return base.GetVisualChild(index);
        }

        int extra = index - baseCount;

        if (TitleBar != null)
        {
            if (extra == 0) return TitleBar;
            extra--;
        }
        if (_macOSWindowCommands != null)
        {
            if (extra == 0) return _macOSWindowCommands;
            extra--;
        }
        if (extra == 0) return AdornerLayer;
        if (extra == 1) return OverlayLayer;

        throw new ArgumentOutOfRangeException(nameof(index));
    }



    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        // Root windows never acquire a visual parent to initialize their style.
        // Resolve the theme before applying the template on the first measure.
        UpdateDefaultStyle();
        ApplyTemplate();
        double titleBarHeight = 0;

        // Apply safe area insets and soft keyboard on mobile platforms
        double safeLeft = _safeAreaInsets.Left;
        double safeTop = _safeAreaInsets.Top;
        double safeRight = _safeAreaInsets.Right;
        double safeBottom = _safeAreaInsets.Bottom;
        if (_softKeyboardVisible && _softKeyboardHeight > safeBottom)
            safeBottom = _softKeyboardHeight;

        double contentWidth = Math.Max(0, availableSize.Width - safeLeft - safeRight);
        double contentHeight = Math.Max(0, availableSize.Height - safeTop - safeBottom);

        // Measure title bar
        if (IsTitleBarVisible() && TitleBar != null)
        {
            double effectiveTitleBarHeight = GetEffectiveTitleBarHeightDip();
            TitleBar.Measure(new Size(contentWidth, effectiveTitleBarHeight));
            // ActualHeight still belongs to the previous arrange pass here.
            titleBarHeight = TitleBar.DesiredSize.Height;
        }
        if (_macOSWindowCommands != null)
        {
            double commandsHeight = GetEffectiveTitleBarHeightDip();
            _macOSWindowCommands.Measure(new Size(contentWidth, commandsHeight));
            titleBarHeight += GetElementHeightDip(_macOSWindowCommands, commandsHeight);
        }

        // Measure content with remaining space
        var contentElement = TemplateRootInternal ?? ContentElement;
        if (contentElement != null)
        {
            Size contentAvailable = new(
                contentWidth,
                Math.Max(0, contentHeight - titleBarHeight));
            contentElement.Measure(contentAvailable);
        }

        // Measure adorner and overlay layers with full window size (they don't consume space)
        AdornerLayer?.Measure(availableSize);
        OverlayLayer?.Measure(availableSize);

        return availableSize;
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        double titleBarHeight = 0;

        // Apply safe area insets and soft keyboard on mobile platforms
        double safeLeft = _safeAreaInsets.Left;
        double safeTop = _safeAreaInsets.Top;
        double safeRight = _safeAreaInsets.Right;
        double safeBottom = _safeAreaInsets.Bottom;
        if (_softKeyboardVisible && _softKeyboardHeight > safeBottom)
            safeBottom = _softKeyboardHeight;

        double contentWidth = Math.Max(0, finalSize.Width - safeLeft - safeRight);
        double contentHeight = Math.Max(0, finalSize.Height - safeTop - safeBottom);

        // Arrange title bar at top (offset by safe area)
        if (IsTitleBarVisible() && TitleBar != null)
        {
            titleBarHeight = TitleBar.DesiredSize.Height;
            Rect titleBarRect = new(safeLeft, safeTop, contentWidth, titleBarHeight);
            TitleBar.Arrange(titleBarRect);
            // Note: Do NOT call SetVisualBounds here - ArrangeCore already handles margin
        }

        if (_macOSWindowCommands != null)
        {
            double commandsHeight = GetElementHeightDip(_macOSWindowCommands, GetEffectiveTitleBarHeightDip());
            _macOSWindowCommands.Arrange(new Rect(safeLeft, safeTop + titleBarHeight, contentWidth, commandsHeight));
            titleBarHeight += commandsHeight;
        }

        // Arrange content below title bar (offset by safe area)
        var contentElement = TemplateRootInternal ?? ContentElement;
        if (contentElement is FrameworkElement contentFe)
        {
            Rect contentRect = new(
                safeLeft,
                safeTop + titleBarHeight,
                contentWidth,
                Math.Max(0, contentHeight - titleBarHeight));
            contentFe.Arrange(contentRect);
            // Note: Do NOT call SetVisualBounds here - ArrangeCore already handles margin
        }

        var layerBounds = new Rect(0, 0, finalSize.Width, finalSize.Height);
        AdornerLayer!.ArrangeForHost(layerBounds);
        if (OperatingSystem.IsAndroid())
            OverlayLayer.UpdateAndroidPopupBounds(new Rect(safeLeft, safeTop, contentWidth, contentHeight));
        OverlayLayer.Arrange(layerBounds);

        // Keep DWM non-client hover tracking region aligned with current title bar/button geometry.
        UpdateCustomTitleBarFrameMargins();

        // A layout pass may move the focused caret even when its text/selection
        // did not change (wrapping, scrolling, DPI, or window resize).
        RefreshLinuxImeContext();

        return finalSize;
    }


    // Theme version this window's tree was last synced against. A window created and
    // populated while unshown is not yet a live root (it has no HWND and is absent from
    // _windows), so a theme switch that lands before Show() never reaches it via the
    // Application resource broadcast. Show() compares this snapshot against
    // ThemeManager.CurrentThemeVersion and re-evaluates implicit styles once if the
    // theme moved on in the meantime, healing templates latched at construction.
    private int _lastThemeSyncVersion = Jalium.UI.Controls.Themes.ThemeManager.CurrentThemeVersion;

    /// <summary>
    /// Shows the window.
    /// </summary>
    public virtual void Show()
    {
        if (System.ComponentModel.DesignerProperties.GetIsInDesignMode(this)) return;
        EnsureHostedApplicationCanDisplay();
        if (_isClosing || _managedTeardownStarted || _managedTeardownCompleted)
            throw new InvalidOperationException("A closing or closed window cannot be shown again.");

        if (IsDesktopModalPlatform)
        {
            TrackDesktopModalWindow(this);
            CancelPendingMacOSVisibilityShow();
            SetMacOSVisibilityForDisplay(Visibility.Visible);
            if (_isClosing || _managedTeardownStarted || _managedTeardownCompleted) return;
        }

        int showGeneration = Volatile.Read(ref _renderLifecycleGeneration);

        using var show = StartupDiagnostics.Begin("Window.Show", blocksUiThread: true);
        bool isMainWindow = ReferenceEquals(Application.Current?.MainWindow, this);

        // Ensure implicit styles are applied to the entire visual tree.
        // This handles the case where elements (e.g., TitleBar) were created in the
        // Window constructor BEFORE the theme was loaded by the Xaml module initializer.
        // In non-AOT mode, the theme loads lazily when XamlReader is first accessed
        // (during InitializeComponent), but TitleBar is created earlier in Window().
        using (StartupDiagnostics.Begin("Window.EnsureImplicitStyles", blocksUiThread: true))
        {
            EnsureImplicitStyles();
        }
        if (!CanContinueShow(showGeneration)) return;

        // Heal a theme switch that landed while this window was unshown. EnsureImplicitStyles
        // above only styles still-unstyled elements (ApplyImplicitStyleIfNeeded early-returns
        // once a style is latched); it does not replace a style baked in at construction
        // against the previous theme. NotifyResourcesChangedFromRoot re-evaluates the whole
        // subtree, swapping stale ControlTemplates for the current theme's instances. Gated
        // on the version so the common construct-then-show path (no intervening theme change)
        // stays a no-op and never pays for a redundant tree walk.
        int themeVersion = Jalium.UI.Controls.Themes.ThemeManager.CurrentThemeVersion;
        if (_lastThemeSyncVersion != themeVersion)
        {
            NotifyResourcesChangedFromRoot();
            _lastThemeSyncVersion = themeVersion;
        }
        if (!CanContinueShow(showGeneration)) return;

        if (!IsMacOSPopupHost) Application.Current?.NotifyWindowShowing(this);
        if (!CanContinueShow(showGeneration)) return;

        _dispatcher = Dispatcher.CurrentDispatcher;

        // Capture desired state before EnsureHandle, because Win32 calls inside
        // EnsureHandle (SetWindowPos for DPI / frame-change) can trigger WM_SIZE
        // which resets WindowState back to Normal.
        var desiredState = WindowState;
        int desiredStateRequestVersion = _macOSWindowStateRequestVersion;

        using (StartupDiagnostics.Begin("Window.EnsureHandle", blocksUiThread: true))
        {
            UpdatePlatformSizeToContent();
            if (!CanContinueShow(showGeneration)) return;
            _isApplyingWindowState = true;
            try { EnsureHandle(); }
            finally { _isApplyingWindowState = false; }
        }
        // SourceInitialized may close or hide the newly created window.
        if (!CanContinueShow(showGeneration) || Handle == nint.Zero) return;
        if (OperatingSystem.IsMacOS() && Application.Current == null)
        {
            // The first native window starts appearance monitoring. Resolve its
            // resources against that current palette before painting or showing.
            UpdateWindowThemeResources();
            if (!CanContinueShow(showGeneration) || Handle == nint.Zero) return;
        }
        RefreshMacOSShowStateRequest(ref desiredState, ref desiredStateRequestVersion);

        SetFrameStartingSubscription(true);

        ApplyTitleBarPresentation();
        if (!CanContinueShow(showGeneration)) return;

        // Detect monitor refresh rate and update CompositionTarget for adaptive frame rate
        UpdateRefreshRateForCurrentMonitor(force: true);

        // Apply startup location before showing
        ApplyWindowStartupLocation();
        if (!CanContinueShow(showGeneration)) return;
        RefreshMacOSShowStateRequest(ref desiredState, ref desiredStateRequestVersion);

        var showCmd = desiredState switch
        {
            WindowState.Maximized => SW_MAXIMIZE,
            WindowState.Minimized => SW_MINIMIZE,
            WindowState.FullScreen => ShowActivated ? SW_SHOW : SW_SHOWNA,
            _ => ShowActivated ? SW_SHOW : SW_SHOWNA
        };

        // Restore the desired state in case EnsureHandle's WM_SIZE overwrote it.
        if (WindowState != desiredState)
        {
            _isSyncingWindowState = true;
            try { WindowState = desiredState; }
            finally { _isSyncingWindowState = false; }
        }
        if (!CanContinueShow(showGeneration)) return;
        RefreshMacOSShowStateRequest(ref desiredState, ref desiredStateRequestVersion);
        // First-frame-atomic startup:
        //   1) Pre-size the swap chain to the target monitor for
        //      Maximized/FullScreen.
        //   2) Layout, draw, and Present the initial visual tree while the HWND
        //      is hidden.
        //   3) ShowWindow only after that Present succeeds. DWM's first visible
        //      surface is the real UI, never a solid-background placeholder.
        //   4) Raise Loaded after ShowWindow, preserving the established event
        //      contract. Applications can keep the first tree lightweight and
        //      populate expensive regions from Loaded without exposing an
        //      unpainted native surface.
        //
        // PlatformWindow surfaces remain on the legacy show-then-render path:
        // an unmapped X11/Android/macOS surface is not universally presentable.
        PrepareInitialRenderTargetSize(desiredState);

        bool canPreRenderFirstFrame =
            _platformWindow == null &&
            desiredState != WindowState.Minimized;
        bool initialFramePresented = false;

        if (canPreRenderFirstFrame)
        {
            using (StartupDiagnostics.Begin("Window.InitialLayoutAndRender", blocksUiThread: true))
            {
                initialFramePresented = TryRenderInitialFrame();
            }
        }

        if (!initialFramePresented)
        {
            // Best-effort fallback for a target which cannot Present while its
            // native surface is hidden. It still avoids uninitialized swap-chain
            // memory; the complete frame is retried immediately after ShowWindow.
            using (StartupDiagnostics.Begin("Window.InitialBackgroundFrame", blocksUiThread: true))
            {
                PaintInitialBackgroundFrame();
            }
        }
        if (!CanContinueShow(showGeneration)) return;

        using (StartupDiagnostics.Begin("Window.NativeShow", blocksUiThread: true))
        {
            if (_platformWindow is { } platformWindow)
            {
                ApplyMacOSWindowOwner(platformWindow);
                if (!CanContinueShow(showGeneration)) return;
                if (IsDesktopModalPlatform)
                {
                    TrackDesktopModalWindow(this);
                    if (!CanContinueShow(showGeneration)) return;
                    if (OperatingSystem.IsMacOS()) _hasShownMacOSWindow = true;
                }
                platformWindow.Show(ShowActivated);
                if (!CanContinueShow(showGeneration)) return;
                RefreshLinuxWindowChrome();
                RefreshMacOSShowStateRequest(ref desiredState, ref desiredStateRequestVersion);
                if (desiredState != WindowState.Normal)
                    platformWindow.SetState(desiredState);
            }
            else
            {
                if (!CanContinueShow(showGeneration)) return;
                // Fullscreen needs a second step on Win32: strip the frame + resize
                // to cover the monitor. Done AFTER ShowWindow so the HWND has valid
                // window rect / monitor assignment.  The pre-show background frame
                // above already covered the target monitor dimensions, so
                // EnterFullScreen's WM_SIZE arrives at the correct size.
                ShowInitialWin32Window(showCmd, desiredState);
            }
        }
        if (!CanContinueShow(showGeneration)) return;
        if (isMainWindow)
            StartupDiagnostics.Mark("MainWindowNativeShowReturned", blocksUiThread: true);

        // Now that the surface is on-screen, register with CompositionTarget so
        // its frame timer thread can run. ShowWindow with SW_SHOW after a hidden
        // HWND may not produce a WindowState change (Normal → Normal is a no-op
        // for OnStateChanged), so we cannot rely on the state-changed path here.
        _nativeWindowHidden = false;
        UpdateAppBarRegistration();
        UpdateRenderableRegistration();
        _platformTaskbarIntegration?.Refresh();

        // Hidden startup suppresses asynchronous present owners so the initial
        // frame has one synchronous owner. Start steady-state scheduling only
        // after the native surface is visible.
        StartRenderThreadIfSupported();
        StartExternalPresentPacingIfSupported();

        if (!initialFramePresented)
        {
            using (StartupDiagnostics.Begin("Window.InitialLayoutAndRender", blocksUiThread: true))
            {
                initialFramePresented = TryRenderInitialFrame();
            }
        }
        if (!CanContinueShow(showGeneration)) return;
        if (isMainWindow)
            StartupDiagnostics.Mark("MainWindowInitialRenderReturned", blocksUiThread: true);

        // SWP_FRAMECHANGED for custom title bar was already applied in EnsureHandle
        // (combined with DPI adjustment), so no additional call is needed here.
        // Removing the duplicate saves a DWM roundtrip (~10-50ms).

        // Cross-platform/minimized fallback: those paths did not raise Loaded
        // during the hidden Windows pre-render sequence.
        if (!IsLoaded)
        {
            using (StartupDiagnostics.Begin("Window.LoadedTree", blocksUiThread: true))
            {
                SetLoadedState(true);
            }
        }
        if (!CanContinueShow(showGeneration)) return;

        if (!_contentRendered)
        {
            _contentRendered = true;
            using (StartupDiagnostics.Begin("Window.ContentRenderedHandlers", blocksUiThread: true))
            {
                OnContentRendered(EventArgs.Empty);
            }
        }
        if (!CanContinueShow(showGeneration)) return;

        using (StartupDiagnostics.Begin("Window.ShownHandlers", blocksUiThread: true))
        {
            OnShown(EventArgs.Empty);
        }
        if (!CanContinueShow(showGeneration)) return;

        if (OperatingSystem.IsLinux())
            Controls.Automation.AtSpi.AtSpiAccessibilityBridge.NotifyWindowCreated(this);
    }

    private bool CanContinueShow(int generation) =>
        IsRenderLifecycleCurrent(generation) &&
        (!IsDesktopModalPlatform || base.Visibility == Visibility.Visible);

    private void ApplyMacOSWindowOwner(IPlatformWindow platformWindow)
    {
        if (!IsDesktopModalPlatform) return;
        // AppKit removes a hidden child from its parent's list. Every display
        // entry point must bind the current modal/explicit owner again; an
        // ordinary display clears the previous implicit dialog owner.
        _ = platformWindow.SetOwner(IsMacOSPopupHost ? MacOSPopupParentHandle : OwnerForPlatformTermination?.Handle ?? nint.Zero);
    }

    private bool CanContinueMacOSDisplay(IPlatformWindow platformWindow, Visibility visibility) =>
        !IsHostedApplicationStopping &&
        Handle != nint.Zero && !IsCloseRequestedForPlatformTermination &&
        ReferenceEquals(_platformWindow, platformWindow) && base.Visibility == visibility;

    private void RefreshMacOSShowStateRequest(ref WindowState desired, ref int requestVersion)
    {
        if (!OperatingSystem.IsMacOS() || requestVersion == _macOSWindowStateRequestVersion) return;
        // Native state notifications can change the property during Show.
        // Only a new application request supersedes the captured state, so
        // deminiaturization feedback cannot discard an initial Minimized state.
        desired = _macOSRequestedWindowState;
        requestVersion = _macOSWindowStateRequestVersion;
    }

    /// <summary>
    /// Aligns the render target with the monitor work / display area before the
    /// pre-show first frame is rendered, so Maximized/FullScreen startup paints
    /// directly at the final dimensions instead of paying a second full-render
    /// after ShowWindow's WM_SIZE arrives.  No-op for Normal/Minimized startup
    /// and for the cross-platform PlatformWindow path.
    /// </summary>
    private void PrepareInitialRenderTargetSize(WindowState desiredState)
    {
        if (_platformWindow != null || Handle == nint.Zero)
        {
            return;
        }

        if (desiredState != WindowState.Maximized && desiredState != WindowState.FullScreen)
        {
            return;
        }

        if (RenderTarget == null || !RenderTarget.IsValid)
        {
            return;
        }

        var monitor = MonitorFromWindow(Handle, MONITOR_DEFAULTTONEAREST);
        if (monitor == nint.Zero)
        {
            return;
        }

        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref mi))
        {
            return;
        }

        // FullScreen always covers the entire monitor.  A borderless
        // (WindowStyle.None) Maximized window now also covers the entire monitor to
        // match WPF (enforced via the WM_GETMINMAXINFO handler); a bordered
        // Maximized window fills the work area (excludes taskbar).  Pre-sizing to
        // the same rect the maximized HWND will end up at avoids a second full
        // render after ShowWindow's WM_SIZE.  Mirrors the rcWork / rcMonitor split
        // used by EnterFullScreen.
        bool coversFullMonitor = desiredState == WindowState.FullScreen
            || (desiredState == WindowState.Maximized && WindowStyle == WindowStyle.None);
        var rc = coversFullMonitor ? mi.rcMonitor : mi.rcWork;
        int targetPhysicalWidth = rc.right - rc.left;
        int targetPhysicalHeight = rc.bottom - rc.top;
        if (targetPhysicalWidth <= 0 || targetPhysicalHeight <= 0)
        {
            return;
        }

        int currentPhysicalWidth = (int)(Width * _dpiScale);
        int currentPhysicalHeight = (int)(Height * _dpiScale);
        if (currentPhysicalWidth == targetPhysicalWidth && currentPhysicalHeight == targetPhysicalHeight)
        {
            return;
        }

        // Reuse the standard WM_SIZE handler so logical Width/Height, the swap-chain
        // resize, RequestFullInvalidation and InvalidateMeasure all stay in sync —
        // identical to what would happen post-ShowWindow, just performed while the
        // HWND is still hidden.
        OnSizeChanged(targetPhysicalWidth, targetPhysicalHeight);
    }

    /// <summary>
    /// Presents a single ClearBackground frame to the swap chain while the HWND
    /// is still hidden.  This puts a known background color into the back-buffer
    /// before DWM ever shows the window, so the moment ShowWindow makes the
    /// HWND visible the compositor picks up that cleared buffer instead of the
    /// uninitialized memory that drivers commonly display as a white flash.
    /// Cheap (single Clear + Present, ~3-10 ms) compared to the full first
    /// frame, so it does not delay window visibility appreciably.  The full
    /// visual tree render still happens via <see cref="TryRenderInitialFrame"/>
    /// after ShowWindow.
    /// </summary>
    private void PaintInitialBackgroundFrame()
    {
        if (RenderTarget is null || !RenderTarget.IsValid)
        {
            return;
        }

        // EnsureHandle creates the target before Show() reaches this pre-show
        // clear, and target creation may already have started the render worker.
        // Never let this UI-thread Begin/End overlap that worker's replay. Stop
        // and join it for the one startup frame, then restore normal ownership.
        bool restartRenderThread = _renderThread != null;
        if (restartRenderThread && !StopRenderThread())
        {
            return;
        }

        try
        {
            lock (_renderTargetUseGate)
            {
                var renderTarget = RenderTarget;
                if (renderTarget is null || !renderTarget.IsValid || !renderTarget.TryBeginDraw())
                {
                    return;
                }

                try
                {
                    ClearBackground(renderTarget);
                }
                finally
                {
                    _ = renderTarget.TryEndDraw();
                }
            }
        }
        catch (RenderPipelineException)
        {
            // Best-effort — if the platform refuses Present before window is
            // shown (rare on Win32, possible on some cross-platform surfaces),
            // fall through silently.  ShowWindow + the post-show first frame
            // will still paint correctly; user just sees the legacy uninitialized
            // back-buffer for the brief instant before the full first frame.
        }
        finally
        {
            if (restartRenderThread)
            {
                StartRenderThreadIfSupported();
            }
        }
    }

    /// <summary>
    /// Renders the first full visual-tree frame and reports whether it reached a
    /// successful Present. Windows calls this while the HWND is still hidden;
    /// cross-platform surfaces use it immediately after their native show call.
    /// </summary>
    private bool TryRenderInitialFrame()
    {
        long presentedBefore = Interlocked.Read(ref _successfulPresentCount);
        try
        {
            ForceRenderFrame();
        }
        catch (RenderPipelineException ex)
        {
            // Some hidden native surfaces reject Present. Show() falls back to
            // a known background and retries after the surface becomes visible.
            Debug.WriteLine($"[Show] initial ForceRenderFrame failed: {ex.Message}");
            return false;
        }

        return Interlocked.Read(ref _successfulPresentCount) > presentedBefore;
    }

    /// <summary>
    /// Hides the window.
    /// </summary>
    public virtual void Hide()
    {
        OnHiding(EventArgs.Empty);
        if (IsDesktopModalPlatform)
        {
            CancelPendingMacOSVisibilityShow();
            SetMacOSVisibilityForDisplay(Visibility.Hidden);
            if (base.Visibility != Visibility.Hidden || _managedTeardownStarted || _managedTeardownCompleted) return;
        }
        EndLiveResizeCaptionSuppression();

        if (Handle != nint.Zero)
        {
            if (_platformWindow != null)
                _platformWindow.Hide();
            else
                _ = ShowWindow(Handle, SW_HIDE);
        }

        // Track the native hidden state as well as the Visibility property.
        // Other backends retain their existing Hide() property semantics.
        _nativeWindowHidden = true;
        _platformTaskbarIntegration?.Refresh();
        UpdateAppBarRegistration();
        UpdateRenderableRegistration();
        EndMacOSDialogOnHide();
    }

    private void EndMacOSDialogOnHide()
    {
        if (!IsDesktopModalPlatform || !_isModal) return;
        // Hiding preserves the window for another Show/ShowDialog, but ends
        // this modal pump so its finally block can re-enable the owner.
        _dialogResult ??= false;
        _isModal = false;
        Styling.CssPresentationState.NotifyModalChange(this);
    }

    /// <summary>
    /// Attempts to bring the window to the foreground and activates it.
    /// </summary>
    /// <returns><c>true</c> if activation succeeds, or its request is accepted on macOS.</returns>
    /// <remarks>
    /// On macOS, a true result means the platform accepted the activation request.
    /// The system decides whether to grant application focus. IsActive and the
    /// Activated event report actual window activation after any transition.
    /// </remarks>
    public virtual bool Activate()
    {
        if (IsHostedApplicationStopping) return false;
        if (Handle == nint.Zero || _isClosing || _managedTeardownStarted || _managedTeardownCompleted)
        {
            return false;
        }
        if (OperatingSystem.IsMacOS() && !IsEnabled) return false;

        if (_platformWindow is { } platformWindow)
        {
            if (OperatingSystem.IsMacOS())
            {
                CancelPendingMacOSVisibilityShow();
                SetMacOSVisibilityForDisplay(Visibility.Visible);
            }
            if (Handle == nint.Zero || _isClosing || !ReferenceEquals(_platformWindow, platformWindow)) return false;
            ApplyMacOSWindowOwner(platformWindow);
            if (OperatingSystem.IsMacOS() && !CanContinueMacOSDisplay(platformWindow, Visibility.Visible)) return false;
            if (WindowState == WindowState.Minimized && !OperatingSystem.IsMacOS())
                platformWindow.SetState(WindowState.Normal);
            platformWindow.Show();
            // Key-window and focus callbacks may close the window during Show.
            if (Handle == nint.Zero || _isClosing || !ReferenceEquals(_platformWindow, platformWindow)) return false;
            if (OperatingSystem.IsMacOS() && !CanContinueMacOSDisplay(platformWindow, Visibility.Visible)) return false;
            // Activate() unhides the surface on the cross-platform path —
            // mirror that for the renderable-count check.
            _nativeWindowHidden = false;
            UpdateRenderableRegistration();
            bool activated = platformWindow.Activate();
            return activated && Handle != nint.Zero && !_isClosing && ReferenceEquals(_platformWindow, platformWindow) &&
                (!OperatingSystem.IsMacOS() || CanContinueMacOSDisplay(platformWindow, Visibility.Visible));
        }

        // Win32 path
        if (WindowState == WindowState.Minimized)
        {
            _ = ShowWin32WindowState(SW_RESTORE);
        }

        return SetForegroundWindow(Handle);
    }

    /// <summary>
    /// Allows a window to be dragged by a mouse with its left button down over an exposed area of the window's client area.
    /// </summary>
    public virtual void DragMove()
    {
        if (Handle == nint.Zero)
        {
            return;
        }

        // A window move leaves any open popup stranded at its old screen position,
        // so dismiss before handing the gesture to the window system. Unlike the
        // non-client press path this does not cancel the drag: DragMove is an explicit
        // request from the app, not an ambient click that happens to land on a popup.
        _ = CloseAllLightDismissPopups();

        // Release mouse capture so the system can take over
        UIElement.ForceReleaseMouseCapture();

        if (_platformWindow != null)
        {
            // Window-system-driven move: _NET_WM_MOVERESIZE on X11,
            // xdg_toplevel.move on Wayland. Must run while the triggering
            // button press is still active — exactly the DragMove contract.
            _ = _platformWindow.BeginMoveDrag();
            return;
        }

        _ = ReleaseCapture();
        // Send WM_NCLBUTTONDOWN with HTCAPTION to initiate a window drag
        _ = SendMessage(Handle, WM_NCLBUTTONDOWN, (nint)HTCAPTION, nint.Zero);
    }

    /// <summary>
    /// Centers the window on the screen of the current monitor.
    /// </summary>
    public void CenterOnScreen()
    {
        if (Handle == nint.Zero) return;
        if (_platformWindow != null)
        {
            CenterPlatformWindowOnScreen();
            return;
        }
        var monitor = MonitorFromWindow(Handle, MONITOR_DEFAULTTONEAREST);
        var monitorInfo = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (GetMonitorInfo(monitor, ref monitorInfo))
        {
            int screenW = monitorInfo.rcWork.right - monitorInfo.rcWork.left;
            int screenH = monitorInfo.rcWork.bottom - monitorInfo.rcWork.top;
            int winW = (int)(Width * _dpiScale);
            int winH = (int)(Height * _dpiScale);
            int x = monitorInfo.rcWork.left + (screenW - winW) / 2;
            int y = monitorInfo.rcWork.top + (screenH - winH) / 2;
            _ = SetWindowPos(Handle, nint.Zero, x, y, 0, 0,
                SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }

    /// <summary>
    /// Centers the window relative to its owner window.
    /// </summary>
    public void CenterOnOwner()
    {
        if (Handle == nint.Zero) return;
        if (_platformWindow != null)
        {
            CenterPlatformWindowOnOwner(Owner ?? _modalOwner);
            return;
        }
        nint ownerHwnd = Owner?.Handle ?? nint.Zero;
        if (ownerHwnd == nint.Zero) return;
        if (GetWindowRect(ownerHwnd, out RECT ownerRect))
        {
            int ownerW = ownerRect.right - ownerRect.left;
            int ownerH = ownerRect.bottom - ownerRect.top;
            int winW = (int)(Width * _dpiScale);
            int winH = (int)(Height * _dpiScale);
            int x = ownerRect.left + (ownerW - winW) / 2;
            int y = ownerRect.top + (ownerH - winH) / 2;
            _ = SetWindowPos(Handle, nint.Zero, x, y, 0, 0,
                SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }

    private bool _isModal;
    internal bool IsModal => _isModal;
    internal bool IsModalForCss => _isModal;
    private Window? _modalOwner;

    /// <summary>
    /// Opens a window and returns only when the newly opened window is closed.
    /// </summary>
    public virtual bool? ShowDialog()
    {
        if (IsDesktopModalPlatform)
        {
            if (_isClosing || _managedTeardownStarted || _managedTeardownCompleted)
                throw new InvalidOperationException("A closing or closed window cannot be shown as a dialog.");
            if (_isModal || _desktopModalSessions.Any(session => ReferenceEquals(session.Dialog, this)))
                throw new InvalidOperationException("The window is already shown as a dialog.");
            if (Handle != nint.Zero && !_nativeWindowHidden)
                throw new InvalidOperationException("A visible window cannot be shown as a dialog.");
        }
        DialogResult = null;

        bool platformDialog = !PlatformFactory.IsWindows;
        Window? ownerWindow = platformDialog
            ? DialogOwnerResolver.ResolveWindow(Owner)
            : Owner;
        if (ReferenceEquals(ownerWindow, this))
            ownerWindow = null;

        nint ownerHandle = platformDialog
            ? ownerWindow?.Handle ?? nint.Zero
            : DialogOwnerResolver.Resolve(ownerWindow?.Handle ?? nint.Zero);
        if (ownerHandle == Handle)
            ownerHandle = nint.Zero;

        bool restorePlatformOwnerEnabled = false;
        DesktopModalSession? desktopSession = null;
        UIElement? previouslyFocusedElement = Keyboard.FocusedElement as UIElement;
        Window? previouslyActiveWindow = IsDesktopModalPlatform
            ? _windows.Values.FirstOrDefault(window => !ReferenceEquals(window, this) && window.IsActive)
            : null;
        _modalOwner = ownerWindow;
        _isModal = true;
        try
        {
            if (IsDesktopModalPlatform)
            {
                desktopSession = new DesktopModalSession(this);
                _desktopModalSessions.Add(desktopSession);
                foreach (var window in _windows.Values.ToList()) TrackDesktopModalWindow(window);
                if (ownerWindow != null) TrackDesktopModalWindow(ownerWindow);
                TrackDesktopModalWindow(this);
                RefreshDesktopModalWindows();
            }
            else if (platformDialog && ownerWindow != null)
            {
                restorePlatformOwnerEnabled = ownerWindow.IsEnabled;
                if (restorePlatformOwnerEnabled)
                    ownerWindow.IsEnabled = false;
            }
            else if (ownerHandle != nint.Zero)
            {
                _ = EnableWindow(ownerHandle, false);
            }

            Styling.CssPresentationState.NotifyModalChange(this);

            // Show creates _platformWindow. Platform selection above deliberately
            // uses PlatformFactory rather than testing that not-yet-created field.
            Show();

            // Input-first nested modal pump (see Dispatcher.RunModalLoop): same
            // contract on every desktop backend. The non-Windows implementation
            // polls platform events and dispatcher work instead of calling user32.
            var dispatcher = _dispatcher ?? Dispatcher.MainDispatcher ?? Dispatcher.GetForCurrentThread();
            dispatcher.RunModalLoop(() => _isModal && Handle != nint.Zero);
        }
        finally
        {
            _isModal = false;
            try
            {
                if (IsDesktopModalPlatform)
                {
                    if (desktopSession != null) _desktopModalSessions.Remove(desktopSession);
                    RefreshDesktopModalWindows();
                    var activate = _desktopModalSessions.LastOrDefault()?.Dialog ??
                        (previouslyActiveWindow is { IsEnabled: true, IsCloseRequestedForPlatformTermination: false } &&
                         !previouslyActiveWindow._managedTeardownStarted ? previouslyActiveWindow : ownerWindow);
                    if (activate is { IsEnabled: true, IsCloseRequestedForPlatformTermination: false } &&
                        !activate._managedTeardownStarted)
                    {
                        _ = activate.Activate();
                        // Wayland may have no activation protocol/token or
                        // keyboard seat in a headless compositor. Preserve the
                        // managed target independently of the focus request.
                        if (previouslyFocusedElement == null ||
                            !activate.IsMacOSInputTargetValid(previouslyFocusedElement) ||
                            !previouslyFocusedElement.Focus())
                            activate.RestorePlatformKeyboardFocus();
                    }
                }
                else if (platformDialog && ownerWindow != null)
                {
                    if (restorePlatformOwnerEnabled)
                    {
                        ownerWindow.IsEnabled = true;
                        _ = ownerWindow.Activate();
                    }
                }
                else if (ownerHandle != nint.Zero)
                {
                    _ = EnableWindow(ownerHandle, true);
                    _ = SetForegroundWindow(ownerHandle);
                }
            }
            finally
            {
                _modalOwner = null;
                Styling.CssPresentationState.NotifyModalChange(this);
            }
        }

        return DialogResult;
    }

    // The top session owns input. Baselines belong to the whole stack, so an
    // inner session cannot restore a window still blocked by its outer session.
    private sealed class DesktopModalSession(Window dialog)
    {
        public Window Dialog { get; } = dialog;
    }
    private static readonly List<DesktopModalSession> _desktopModalSessions = [];
    private static readonly Dictionary<Window, bool> _desktopModalEnabledStates = [];
    private bool _updatingDesktopModalEnabled;
    private static bool IsDesktopModalPlatform => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    private static void TrackDesktopModalWindow(Window window)
    {
        if (_desktopModalSessions.Count == 0 || window.IsCloseRequestedForPlatformTermination ||
            window._managedTeardownStarted) return;
        _desktopModalEnabledStates.TryAdd(window, window.IsEnabled);
        ApplyDesktopModalEnabled(window);
    }

    private static void ApplyDesktopModalEnabled(Window window)
    {
        if (!_desktopModalEnabledStates.TryGetValue(window, out bool enabled)) return;
        if (window.IsCloseRequestedForPlatformTermination || window._managedTeardownStarted)
        {
            _desktopModalEnabledStates.Remove(window);
            return;
        }
        var session = _desktopModalSessions.LastOrDefault();
        if (session == null) _desktopModalEnabledStates.Remove(window);
        else enabled &= ReferenceEquals(session.Dialog, window.MacOSInputOwner);
        bool updating = window._updatingDesktopModalEnabled;
        window._updatingDesktopModalEnabled = true;
        try { window.IsEnabled = enabled; }
        finally { window._updatingDesktopModalEnabled = updating; }
    }

    private static void RefreshDesktopModalWindows()
    {
        Exception? failure = null;
        foreach (var window in _desktopModalEnabledStates.Keys.ToList())
        {
            try { ApplyDesktopModalEnabled(window); }
            catch (Exception ex) { failure ??= ex; }
        }
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>
    /// Closes the window.
    /// </summary>
    private bool _isClosing;
    private readonly object _renderLifecycleGate = new();
    private int _renderLifecycleGeneration;
    private bool _managedTeardownStarted;
    private bool _managedTeardownPending;
    private nint _pendingTeardownNativeHandle;
    private bool _pendingTeardownNativeDestroyed;
    private bool _managedTeardownCompleted;
    private bool _isSyncingWindowState;
    private int _macOSWindowStateRequestVersion;
    private bool _hasShownMacOSWindow;
    private WindowState _macOSRequestedWindowState;
    private bool _registeredAsRenderable;
    private bool _frameStartingSubscribed;

    private void SetFrameStartingSubscription(bool subscribed)
    {
        if (_frameStartingSubscribed == subscribed) return;
        _frameStartingSubscribed = subscribed;
        if (subscribed)
        {
            CompositionTarget.FrameStarting += OnFrameStarting;
            CompositionTarget.FrameReady += OnFrameReady;
        }
        else
        {
            CompositionTarget.FrameStarting -= OnFrameStarting;
            CompositionTarget.FrameReady -= OnFrameReady;
        }
    }

    // Tracks whether the native surface has been driven to a hidden state
    // outside the Visibility DP path. The DP alone does not describe every
    // backend's Hide() path or a native surface's presentation readiness.
    // Native windows are created hidden. Keeping this true until ShowWindow
    // prevents the global frame clock and asynchronous present owners from
    // racing the synchronous hidden first-frame render.
    private volatile bool _nativeWindowHidden = true;

    /// <summary>
    /// Synchronises this window's renderability state with
    /// <see cref="CompositionTarget"/>'s visible-window count. The frame timer
    /// thread only runs when at least one window is renderable, so an app
    /// whose only window is minimized (or hidden, or being closed) drops
    /// to ~0% CPU instead of paying the dispatcher cost of frames that no
    /// surface can present.
    /// </summary>
    /// <remarks>
    /// Idempotent — invoked from every transition that can flip visibility:
    /// <c>Show</c>, <c>Hide</c>, the <c>Visibility</c> setter, <c>Close</c>
    /// (and its cancel path), <c>WM_DESTROY</c>, and <c>OnStateChanged</c>.
    /// The internal "did the answer change" check makes redundant calls free.
    /// Must be called on the UI thread because <c>CompositionTarget</c>'s
    /// counter touches non-thread-safe state.
    /// </remarks>
    private void UpdateRenderableRegistration()
    {
        bool shouldBe = Handle != nint.Zero
                        && !_isClosing
                        && !_nativeWindowHidden
                        && !_linuxRenderingSuspended
                        && _androidSurfaceAvailable
                        && WindowState != WindowState.Minimized
                        && base.Visibility == Visibility.Visible;

        if (shouldBe == _registeredAsRenderable) return;

        _registeredAsRenderable = shouldBe;
        if (shouldBe)
        {
            UpdateRefreshRateForCurrentMonitor(force: true);
            CompositionTarget.NotifyRenderableWindowAdded();
            if (HasRenderFlag(RenderFlag_DirtyBetween))
                CompositionTarget.RequestFrame();
        }
        else
        {
            CompositionTarget.RemoveWindowRefreshRate(this);
            CompositionTarget.NotifyRenderableWindowRemoved();
        }
    }

    public virtual void Close()
    {
        if (_isClosing || _managedTeardownCompleted) return;
        _isClosing = true;

        CancelDeferredRender();
        bool wasFrameStartingSubscribed = _frameStartingSubscribed;
        SetFrameStartingSubscription(false);
        // Decrement renderable count now — closing windows cannot present
        // frames even before WM_DESTROY tears the HWND down.
        UpdateRenderableRegistration();

        var closingArgs = new System.ComponentModel.CancelEventArgs();
        bool closingCallbackCompleted = false;
        try
        {
            try
            {
                OnClosing(closingArgs);
                closingCallbackCompleted = true;
            }
            finally
            {
                // Cancellation and a user callback exception both leave the original
                // window alive. Restore its previous subscription, including the
                // unshown case where no frame subscription ever existed.
                if ((!closingCallbackCompleted || closingArgs.Cancel) && !_managedTeardownStarted)
                {
                    _isClosing = false;
                    if (_isModal) _dialogResult = null;
                    SetFrameStartingSubscription(wasFrameStartingSubscribed);
                    UpdateRenderableRegistration();
                    if (wasFrameStartingSubscribed) InvalidateWindow();
                }
            }
            if (closingArgs.Cancel) return;

            // Exit ShowDialog only after Closing accepted the close. A cancelled
            // modal close must leave its nested dispatcher frame running.
            if (IsDesktopModalPlatform && _isModal) _dialogResult ??= false;
            _isModal = false;
            Styling.CssPresentationState.NotifyModalChange(this);

            CompleteManagedTeardown(nativeHandle: Handle, nativeDestroyed: false);
        }
        finally
        {
            // A quit requested inside Closing must observe the callback's final
            // decision, including cancellation or failure, before closing others.
            PlatformCloseRequestCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    internal bool IsCloseRequestedForPlatformTermination => _isClosing || _managedTeardownCompleted;
    internal bool IsClosedForPlatformTermination => _managedTeardownCompleted && Handle == nint.Zero;
    internal Window? OwnerForPlatformTermination => _owner ?? _modalOwner;
    internal event EventHandler? PlatformTeardownCompleted;

    private void CloseOwnedDesktopWindow()
    {
        if (_managedTeardownCompleted) return;
        // Owned windows follow their accepted owner close without another
        // cancellable Closing event, matching the Window ownership contract.
        _isClosing = true;
        if (IsDesktopModalPlatform && _isModal) _dialogResult ??= false;
        _isModal = false;
        Styling.CssPresentationState.NotifyModalChange(this);
        SetFrameStartingSubscription(false);
        UpdateRenderableRegistration();
        CompleteManagedTeardown(nativeHandle: Handle, nativeDestroyed: false);
    }

    /// <summary>
    /// Completes an Android process-level Activity shutdown without allowing a
    /// user Closing handler to cancel native Window/GCHandle teardown. Surface
    /// rendering must already have been detached before calling this method.
    /// </summary>
    internal bool CloseForAndroidShutdown()
    {
        if (!PlatformFactory.IsAndroid)
            return false;
        if (_managedTeardownCompleted)
            return Handle == nint.Zero && _platformWindow == null;

        _isClosing = true;
        _isModal = false;
        Styling.CssPresentationState.NotifyModalChange(this);
        SetFrameStartingSubscription(false);
        UpdateRenderableRegistration();
        CompleteManagedTeardown(nativeHandle: Handle, nativeDestroyed: false);
        return _managedTeardownCompleted && Handle == nint.Zero && _platformWindow == null;
    }

    /// <summary>
    /// Completes the managed half of window destruction. This path is shared by
    /// <see cref="Close"/> and WM_DESTROY so an HWND destroyed outside Close still
    /// releases every renderer-owned resource. When <paramref name="nativeDestroyed"/>
    /// is true, the native handle is already gone and must never be destroyed again.
    /// </summary>
    private void CompleteManagedTeardown(nint nativeHandle, bool nativeDestroyed)
    {
        if (IsDesktopModalPlatform)
        {
            CancelPendingMacOSVisibilityShow();
            if (!_managedTeardownStarted && !_managedTeardownCompleted)
                SetMacOSVisibilityForDisplay(Visibility.Collapsed);
        }
        nint effectiveNativeHandle;
        bool effectiveNativeDestroyed;
        lock (_renderLifecycleGate)
        {
            if (_managedTeardownCompleted)
            {
                return;
            }

            if (!_managedTeardownStarted)
            {
                _managedTeardownStarted = true;
                _macOSResponderFocusRestore = null;
                unchecked { _renderLifecycleGeneration++; }
            }

            _isClosing = true;
            if (IsDesktopModalPlatform && _isModal) _dialogResult ??= false;
            _isModal = false;
            if (nativeHandle != nint.Zero)
            {
                _pendingTeardownNativeHandle = nativeHandle;
            }
            _pendingTeardownNativeDestroyed |= nativeDestroyed;

            // User layout/render callbacks can close the window re-entrantly.
            // Invalidate their lifecycle token now, but defer native resource
            // release until RenderFrame's finally block has ended any draw.
            if (HasRenderFlag(RenderFlag_Rendering))
            {
                _managedTeardownPending = true;
                return;
            }

            _managedTeardownPending = false;
            _managedTeardownCompleted = true;
            effectiveNativeHandle = _pendingTeardownNativeHandle;
            effectiveNativeDestroyed = _pendingTeardownNativeDestroyed;
        }

        CompleteManagedTeardownCore(effectiveNativeHandle, effectiveNativeDestroyed);
    }

    private void CompleteManagedTeardownCore(nint nativeHandle, bool nativeDestroyed)
    {
        DetachPlatformTaskbarIntegration();
        ReleaseAppBarRegistration(restoreBounds: false);

        if (!nativeDestroyed)
        {
            ReleaseTaskbarRelaunchProperties(nativeHandle != nint.Zero ? nativeHandle : Handle);
        }

        // Tell the compositor to tear down any active text-input session while
        // the platform window is still callable. This also covers Close()
        // paths where the managed window keeps keyboard focus until teardown.
        DisableLinuxImeContext(force: true);

        SetFrameStartingSubscription(false);
        UpdateRenderableRegistration();

        StopRenderRecoveryRetry();

        StopEmptyStorageCompaction();

        DiscardDetachedAndroidTarget();
        CancelDeferredRender();
        ClearRenderFlag(RenderFlag_Scheduled | RenderRequestsDuringFrame | RenderFlag_DirtyBetween);

        _hitMemoElement = null;
        _hitMemoLayoutGeneration = -1;
        CancelPendingInputDetachChecks();
        try { _inputDispatcher.HandleSubtreeDetached(this); }
        catch (Exception ex)
        {
            // Input cancellation invokes application handlers. Native teardown
            // still has to complete when one of those handlers fails.
            Debug.WriteLine($"Window input teardown handler failed: {ex.Message}");
        }

        ReleaseDebugHudResources();

        if (ActiveContentDialog != null)
        {
            ActiveContentDialog.OnHostWindowClosed();
            ActiveContentDialog = null;
        }

        foreach (var inPlaceDialog in ActiveInPlaceDialogs.ToList())
        {
            inPlaceDialog.OnHostWindowClosed();
        }
        ActiveInPlaceDialogs.Clear();

        // Close all external popup windows
        foreach (var popup in ActiveExternalPopups.ToList())
            popup.IsOpen = false;
        ActiveExternalPopups.Clear();

        // Close all owned windows
        foreach (var owned in _ownedWindows.Concat(_windows.Values.Where(window =>
                     OperatingSystem.IsLinux() && ReferenceEquals(window._modalOwner, this))).Distinct().ToList())
        {
            if (IsDesktopModalPlatform)
            {
                try { owned.CloseOwnedDesktopWindow(); }
                catch (Exception ex) { Debug.WriteLine($"Owned Window closing handler failed: {ex.Message}"); }
            }
            else owned.Close();
        }
        _ownedWindows.Clear();

        // Detach from owner
        _owner?.RemoveOwnedWindow(this);
        _owner = null;

        DisableEffectPipelineNotifications(Handle != nint.Zero ? Handle : nativeHandle);

        // Stop the render thread FIRST — it owns _drawingContext + RenderTarget and
        // must be joined before either is cleared/disposed below (else use-after-free
        // on the swap chain / drawing context mid-present).
        bool renderThreadStopped = StopRenderThread();
        if (renderThreadStopped)
        {
            ReleaseRenderResourcesAfterRenderThreadStopped();
        }
        else if (_renderThread is { } stalledRenderThread)
        {
            // A present/TDR can exceed the bounded UI-thread join. Keep the
            // swap chain alive and retain the Thread reference until it really
            // exits; freeing it while that thread is native is a use-after-free.
            ScheduleDeferredRenderResourceRelease(stalledRenderThread);
        }

        _macOSAccessibility?.Dispose();
        _macOSAccessibility = null;
        _desktopModalEnabledStates.Remove(this);
        var managedHandle = Handle;
        Handle = nint.Zero;

        if (managedHandle != nint.Zero)
        {
            _windows.Remove(managedHandle);
        }
        if (nativeHandle != nint.Zero && nativeHandle != managedHandle)
        {
            _windows.Remove(nativeHandle);
        }

        var handleToRelease = nativeHandle != nint.Zero ? nativeHandle : managedHandle;
        if (nativeDestroyed && _platformWindow != null)
        {
            _platformWindow.SetEventHandler(null);
            _platformWindow.Dispose();
            _platformWindow = null;
        }
        if (handleToRelease != nint.Zero)
        {
            if (PlatformFactory.IsWindows)
                CloseNativeDropTarget(handleToRelease, nativeWindowAlive: !nativeDestroyed);
            else if (PlatformFactory.IsLinux || PlatformFactory.IsMacOS)
                NativeDropTarget.RevokeWindow(this);
        }

        if (handleToRelease != nint.Zero && !nativeDestroyed)
        {
            if (OperatingSystem.IsLinux())
                Controls.Automation.AtSpi.AtSpiAccessibilityBridge.NotifyWindowDestroyed(this);

            if (_platformWindow != null)
            {
                _platformWindow.SetEventHandler(null);
                _platformWindow.Dispose();
                _platformWindow = null;
            }
            else if (PlatformFactory.IsWindows)
            {
                _ = DestroyWindow(handleToRelease);
            }
            // A non-Windows synthetic or partially initialized Window has no
            // IPlatformWindow wrapper to release. Its Handle is not an HWND and
            // must never be passed to user32; managed teardown remains valid.

        }

        if (handleToRelease != nint.Zero)
        {
            // Let Application decide whether to shut down based on ShutdownMode
            if (Jalium.UI.Application.Current is { } app)
            {
                app.OnWindowClosed(this, _windows.Count);
            }
            else if (_windows.Count == 0)
            {
                // No Application instance — fall back to quit when no windows remain
                if (PlatformFactory.IsWindows)
                    PostQuitMessage(0);
                else
                    PlatformFactory.QuitMessageLoop(0);
            }
        }

        try
        {
            OnClosed(EventArgs.Empty);
            SetLoadedState(false);
        }
        finally
        {
            // A user Closed handler cannot strand AppKit's pending quit reply
            // or leave the RTS worker running after native teardown completed.
            try { _realTimeStylus?.Dispose(); }
            catch { /* never let teardown failures escape Close */ }
            PlatformTeardownCompleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private void CompletePendingManagedTeardown()
    {
        nint nativeHandle;
        bool nativeDestroyed;
        lock (_renderLifecycleGate)
        {
            if (!_managedTeardownPending || _managedTeardownCompleted ||
                HasRenderFlag(RenderFlag_Rendering))
            {
                return;
            }

            nativeHandle = _pendingTeardownNativeHandle;
            nativeDestroyed = _pendingTeardownNativeDestroyed;
        }

        CompleteManagedTeardown(nativeHandle, nativeDestroyed);
    }

    private bool IsRenderLifecycleCurrent(int generation, RenderTarget? target = null)
    {
        if (_managedTeardownStarted || _isClosing ||
            generation != Volatile.Read(ref _renderLifecycleGeneration))
        {
            return false;
        }

        return target == null ||
            (ReferenceEquals(RenderTarget, target) && target.IsValid);
    }

    private bool AbortRenderFrameIfLifecycleChanged(int generation, RenderTarget target)
    {
        if (IsRenderLifecycleCurrent(generation, target))
        {
            return false;
        }

        // Teardown is deferred while RenderFlag_Rendering is held, so this
        // target is still alive. Close its draw session before RenderFrame's
        // finally block releases the lifecycle flag and drains teardown.
        if (target.IsDrawing)
        {
            try { _ = target.TryEndDraw(); }
            catch { }
        }
        return true;
    }

    private void OnNativeDestroyed(nint nativeHandle)
    {
        _nonClientMouseLeaveWindow = nint.Zero;
        ReleaseAppBarRegistration(restoreBounds: false);
        // WM_DESTROY still has a valid HWND. Clear the Shell's window properties
        // now, even when an in-flight render defers the remaining managed teardown.
        ReleaseTaskbarRelaunchProperties(nativeHandle);
        CompleteManagedTeardown(nativeHandle, nativeDestroyed: true);
    }

    private static void OnWindowOpacityChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (PlatformFactory.IsMacOS && d is Window window)
            window.ApplyLayeredWindowOpacity((double)e.NewValue!);
    }

    private void ApplyLayeredWindowOpacity(double opacity)
    {
        if ((!AllowsTransparency && !PlatformFactory.IsMacOS) || Handle == nint.Zero)
            return;

        if (_platformWindow != null)
        {
            _ = _platformWindow.SetOpacity(opacity);
            return;
        }

        byte alpha = (byte)(Math.Clamp(opacity, 0.0, 1.0) * 255);
        _ = SetLayeredWindowAttributes(Handle, 0, alpha, LWA_ALPHA);
    }

    private void CaptureRestoreBounds()
    {
        if (_platformWindow != null)
        {
            if (!_platformWindow.TryGetRestoreBounds(out int x, out int y, out int width, out int height))
            {
                _platformWindow.GetPosition(out x, out y);
                width = _platformWindow.GetWidth();
                height = _platformWindow.GetHeight();
            }
            _restoreBounds = new Rect(x / _dpiScale, y / _dpiScale, width / _dpiScale, height / _dpiScale);
            return;
        }
        if (Handle != nint.Zero && GetWindowRect(Handle, out RECT rect))
        {
            double dpi = _dpiScale;
            _restoreBounds = new Rect(
                rect.left / dpi,
                rect.top / dpi,
                (rect.right - rect.left) / dpi,
                (rect.bottom - rect.top) / dpi);
        }
    }

    private void AddOwnedWindow(Window child)
    {
        if (!_ownedWindows.Contains(child))
            _ownedWindows.Add(child);
    }

    private void RemoveOwnedWindow(Window child) => _ownedWindows.Remove(child);

    private void CenterPlatformWindowOnScreen()
    {
        if (_platformWindow == null || Interop.NativeMethods.PlatformGetMonitorCount() <= 0)
            return;

        Interop.NativeMethods.NativeMonitorInfo selected = default;
        bool hasSelected = false;
        TryGetWindowScreenRect(out var windowRect);
        double centerX = windowRect.X + windowRect.Width / 2;
        double centerY = windowRect.Y + windowRect.Height / 2;

        int count = Interop.NativeMethods.PlatformGetMonitorCount();
        for (int index = 0; index < count; index++)
        {
            if (Interop.NativeMethods.PlatformGetMonitorInfo(index, out var candidate) != 0 ||
                candidate.WorkWidth <= 0 || candidate.WorkHeight <= 0)
            {
                continue;
            }

            if (!hasSelected || candidate.IsPrimary != 0)
            {
                selected = candidate;
                hasSelected = true;
            }

            if (centerX >= candidate.X && centerX < candidate.X + candidate.Width &&
                centerY >= candidate.Y && centerY < candidate.Y + candidate.Height)
            {
                selected = candidate;
                hasSelected = true;
                break;
            }
        }

        if (!hasSelected)
            return;

        int winW = Math.Max(1, _platformWindow.GetWidth());
        int winH = Math.Max(1, _platformWindow.GetHeight());
        int x = selected.WorkX + (selected.WorkWidth - winW) / 2;
        int y = selected.WorkY + (selected.WorkHeight - winH) / 2;
        _platformWindow.Move(x, y);
    }

    private void CenterPlatformWindowOnOwner(Window? owner)
    {
        if (_platformWindow == null || owner == null ||
            !owner.TryGetWindowScreenRect(out var ownerRect) ||
            ownerRect.Width <= 0 || ownerRect.Height <= 0)
        {
            return;
        }

        int winW = Math.Max(1, _platformWindow.GetWidth());
        int winH = Math.Max(1, _platformWindow.GetHeight());
        int x = (int)Math.Round(ownerRect.X + (ownerRect.Width - winW) / 2);
        int y = (int)Math.Round(ownerRect.Y + (ownerRect.Height - winH) / 2);
        _platformWindow.Move(x, y);
    }

    private void ApplyWindowStartupLocation()
    {
        if (Handle == nint.Zero)
        {
            return;
        }

        // Cross-platform positioning via the platform monitor ABI. Wayland has
        // no client positioning (the native move is a no-op there and the
        // compositor places windows); X11 honors it.
        if (_platformWindow != null)
        {
            if (OperatingSystem.IsMacOS() && _platformWindow is NativePlatformWindow)
            {
                if (!_hasShownMacOSWindow)
                    _ = _platformWindow.ApplyStartupLocation(WindowStartupLocation, (Owner ?? _modalOwner)?.Handle ?? nint.Zero);
                return;
            }
            switch (WindowStartupLocation)
            {
                case WindowStartupLocation.CenterScreen:
                    CenterPlatformWindowOnScreen();
                    break;

                case WindowStartupLocation.CenterOwner:
                    CenterPlatformWindowOnOwner(Owner ?? _modalOwner);
                    break;
            }

            return;
        }

        switch (WindowStartupLocation)
        {
            case WindowStartupLocation.CenterScreen:
            {
                var monitor = MonitorFromWindow(Handle, MONITOR_DEFAULTTONEAREST);
                var monitorInfo = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(monitor, ref monitorInfo))
                {
                    int screenW = monitorInfo.rcWork.right - monitorInfo.rcWork.left;
                    int screenH = monitorInfo.rcWork.bottom - monitorInfo.rcWork.top;
                    int winW = (int)(Width * _dpiScale);
                    int winH = (int)(Height * _dpiScale);
                    int x = monitorInfo.rcWork.left + (screenW - winW) / 2;
                    int y = monitorInfo.rcWork.top + (screenH - winH) / 2;
                    _ = SetWindowPos(Handle, nint.Zero, x, y, 0, 0,
                        SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
                break;
            }
            case WindowStartupLocation.CenterOwner:
            {
                if (Owner?.Handle is nint ownerHwnd and not 0)
                {
                    if (GetWindowRect(ownerHwnd, out RECT ownerRect))
                    {
                        int ownerW = ownerRect.right - ownerRect.left;
                        int ownerH = ownerRect.bottom - ownerRect.top;
                        int winW = (int)(Width * _dpiScale);
                        int winH = (int)(Height * _dpiScale);
                        int x = ownerRect.left + (ownerW - winW) / 2;
                        int y = ownerRect.top + (ownerH - winH) / 2;
                        _ = SetWindowPos(Handle, nint.Zero, x, y, 0, 0,
                            SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                    }
                }
                break;
            }
            // WindowStartupLocation.Manual: use Left/Top as-is (already applied via OnPositionChanged)
        }
    }

    private void EnsureHandle()
    {
        if (Handle != nint.Zero)
        {
            return;
        }

        if (!PlatformFactory.IsWindows)
        {
            EnsureHandleCrossPlatform();
            return;
        }

        // ---- Windows code path (Win32) ----
        // Register window class if needed
        RegisterWindowClass();

        // Keep the native caption for normal window behavior and animations.
        // Custom chrome only removes it while hovering its maximize button.
        uint dwStyle;
        if (WindowStyle == WindowStyle.None)
        {
            dwStyle = ComputeWin32WindowStyle(WindowStyle.None, ResizeMode);
        }
        else
        {
            // Standard overlapped frame. Strip the resize/max/min bits that the
            // current ResizeMode forbids so NoResize / CanMinimize are honored at
            // creation (WPF parity). A bare WS_OVERLAPPEDWINDOW would always leave
            // the window edge-resizable with an enabled maximize box regardless of
            // ResizeMode, because UpdateWindowStyle() does not run on the create path.
            dwStyle = WS_OVERLAPPEDWINDOW;
            if (!CanUserResize)
            {
                dwStyle &= ~(WS_THICKFRAME | WS_MAXIMIZEBOX);
            }
            if (ResizeMode == ResizeMode.NoResize)
            {
                dwStyle &= ~WS_MINIMIZEBOX;
            }
        }

        // Classify the untouched Windows Auto window before resolving the host
        // backend. ResolveHostBackend(Auto) materializes the process GPU context;
        // an eligible empty window instead starts on the shared Software context
        // and promotes later when real content/composition demand appears.
        bool usesAutomaticEmptySoftware = TryPrepareAutomaticEmptyRendering();
        bool supportsDirectComposition = !usesAutomaticEmptySoftware &&
            CompositionSurfacePolicy.BackendSupportsDirectComposition(
                CompositionSurfacePolicy.ResolveHostBackend(RenderBackend.Auto));

        uint dwExStyle = ComputeWin32ExStyle(
            TitleBarStyle, ShowInTaskbar, AllowsTransparency, Topmost, supportsDirectComposition);

        // Query system DPI for initial window sizing (before HWND exists)
        uint systemDpi = GetDpiForSystem();
        _dpiScale = systemDpi / 96.0;
        FrameworkElement.LayoutDpiScale = _dpiScale;

        // CreateWindowEx takes physical pixel dimensions.
        // Width/Height are in DIPs — scale to physical pixels.
        int physicalWidth = (int)(Width * _dpiScale);
        int physicalHeight = (int)(Height * _dpiScale);

        PrepareTaskbarRelaunchIdentity();

        // Create the window
        // Use Left/Top if set, otherwise default placement
        int x = double.IsNaN(Left) ? CW_USEDEFAULT : (int)(Left * _dpiScale);
        int y = double.IsNaN(Top) ? CW_USEDEFAULT : (int)(Top * _dpiScale);

        Handle = CreateWindowEx(
            dwExStyle,
            WindowClassName,
            Title,
            dwStyle,
            x, y,
            physicalWidth, physicalHeight,
            Owner?.Handle ?? nint.Zero,
            nint.Zero,
            GetModuleHandle(null),
            nint.Zero);

        if (Handle == nint.Zero)
        {
            ReleaseEmptyRenderingAfterRenderResources();
            throw new InvalidOperationException("Failed to create window.");
        }

        ApplyTaskbarRelaunchProperties();

        // Store reference for message handling
        _windows[Handle] = this;
        EnableEffectPipelineNotifications();

        if (AllowsTransparency && !supportsDirectComposition)
        {
            // Kept its redirection surface (see ComputeWin32ExStyle): ask DWM to blend
            // the window's alpha channel, otherwise the transparent pixels composite as
            // solid black instead of showing the desktop.
            CompositionSurfacePolicy.EnableRedirectionSurfaceAlpha(Handle);
        }

        // Refine DPI from actual window monitor (may differ from system DPI).
        // For custom title bar, also apply SWP_FRAMECHANGED so NCCALCSIZE semantics
        // are active on the first displayed frame. Combining these into one SetWindowPos
        // call avoids an extra DWM roundtrip (~10-50ms).
        uint windowDpi = GetDpiForWindow(Handle);
        bool needsDpiAdjust = windowDpi != 0 && windowDpi != systemDpi;
        bool isCustomTitleBar = TitleBarStyle == WindowTitleBarStyle.Custom;
        bool isBorderless = WindowStyle == WindowStyle.None;
        // SWP_FRAMECHANGED is required for BOTH custom title bar and WindowStyle=None
        // so WM_NCCALCSIZE runs through our handler *after* _windows[Handle] has been
        // populated — the NCCALCSIZE fired during CreateWindowEx happens before that,
        // so the frame would otherwise stay at its DWM default (visible top strip).
        bool needsFrameChanged = isCustomTitleBar || isBorderless;

        if (isCustomTitleBar)
        {
            EnableRoundedCorners();
        }

        if (needsDpiAdjust || needsFrameChanged)
        {
            if (needsDpiAdjust)
            {
                _dpiScale = windowDpi / 96.0;
                FrameworkElement.LayoutDpiScale = _dpiScale;
                physicalWidth = (int)(Width * _dpiScale);
                physicalHeight = (int)(Height * _dpiScale);
            }

            uint flags = SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_NOACTIVATE;
            if (needsFrameChanged)
                flags |= SWP_FRAMECHANGED;
            if (!needsDpiAdjust)
                flags |= SWP_NOMOVE | SWP_NOSIZE;

            _ = SetWindowPos(Handle, nint.Zero,
                0, 0,
                needsDpiAdjust ? physicalWidth : 0,
                needsDpiAdjust ? physicalHeight : 0,
                needsDpiAdjust ? (flags | SWP_NOMOVE) : flags);
        }

        // Creation messages arrive before _windows contains the HWND, so
        // WM_GETMINMAXINFO cannot enforce our constraints yet. Check the live
        // client size after DPI and custom-frame setup, before the first frame.
        ApplyInitialWin32SizeConstraints();

        // Create render target for this window.
        // During GPU switching this can fail transiently; defer to render-loop recovery.
        try
        {
            EnsureRenderTarget();
        }
        catch (RenderPipelineException ex) when (IsRecoverableRenderPipelineException(ex))
        {
            ScheduleRenderRecoveryRetry();
        }

        // Apply system backdrop after render target is ready
        if (SystemBackdrop != WindowBackdropType.None)
        {
            ApplySystemBackdrop(SystemBackdrop);
        }

        // Register for external OLE drag-and-drop only when this Window currently
        // contains an effective AllowDrop target.
        OnNativeHandleReadyForDropTargets();

        UpdateInputMethodAssociation();

        OnSourceInitialized(EventArgs.Empty);
    }

    /// <summary>
    /// Cross-platform window creation path (Linux X11 / Android).
    /// Uses the jalium.native.platform library for window management.
    /// </summary>
    private void EnsureHandleCrossPlatform()
    {
        // Initialize platform if needed
        PlatformFactory.InitializePlatform();
        Dispatcher.EnsureNativeWake();

        uint style = ComputePlatformWindowStyle(
            WindowStyle, ResizeMode, TitleBarStyle, Topmost, AllowsTransparency,
            IsShowCloseButton, IsShowMinimizeButton, IsShowMaximizeButton);

        // DPI
        _dpiScale = NativeMethods.PlatformGetSystemDpiScale();
        FrameworkElement.LayoutDpiScale = _dpiScale;

        int physicalWidth = Math.Max(1, (int)Math.Round((double.IsFinite(Width) ? Width : 800) * _dpiScale));
        int physicalHeight = Math.Max(1, (int)Math.Round((double.IsFinite(Height) ? Height : 600) * _dpiScale));
        int constrainedWidth = ConstrainClientSizeInPixels(physicalWidth, MinWidth, MaxWidth, _dpiScale);
        int constrainedHeight = ConstrainClientSizeInPixels(physicalHeight, MinHeight, MaxHeight, _dpiScale);
        if (constrainedWidth != physicalWidth && constrainedWidth > 0)
            Width = constrainedWidth / _dpiScale;
        if (constrainedHeight != physicalHeight && constrainedHeight > 0)
            Height = constrainedHeight / _dpiScale;
        physicalWidth = constrainedWidth;
        physicalHeight = constrainedHeight;
        var startupPixels = PlatformFactory.IsMacOS ? GetMacOSStartupPixelPosition() : null;
        int x = startupPixels.HasValue ? (int)startupPixels.Value.X : double.IsNaN(Left) ? -1 : (int)(Left * _dpiScale);
        int y = startupPixels.HasValue ? (int)startupPixels.Value.Y : double.IsNaN(Top) ? -1 : (int)(Top * _dpiScale);

        nint platformOwnerHandle = (PlatformFactory.IsMacOS
            ? OwnerForPlatformTermination : _modalOwner ?? Owner)?.Handle ?? nint.Zero;
        if (PlatformFactory.IsAndroid)
            AndroidActivityBridge.AttachSurfaceForFirstWindow();
        _platformWindow = PlatformFactory.CreateWindow(
            Title ?? string.Empty, x, y, physicalWidth, physicalHeight,
            ApplyMacOSPopupStyle(style), IsMacOSPopupHost ? MacOSPopupParentHandle : platformOwnerHandle);
        _hasLastPlatformImeContext = false;

        if (_platformWindow == null)
            throw new InvalidOperationException("Failed to create platform window.");

        // Creation uses -1 as a per-axis default sentinel. A popup can have that
        // exact physical coordinate, so reconcile it before publishing the handle
        // or showing the surface. Move has no sentinel and uses the same pixels.
        if (startupPixels.HasValue) _platformWindow.Move(x, y);
        Handle = _platformWindow.NativeHandle;

        if (Handle == nint.Zero)
            throw new InvalidOperationException("Platform window returned null handle.");

        _windows[Handle] = this;

        // Connect platform event handler for input/resize/paint routing
        _dpiScale = Math.Max(1.0, _platformWindow.GetDpiScale());
        FrameworkElement.LayoutDpiScale = _dpiScale;
        _platformWindow.GetPosition(out int nativeX, out int nativeY);
        _isSyncingPosition = true;
        try
        {
            SetCurrentWindowGeometryValue(LeftProperty, nativeX / _dpiScale);
            SetCurrentWindowGeometryValue(TopProperty, nativeY / _dpiScale);
        }
        finally { _isSyncingPosition = false; }

        _platformWindow.SetEventHandler(OnPlatformEvent);
        if (OperatingSystem.IsLinux())
        {
            string applicationId = Application.Current?.LockDesktopApplicationId() ??
                Application.CreateDefaultDesktopApplicationId(System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name);
            if (!_platformWindow.SetDesktopApplicationId(applicationId))
                throw new InvalidOperationException("Failed to set the Linux desktop application identity.");
        }
        RefreshLinuxWindowCapabilities();
        RefreshLinuxRenderingAvailability();
        RefreshLinuxResizeConstraints();
        RefreshLinuxWindowChrome();
        if (PlatformFactory.IsMacOS && _platformWindow is NativePlatformWindow nativeEditingWindow)
            nativeEditingWindow.SetMacOSEditingCommandQuery(CanExecuteMacOSEditingCommand);
        if (IsDesktopModalPlatform) TrackDesktopModalWindow(this);
        _ = _platformWindow.SetEnabled(IsEnabled);
        _ = _platformWindow.SetShowInTaskbar(ShowInTaskbar);
        if (platformOwnerHandle != nint.Zero)
            _ = _platformWindow.SetOwner(platformOwnerHandle);
        if (AllowsTransparency || IsDesktopModalPlatform)
            _ = _platformWindow.SetOpacity(Opacity);
        if (PlatformFactory.IsMacOS)
            _ = _platformWindow.SetSystemBackdrop((int)SystemBackdrop);
        AttachPlatformTaskbarIntegration();

        if (PlatformFactory.IsAndroid)
        {
            _androidSurfaceAvailable = AndroidActivityBridge.NativeWindow != nint.Zero;
            AndroidActivityBridge.ReplayWindowInsets();
        }

        // On Android/Linux the native window (OS surface) determines the actual size.
        // Always use the native surface dimensions on these platforms — any default
        // Window Width/Height (e.g. 800×600) is meaningless on a full-screen device.
        // On desktop platforms (macOS/other) only override when dimensions are missing.
        bool alwaysUseNativeSize = PlatformFactory.IsAndroid || PlatformFactory.IsLinux;
        if (alwaysUseNativeSize || physicalWidth <= 0 || physicalHeight <= 0 || double.IsNaN(Width) || double.IsNaN(Height))
        {
            int nativeW = _platformWindow.GetWidth();
            int nativeH = _platformWindow.GetHeight();
            if (nativeW > 0 && nativeH > 0)
            {
                physicalWidth = nativeW;
                physicalHeight = nativeH;
                if (_dpiScale > 0)
                {
                    Width = physicalWidth / _dpiScale;
                    Height = physicalHeight / _dpiScale;
                }
            }
        }

        // Create render target
        try
        {
            EnsureRenderTarget();
            Debug.WriteLine($"[EnsureHandleCrossPlatform] RenderTarget={RenderTarget != null} size={physicalWidth}x{physicalHeight}");
        }
        catch (RenderPipelineException ex) when (IsRecoverableRenderPipelineException(ex))
        {
            Debug.WriteLine($"[EnsureHandleCrossPlatform] RenderPipelineException: {ex.Message}");
            ScheduleRenderRecoveryRetry();
        }
        catch (InvalidOperationException ex)
        {
            Debug.WriteLine($"[EnsureHandleCrossPlatform] InvalidOperationException: {ex.Message}");
            // Rendering backend unavailable (e.g., on first Android launch before surface is ready).
            // Schedule recovery so rendering retries once the surface is established.
            ScheduleRenderRecoveryRetry();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[EnsureHandleCrossPlatform] UNEXPECTED: {ex}");
            ScheduleRenderRecoveryRetry();
        }

        UpdatePlatformSizeConstraints();
        UpdatePlatformWindowIcon();

        if (PlatformFactory.IsMacOS && _platformWindow is NativePlatformWindow native)
            _macOSAccessibility = new Controls.Automation.MacOS.MacOSAccessibilityBridge(this, native);

        ApplyWindowThemeAppearance();
        OnSourceInitialized(EventArgs.Empty);
    }

    internal static uint ComputePlatformWindowStyle(
        WindowStyle windowStyle,
        ResizeMode resizeMode,
        WindowTitleBarStyle titleBarStyle,
        bool topmost,
        bool allowsTransparency,
        bool showCloseButton = true,
        bool showMinimizeButton = true,
        bool showMaximizeButton = true)
    {
        const uint Borderless = 0x01;
        const uint Resizable = 0x02;
        const uint Titlebar = 0x04;
        const uint Closable = 0x08;
        const uint Minimizable = 0x10;
        const uint Maximizable = 0x20;
        const uint TopmostStyle = 0x40;
        const uint Transparent = 0x100;

        uint style = windowStyle == WindowStyle.None || titleBarStyle == WindowTitleBarStyle.Custom
            ? Borderless
            : Titlebar;

        if (showCloseButton)
            style |= Closable;
        if (showMinimizeButton && resizeMode != ResizeMode.NoResize)
            style |= Minimizable;
        if (resizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip)
        {
            style |= Resizable;
            if (showMaximizeButton) style |= Maximizable;
        }
        if (topmost)
            style |= TopmostStyle;
        if (allowsTransparency)
            style |= Transparent;
        return style;
    }

    /// <summary>
    /// Builds the Win32 <c>dwExStyle</c> passed to <c>CreateWindowEx</c>.
    /// </summary>
    /// <remarks>
    /// Extracted from <c>EnsureHandle</c> so the flag matrix is unit-testable — it is
    /// the only place several window properties are honoured, and a property missing
    /// here is silently dropped for the whole life of the window.
    ///
    /// <para><b>Topmost must be handled here.</b> <c>OnTopmostChanged</c> returns early
    /// while <c>Handle</c> is still zero, which is exactly the case for
    /// <c>Topmost = true</c> assigned in a constructor — the normal way to declare an
    /// always-on-top overlay. Before this was added such windows were created without
    /// <c>WS_EX_TOPMOST</c> and never became topmost: drag-and-drop guide overlays were
    /// created, sized and positioned correctly but rendered *under* the window being
    /// dragged, so the drop targets were invisible and a floating window could never be
    /// docked back.</para>
    /// </remarks>
    internal static uint ComputeWin32ExStyle(
        WindowTitleBarStyle titleBarStyle,
        bool showInTaskbar,
        bool allowsTransparency,
        bool topmost,
        bool supportsDirectComposition = true)
    {
        uint dwExStyle = titleBarStyle == WindowTitleBarStyle.Custom
            ? WS_EX_APPWINDOW
            : 0;

        if (!showInTaskbar)
        {
            dwExStyle |= WS_EX_TOOLWINDOW;
            dwExStyle &= ~WS_EX_APPWINDOW;
        }

        if (supportsDirectComposition &&
            (allowsTransparency || titleBarStyle == WindowTitleBarStyle.Custom))
        {
            // Custom GPU windows present through composition alone. A second
            // redirected HWND bitmap can expose the native caption during fast
            // resize, even though WM_NCCALCSIZE makes the frame client-owned.
            // The same style also enables per-pixel composition transparency.
            // Initial Software/Vulkan windows retain their redirection surface;
            // later fallback on this HWND uses a captionless presentation child.
            dwExStyle |= WS_EX_NOREDIRECTIONBITMAP;
        }

        if (topmost)
        {
            dwExStyle |= WS_EX_TOPMOST;
        }

        return dwExStyle;
    }

    internal static WindowState MapPlatformWindowState(int nativeState) => nativeState switch
    {
        1 => WindowState.Minimized,
        2 => WindowState.Maximized,
        3 => WindowState.FullScreen,
        _ => WindowState.Normal,
    };

    /// <summary>
    /// Pushes WindowIcon pixels to the platform window (_NET_WM_ICON on X11 —
    /// task bar / Alt-Tab); Wayland uses xdg-toplevel-icon-v1 when the
    /// compositor advertises it. The custom title bar always draws the icon.
    /// </summary>
    internal void UpdatePlatformWindowIcon()
    {
        if (_platformWindow == null)
            return;

        if (WindowIcon is not Jalium.UI.Media.Imaging.BitmapSource bitmap ||
            bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
        {
            _ = _platformWindow.SetIcon(null, 0, 0);
            return;
        }

        try
        {
            var width = bitmap.PixelWidth;
            var height = bitmap.PixelHeight;
            var bytes = new byte[checked(width * height * 4)];
            bitmap.CopyPixels(new Int32Rect(0, 0, width, height), bytes, width * 4, 0);
            var pixels = new uint[width * height];
            Buffer.BlockCopy(bytes, 0, pixels, 0, bytes.Length);
            _ = _platformWindow.SetIcon(pixels, width, height);
        }
        catch (Exception)
        {
            // The window icon is cosmetic; never let icon extraction break
            // window creation or an icon property change.
        }
    }

    /// <summary>
    /// Pushes Min/Max Width/Height down to the platform window as WM-enforced
    /// size hints (WM_NORMAL_HINTS on X11, xdg_toplevel min/max on Wayland).
    /// Windows enforces these in the WM_GETMINMAXINFO handler instead.
    /// </summary>
    internal void UpdatePlatformSizeConstraints()
    {
        if (_platformWindow == null)
            return;

        var scale = _dpiScale;
        if (double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0)
            scale = 1.0;

        static int ToPhysical(double dip, double scale)
        {
            if (double.IsNaN(dip) || double.IsInfinity(dip) || dip <= 0)
                return 0;
            return Math.Max(1, (int)Math.Round(dip * scale));
        }

        _platformWindow.SetMinMaxSize(
            ToPhysical(MinWidth, scale),
            ToPhysical(MinHeight, scale),
            ToPhysical(MaxWidth, scale),
            ToPhysical(MaxHeight, scale));
    }

    // Native and automatic geometry must preserve its value source while still
    // publishing effective changes through the binding's normal mode/trigger.
    private void SetCurrentWindowGeometryValue(DependencyProperty property, object value)
    {
        SetCurrentValue(property, value);
    }

    private bool _isSyncingPlatformSize;
    private bool _isUpdatingSizeToContent;

    private void UpdatePlatformSizeToContent()
    {
        if ((!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) || SizeToContent == SizeToContent.Manual ||
            WindowState != WindowState.Normal || _isUpdatingSizeToContent ||
            (OperatingSystem.IsLinux() && _platformWindow?.IsTiled == true)) return;
        ApplyTemplate();
        var contentElement = TemplateRootInternal ?? ContentElement;
        if (contentElement == null) return;
        _isUpdatingSizeToContent = true;
        try
        {
            bool autoWidth = SizeToContent is SizeToContent.Width or SizeToContent.WidthAndHeight;
            bool autoHeight = SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight;
            double currentWidth = double.IsFinite(Width) ? Width : 800;
            double currentHeight = double.IsFinite(Height) ? Height : 600;
            double titleHeight = IsTitleBarVisible() || _macOSWindowCommands != null
                ? GetEffectiveTitleBarHeightDip() : 0;
            contentElement.Measure(new Size(autoWidth ? double.PositiveInfinity : currentWidth,
                autoHeight ? double.PositiveInfinity : Math.Max(0, currentHeight - titleHeight)));
            Size desired = contentElement.DesiredSize;
            if (_macOSWindowCommands != null)
            {
                _macOSWindowCommands.Measure(new Size(autoWidth ? double.PositiveInfinity : currentWidth, titleHeight));
                desired = new Size(Math.Max(desired.Width, _macOSWindowCommands.DesiredSize.Width), desired.Height);
            }
            _isSyncingPlatformSize = true;
            try
            {
                if (autoWidth && double.IsFinite(desired.Width))
                    SetCurrentWindowGeometryValue(WidthProperty, Math.Clamp(desired.Width, Math.Max(1, MinWidth), Math.Max(Math.Max(1, MinWidth), MaxWidth)));
                if (autoHeight && double.IsFinite(desired.Height))
                    SetCurrentWindowGeometryValue(HeightProperty, Math.Clamp(desired.Height + titleHeight, Math.Max(1, MinHeight), Math.Max(Math.Max(1, MinHeight), MaxHeight)));
            }
            finally { _isSyncingPlatformSize = false; }
            UpdatePlatformWindowSize();
        }
        finally { _isUpdatingSizeToContent = false; }
    }

    private void UpdatePlatformWindowSize()
    {
        if ((!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) || _platformWindow == null ||
            _isSyncingPlatformSize || WindowState != WindowState.Normal ||
            !double.IsFinite(Width) || !double.IsFinite(Height)) return;
        int width = Math.Max(1, (int)Math.Round(Math.Clamp(Width, MinWidth, Math.Max(MinWidth, MaxWidth)) * _dpiScale));
        int height = Math.Max(1, (int)Math.Round(Math.Clamp(Height, MinHeight, Math.Max(MinHeight, MaxHeight)) * _dpiScale));
        if (width != _platformWindow.GetWidth() || height != _platformWindow.GetHeight())
            _platformWindow.Resize(width, height);
    }

    internal static int GetMacOSResizeEdge(Point point, Size size)
    {
        const double border = 6;
        if (point.X < 0 || point.Y < 0 || point.X >= size.Width || point.Y >= size.Height) return 0;
        int horizontal = point.X < border ? 4 : point.X >= size.Width - border ? 8 : 0;
        int vertical = point.Y < border ? 1 : point.Y >= size.Height - border ? 2 : 0;
        return horizontal | vertical;
    }

    private bool TryHandleMacOSWindowChrome(MouseButton button, Point point, int clickCount)
    {
        _pendingMacOSTitleBarDoubleClick = false;
        if (!OperatingSystem.IsMacOS() || _platformWindow == null || button != MouseButton.Left ||
            !IsEnabled || (TitleBarStyle != WindowTitleBarStyle.Custom && WindowStyle != WindowStyle.None && !UsesExtendedMacOSTitleBar) ||
            OverlayLayer.HasLightDismissPopups || ActiveExternalPopups.Count > 0) return false;

        if (WindowState == WindowState.Normal && ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip)
        {
            int edge = GetMacOSResizeEdge(point, new Size(Width, Height));
            if (edge != 0)
            {
                UIElement.ForceReleaseMouseCapture();
                if (_platformWindow.BeginResizeDrag(edge)) return true;
            }
        }
        if (WindowState == WindowState.FullScreen ||
            ComputeNcHitTestFromClientDip(point.X, point.Y, WindowState == WindowState.Maximized) != HTCAPTION)
            return false;
        if (clickCount == 2)
        {
            // Match AppKit's release-time gesture. The native side reads the
            // user's live preference and publishes any resulting window state.
            _pendingMacOSTitleBarDoubleClick = true;
            return true;
        }
        DragMove();
        return true;
    }

    private bool TryCompleteMacOSTitleBarDoubleClick(MouseButton button, Point point)
    {
        if (button != MouseButton.Left || !_pendingMacOSTitleBarDoubleClick) return false;
        _pendingMacOSTitleBarDoubleClick = false;
        if (IsEnabled && _platformWindow != null && WindowState != WindowState.FullScreen &&
            point.X >= 0 && point.X < Width && point.Y >= 0 && point.Y < Height &&
            (TitleBarStyle == WindowTitleBarStyle.Custom || WindowStyle == WindowStyle.None || UsesExtendedMacOSTitleBar) &&
            !OverlayLayer.HasLightDismissPopups && ActiveExternalPopups.Count == 0 &&
            ComputeNcHitTestFromClientDip(point.X, point.Y, WindowState == WindowState.Maximized) == HTCAPTION)
            _platformWindow.PerformTitleBarDoubleClick();
        return true;
    }

    /// <summary>
    /// Handles platform events from the native platform library (Linux/Android).
    /// Maps cross-platform events to the same internal handlers used by WndProc on Windows.
    /// </summary>
    internal void HandleExternalPopupPlatformEvent(PlatformEvent evt)
    {
        // Grabbing xdg_popups receive keyboard focus themselves.  Keyboard
        // focus in Jalium remains a managed element in the owning Window, so
        // forward only text/key composition events through the owner's normal
        // dispatcher instead of duplicating focus state in PopupWindow.
        switch (evt.Type)
        {
            case PlatformEventType.KeyDown:
            case PlatformEventType.KeyUp:
            case PlatformEventType.CharInput:
            case PlatformEventType.CompositionStart:
            case PlatformEventType.CompositionUpdate:
            case PlatformEventType.CompositionEnd:
            case PlatformEventType.DeleteSurroundingText:
            case PlatformEventType.ImeTextRequest:
            case PlatformEventType.ImeGeometryRequest:
            case PlatformEventType.TextServicesRequest:
                OnPlatformEvent(evt);
                break;
        }
    }

    /// <summary>
    /// Returns whether a client-local point belongs to the draggable caption
    /// portion of the custom title bar (not its commands or caption buttons).
    /// </summary>
    internal bool IsSystemMenuCaptionPoint(Point clientPosition)
    {
        return HasSystemMenu &&
               ComputeNcHitTestFromClientDip(
                   clientPosition.X,
                   clientPosition.Y,
                   WindowState == WindowState.Maximized) == HTCAPTION;
    }

    /// <summary>
    /// Shows the platform window menu from an input event. Keeping this in the
    /// mouse-up dispatch preserves the Wayland input serial required by
    /// xdg_toplevel.show_window_menu.
    /// </summary>
    private bool TryShowSystemMenuAtClient(Point clientPosition)
    {
        if (!CanShowPlatformSystemMenu || !IsSystemMenuCaptionPoint(clientPosition))
        {
            return false;
        }

        return ShowPlatformOrFallbackSystemMenu(clientPosition);
    }

    /// <summary>
    /// Shows the platform window menu for the WPF-compatible public API, whose
    /// position is expressed in physical screen coordinates.
    /// </summary>
    internal bool TryShowSystemMenuAtScreen(Point screenLocation)
    {
        if (!CanShowPlatformSystemMenu)
        {
            return false;
        }

        if (!_platformWindow!.TryGetClientOrigin(out int originX, out int originY)) return false;
        double scale = _dpiScale > 0 && double.IsFinite(_dpiScale) ? _dpiScale : 1.0;
        var clientPosition = new Point(
            (screenLocation.X - originX) / scale,
            (screenLocation.Y - originY) / scale);
        return ShowPlatformOrFallbackSystemMenu(clientPosition);
    }

    private bool CanShowPlatformSystemMenu =>
        (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && _platformWindow != null &&
        Handle != nint.Zero && HasSystemMenu && IsEnabled && Visibility == Visibility.Visible &&
        !_isClosing && !_managedTeardownStarted;

    private bool ShowPlatformOrFallbackSystemMenu(Point clientPosition)
    {
        if (!CanShowPlatformSystemMenu)
            return false;

        double scale = _dpiScale > 0 && double.IsFinite(_dpiScale) ? _dpiScale : 1.0;
        int physicalX = ToSystemMenuPhysicalPixel(clientPosition.X, scale);
        int physicalY = ToSystemMenuPhysicalPixel(clientPosition.Y, scale);
        if (_platformWindow!.ShowSystemMenu(physicalX, physicalY))
            return true;
        if (OperatingSystem.IsMacOS()) return false;

        ShowFallbackSystemMenu(clientPosition);
        return true;
    }

    private static int ToSystemMenuPhysicalPixel(double value, double scale)
    {
        double physical = value * scale;
        if (!double.IsFinite(physical))
            return 0;
        if (physical >= int.MaxValue)
            return int.MaxValue;
        if (physical <= int.MinValue)
            return int.MinValue;
        return (int)Math.Round(physical);
    }

    private void ShowFallbackSystemMenu(Point clientPosition)
    {
        var previousFocus = Keyboard.FocusedElement as UIElement;
        _fallbackSystemMenu?.CloseImmediately();
        var menu = CreateFallbackSystemMenu();

        _fallbackSystemMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_fallbackSystemMenu, menu))
                _fallbackSystemMenu = null;
            if (previousFocus != null)
                Dispatcher.BeginInvokeCritical(() =>
                {
                    if (!_isClosing && !_managedTeardownStarted && IsLinuxInputTargetValid(previousFocus))
                        previousFocus.Focus();
                });
        };
        menu.Open(clientPosition);
        Dispatcher.BeginInvokeCritical(() =>
        {
            if (!ReferenceEquals(_fallbackSystemMenu, menu) || !menu.IsOpen) return;
            foreach (var item in menu.Items.OfType<MenuItem>())
                if (item.IsEnabled && item.IsVisible && item.Focus()) break;
        });
    }

    private ContextMenu CreateFallbackSystemMenu()
    {
        bool isMaximized = WindowState == WindowState.Maximized;
        bool isMinimized = WindowState == WindowState.Minimized;
        bool canMaximize = (ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip) &&
            IsLinuxCapabilityAvailable(PlatformWindowCapabilities.Maximize);
        bool canMinimize = ResizeMode != ResizeMode.NoResize &&
            IsLinuxCapabilityAvailable(PlatformWindowCapabilities.Minimize);

        var menu = new ContextMenu
        {
            PlacementTarget = this,
            StaysOpen = false
        };

        var restore = new MenuItem { Header = "Restore", IsEnabled = WindowState != WindowState.Normal };
        restore.Click += (_, _) => SetCurrentValue(WindowStateProperty, WindowState.Normal);
        menu.Items.Add(restore);

        AddLinuxSystemMenuKeyboardOperations(menu);

        var minimize = new MenuItem { Header = "Minimize", IsEnabled = canMinimize && !isMinimized };
        minimize.Click += (_, _) => SetCurrentValue(WindowStateProperty, WindowState.Minimized);
        menu.Items.Add(minimize);

        var maximize = new MenuItem { Header = "Maximize", IsEnabled = canMaximize && !isMaximized && WindowState != WindowState.FullScreen };
        maximize.Click += (_, _) => SetCurrentValue(WindowStateProperty, WindowState.Maximized);
        menu.Items.Add(maximize);

        var close = new MenuItem { Header = "Close", IsEnabled = IsLinuxCapabilityAvailable(PlatformWindowCapabilities.Close) };
        close.Click += (_, _) => Close();
        menu.Items.Add(close);

        return menu;
    }

    private long _lastAndroidPointingRefreshTick;

    private void OnPlatformEvent(PlatformEvent evt)
    {
        if (OperatingSystem.IsAndroid() && evt.Type is
            (PlatformEventType.MouseMove or PlatformEventType.MouseDown or
             PlatformEventType.PointerMove or PlatformEventType.PointerDown))
        {
            var now = Environment.TickCount64;
            if (now - _lastAndroidPointingRefreshTick >= 1000)
            {
                _lastAndroidPointingRefreshTick = now;
                Jalium.UI.Styling.CssMediaQuery.RefreshPointingDevices();
            }
        }
        switch (evt.Type)
        {
            case PlatformEventType.CloseRequested:
                Close();
                break;

            case PlatformEventType.Destroyed:
                if (OperatingSystem.IsMacOS() && IsMacOSPopupHost && _macOSHostedPopup?.IsMacOSExternalHostCurrent(this) == true)
                {
                    _macOSPopupNativeDestroyed = true;
                    _macOSHostedPopup.SetCurrentValue(Popup.IsOpenProperty, false);
                    break;
                }
                _pendingMacOSTitleBarDoubleClick = false;
                DisableLinuxImeContext(force: true);
                if (OperatingSystem.IsLinux())
                    Controls.Automation.AtSpi.AtSpiAccessibilityBridge.NotifyWindowDestroyed(this);
                _isClosing = true;
                CompleteManagedTeardown(nativeHandle: Handle, nativeDestroyed: true);
                break;

            case PlatformEventType.Resize:
                if (OperatingSystem.IsLinux())
                    _focusVisibilityPending = true;
                if ((OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) && evt.IsUserInitiatedResize)
                    SetCurrentWindowGeometryValue(SizeToContentProperty, SizeToContent.Manual);
                OnSizeChanged(evt.Width, evt.Height);
                break;

            case PlatformEventType.PointingDevicesChanged:
                Jalium.UI.Styling.CssMediaQuery.RefreshPointingDevices();
                break;

            case PlatformEventType.MouseCancel:
                _inputDispatcher.HandleMouseCancel();
                break;

            case PlatformEventType.ScrollBarSettingsChanged:
                MacOSScrollBarSettings.Refresh(this);
                if (OperatingSystem.IsMacOS())
                {
                    if (!IsCloseRequestedForPlatformTermination && !_managedTeardownStarted)
                        RaisePlatformSystemSettingsChanged();
                }
                break;

            case PlatformEventType.DecorationsChanged:
                RefreshLinuxWindowChrome();
                break;

            case PlatformEventType.CapabilitiesChanged:
                RefreshLinuxWindowCapabilities();
                RefreshLinuxWindowChrome();
                break;

            case PlatformEventType.RenderingAvailabilityChanged:
                RefreshLinuxRenderingAvailability();
                break;

            case PlatformEventType.ResizeConstraintsChanged:
                RefreshLinuxResizeConstraints();
                break;

            case PlatformEventType.Paint:
                RenderFrame();
                break;

            case PlatformEventType.Activate:
            case PlatformEventType.FocusGained:
                if (OperatingSystem.IsMacOS() && evt.Type == PlatformEventType.FocusGained)
                {
                    if (IsActive && _macOSResponderFocusRestore == null)
                    {
                        RestorePlatformKeyboardFocus();
                        _inputDispatcher.HandleSetFocus();
                    }
                    UpdateInputMethodAssociation();
                    break;
                }
                if (OperatingSystem.IsMacOS())
                {
                    HandleMacOSPlatformActivation(active: true);
                    break;
                }
                if (OperatingSystem.IsLinux()) RestorePlatformKeyboardFocus();
                if (OperatingSystem.IsLinux()) _inputDispatcher.HandleSetFocus();
                Jalium.UI.Styling.CssMediaQuery.RefreshPointingDevices();
                if (!IsActive)
                {
                    SetIsActive(true);
                    OnActivated(EventArgs.Empty);
                }
                Application.Current?.SetPlatformActivationState(true);
                if (OperatingSystem.IsMacOS()) UpdateInputMethodAssociation();
                if (OperatingSystem.IsLinux())
                {
                    Controls.Automation.AtSpi.AtSpiAccessibilityBridge.NotifyWindowActivated(this, active: true);
                    UpdateLinuxImeContext();
                }
                break;

            case PlatformEventType.Deactivate:
            case PlatformEventType.FocusLost:
                _pendingMacOSTitleBarDoubleClick = false;
                if (OperatingSystem.IsMacOS() && evt.Type == PlatformEventType.FocusLost)
                {
                    _inputDispatcher.ClearMousePressedChain();
                    break;
                }
                if (OperatingSystem.IsMacOS())
                {
                    HandleMacOSPlatformActivation(active: false);
                    break;
                }
                DisableLinuxImeContext(force: true);
                if (IsActive)
                {
                    SetIsActive(false);
                    OnDeactivated(EventArgs.Empty);
                }
                Application.Current?.SetPlatformActivationState(false);
                if (OperatingSystem.IsLinux())
                    Controls.Automation.AtSpi.AtSpiAccessibilityBridge.NotifyWindowActivated(this, active: false);
                _inputDispatcher.HandleWindowDeactivated(nint.Zero, clearKeyboardFocus: false);
                break;

            case PlatformEventType.ResponderFocusGained:
            case PlatformEventType.ResponderFocusLost:
                if (OperatingSystem.IsMacOS())
                    HandleMacOSResponderFocusChanged(evt.Type == PlatformEventType.ResponderFocusGained);
                break;

            case PlatformEventType.MouseMove:
            {
                var position = new Point(evt.MouseX / _dpiScale, evt.MouseY / _dpiScale);
                var modifiers = MapPhysicalPlatformModifiers(evt.Modifiers);
                _inputDispatcher.HandleMouseMove(position, GetPlatformMouseButtons(evt), modifiers, Environment.TickCount);
                break;
            }

            case PlatformEventType.MouseDown:
            {
                var position = new Point(evt.MouseX / _dpiScale, evt.MouseY / _dpiScale);
                var button = MapPlatformMouseButton(evt.Button);
                var modifiers = MapPhysicalPlatformModifiers(evt.Modifiers);
                var buttons = GetPlatformMouseButtons(evt).WithButton(button, MouseButtonState.Pressed);
                if (TryHandleMacOSWindowChrome(button, position, evt.ClickCount) ||
                    TryHandleLinuxWindowChrome(button, position, evt.ClickCount))
                    break;
                _macOSTextMenuConsumedPointer = false;
                long precedingPressEpoch = Mouse.PressEpoch;
                long precedingWindowPressEpoch = _inputDispatcher.MousePressEpoch;
                try { _inputDispatcher.HandleMouseDown(button, position, buttons, modifiers, evt.ClickCount, Environment.TickCount); }
                finally { CompleteMacOSTextMenuPointer(button, precedingPressEpoch, precedingWindowPressEpoch); }
                break;
            }

            case PlatformEventType.MouseUp:
            {
                var position = new Point(evt.MouseX / _dpiScale, evt.MouseY / _dpiScale);
                var button = MapPlatformMouseButton(evt.Button);
                var modifiers = MapPhysicalPlatformModifiers(evt.Modifiers);
                if (TryCompleteMacOSTitleBarDoubleClick(button, position)) break;
                _inputDispatcher.HandleMouseUp(button, position, GetPlatformMouseButtons(evt).WithButton(button, MouseButtonState.Released), modifiers, Environment.TickCount);
                break;
            }

            case PlatformEventType.MouseWheel:
            {
                var position = new Point(evt.MouseX / _dpiScale, evt.MouseY / _dpiScale);
                var modifiers = MapPhysicalPlatformModifiers(evt.Modifiers);
                _inputDispatcher.HandleMouseWheel(position, evt.WheelDeltaX * 120.0, evt.WheelDeltaY * 120.0,
                    evt.WheelHasPreciseScrollingDeltas, GetPlatformMouseButtons(evt), modifiers, Environment.TickCount,
                    evt.WheelPhase, evt.WheelMomentumPhase);
                break;
            }

            case PlatformEventType.KeyDown:
            {
                if (OperatingSystem.IsLinux()) _linuxSuppressHandledSpace = false;
                Key key = KeyInterop.KeyFromVirtualKey(evt.KeyCode);
                var modifiers = MapPlatformModifiers(evt.Modifiers);
                bool isRepeat = evt.IsRepeat != 0;
                var physicalModifiers = MapPhysicalPlatformModifiers(evt.Modifiers);
                int timestamp = Environment.TickCount;
                Window inputOwner = OperatingSystem.IsMacOS() ? MacOSInputOwner : this;
                var keyboardPacketLifetime = OperatingSystem.IsMacOS() ? BeginMacOSKeyboardInput() : null;
                UIElement? ResolveCommandTarget() => GetTextInputTarget() ??
                    (Keyboard.FocusedElement == null && inputOwner.IsMacOSInputTargetValid(inputOwner) ? inputOwner : null);
                var commandTarget = OperatingSystem.IsMacOS() ? ResolveCommandTarget() : null;
                var commandFocus = Keyboard.FocusedElement;
                var commandDialog = inputOwner.ActiveContentDialog;
                UIElement commandScope = commandDialog ?? (UIElement)inputOwner;
                var commandPlatform = _platformWindow;
                nint commandHandle = Handle;
                int commandGeneration = Volatile.Read(ref _renderLifecycleGeneration);
                int commandActivationGeneration = _macOSActivationGeneration;
                int commandNativeActivationGeneration = _macOSNativeActivationGeneration;
                int commandResponderFocusEpoch = _macOSResponderFocusEpoch;
                bool IsCommandTargetCurrent() => keyboardPacketLifetime?.Invoke() != false && commandTarget != null &&
                    IsEnabled && Visibility == Visibility.Visible &&
                    ReferenceEquals(commandTarget, ResolveCommandTarget()) &&
                    ReferenceEquals(commandScope, inputOwner.ActiveContentDialog ?? (UIElement)inputOwner) &&
                    ReferenceEquals(commandFocus, Keyboard.FocusedElement) &&
                    !_isClosing && !_managedTeardownStarted && IsMacOSPopupHostCurrent &&
                    commandGeneration == Volatile.Read(ref _renderLifecycleGeneration) &&
                    commandActivationGeneration == _macOSActivationGeneration &&
                    commandNativeActivationGeneration == _macOSNativeActivationGeneration &&
                    commandResponderFocusEpoch == _macOSResponderFocusEpoch &&
                    ReferenceEquals(commandPlatform, _platformWindow) && commandHandle == Handle;
                bool handled = _inputDispatcher.HandlePlatformKeyDown(key, modifiers, isRepeat, timestamp,
                    physicalModifiers, keyboardPacketLifetime);
                // X11/Wayland can emit a character after a consumed Space
                // command, before queued menu focus has moved off the editor.
                if (OperatingSystem.IsLinux()) _linuxSuppressHandledSpace = handled && key == Key.Space;
                // AppKit edit actions also arrive as key events. Let custom
                // routed commands handle them after the control's own handlers.
                if (!handled && IsCommandTargetCurrent())
                {
                    var commandArgs = new KeyEventArgs(UIElement.KeyDownEvent, key, modifiers, true, isRepeat, timestamp)
                    { PhysicalModifiers = physicalModifiers, Source = commandTarget };
                    commandArgs.SetOriginalSource(commandTarget);
                    CommandManager.ProcessInput(commandTarget!, commandArgs, IsCommandTargetCurrent,
                        commandScope, commandRouteScope: commandDialog);
                }
                break;
            }

            case PlatformEventType.KeyUp:
            {
                Key key = KeyInterop.KeyFromVirtualKey(evt.KeyCode);
                if (OperatingSystem.IsLinux() && key == Key.Space) _linuxSuppressHandledSpace = false;
                var modifiers = MapPlatformModifiers(evt.Modifiers);
                _inputDispatcher.HandlePlatformKeyUp(key, modifiers, Environment.TickCount,
                    MapPhysicalPlatformModifiers(evt.Modifiers));
                break;
            }

            case PlatformEventType.CharInput:
            {
                if (OperatingSystem.IsLinux())
                {
                    bool suppress = _linuxSuppressHandledSpace && evt.Codepoint == 0x20;
                    _linuxSuppressHandledSpace = false;
                    if (suppress) break;
                }
                string? text = NativePlatformWindow.CodepointToText(evt.Codepoint);
                if (text != null)
                    _inputDispatcher.HandleCharInput(text, Environment.TickCount);
                break;
            }

            case PlatformEventType.CompositionStart:
                if (OperatingSystem.IsMacOS())
                {
                    BeginMacOSKeyboardInput();
                    if (!TryGetImeTarget(out _, out _)) break;
                }
                if (OperatingSystem.IsLinux() && !TryGetImeTarget(out _, out _)) break;
                if (!InputMethod.IsComposing)
                    InputMethod.StartComposition();
                break;

            case PlatformEventType.CompositionUpdate:
            {
                var compositionUpdateLifetime = OperatingSystem.IsMacOS() ? BeginMacOSKeyboardInput() : null;
                if (OperatingSystem.IsMacOS() && !TryGetImeTarget(out _, out _)) break;
                Func<bool>? linuxUpdateLifetime = null;
                if (OperatingSystem.IsLinux())
                {
                    if (!TryGetImeTarget(out UIElement? target, out _) || target == null) break;
                    linuxUpdateLifetime = CaptureLinuxImeInputLifetime(target);
                }
                if (!InputMethod.IsComposing)
                    InputMethod.StartComposition();
                if (compositionUpdateLifetime?.Invoke() == false) break;
                if (linuxUpdateLifetime?.Invoke() == false || OperatingSystem.IsLinux() && !InputMethod.IsComposing) break;
                InputMethod.UpdateComposition(
                    evt.CompositionText ?? string.Empty,
                    Math.Max(0, evt.CompositionCursor));
                break;
            }

            case PlatformEventType.CompositionEnd:
            {
                var compositionEndLifetime = OperatingSystem.IsMacOS() ? BeginMacOSKeyboardInput() : null;
                if (OperatingSystem.IsMacOS() && InputMethod.CurrentTarget is UIElement composingTarget &&
                    !IsMacOSInputTargetValid(composingTarget)) break;
                string result = evt.CompositionText ?? string.Empty;
                UIElement? commitTarget = null;
                Func<bool>? linuxCommitLifetime = null;
                if (OperatingSystem.IsLinux())
                {
                    if (TryGetImeTarget(out commitTarget, out _) && commitTarget != null &&
                        (!InputMethod.IsComposing || ReferenceEquals(InputMethod.CurrentTarget, commitTarget)))
                        linuxCommitLifetime = CaptureLinuxImeInputLifetime(commitTarget);
                    else linuxCommitLifetime = () => false;
                }
                if (OperatingSystem.IsMacOS() && result.Length != 0 &&
                    (!TryGetImeTarget(out commitTarget, out _) ||
                     (InputMethod.IsComposing && !ReferenceEquals(InputMethod.CurrentTarget, commitTarget)))) break;
                var commitLifetime = OperatingSystem.IsMacOS() && commitTarget != null
                    ? CaptureMacOSInputLifetime(commitTarget, textInput: true) : null;
                InputMethod.EndComposition(result.Length == 0 ? null : result);
                if (compositionEndLifetime?.Invoke() == false) break;
                // Composition-ended callbacks may move focus. Never send the
                // old editor's commit into the editor they just focused.
                if (result.Length != 0 && commitLifetime?.Invoke() != false && linuxCommitLifetime?.Invoke() != false &&
                    (!OperatingSystem.IsLinux() || !InputMethod.IsComposing) && (!OperatingSystem.IsMacOS() ||
                    (TryGetImeTarget(out UIElement? currentTarget, out _) && ReferenceEquals(currentTarget, commitTarget))))
                    _inputDispatcher.HandleCharInput(result, Environment.TickCount);
                break;
            }

            case PlatformEventType.DeleteSurroundingText:
                if (TryGetImeTarget(out _, out IImeSupport? deleteTarget) &&
                    deleteTarget!.DeleteImeSurroundingText(
                        evt.ImeDeleteBeforeUtf8ByteCount,
                        evt.ImeDeleteAfterUtf8ByteCount))
                {
                    RefreshLinuxImeContext();
                }
                break;

            case PlatformEventType.ImeTextRequest:
            {
                if (evt.ImeTextRequest is not { } request) break;
                var requestPacketLifetime = OperatingSystem.IsMacOS() ? BeginMacOSKeyboardInput() : null;
                if (TryGetImeTarget(out UIElement? requestTarget, out IImeSupport? textSupport))
                {
                    var requestTargetLifetime = OperatingSystem.IsMacOS()
                        ? CaptureMacOSInputLifetime(requestTarget!, textInput: true) : null;
                    Func<bool>? requestLifetime = OperatingSystem.IsMacOS()
                        ? () => requestPacketLifetime?.Invoke() != false && requestTargetLifetime?.Invoke() != false : null;
                    if (!textSupport!.TryGetImeSurroundingText(out ImeSurroundingTextSnapshot requestSnapshot) ||
                        !ImeTextEncoding.TryNormalizeUtf16Range(requestSnapshot.Text,
                            request.Start, request.Length, out int rangeStart, out int rangeLength)) break;
                    if (requestLifetime?.Invoke() == false) break;
                    if (request.Replace && InputMethod.IsComposing)
                    {
                        InputMethod.EndComposition();
                        // A composition callback can change focus or disable the
                        // editor. Recheck before applying text to the old target.
                        if (requestLifetime?.Invoke() == false || !TryGetImeTarget(out UIElement? currentTarget, out _) ||
                            !ReferenceEquals(currentTarget, requestTarget)) break;
                    }
                    if (request.Replace)
                    {
                        var preview = new TextCompositionEventArgs(UIElement.PreviewTextInputEvent,
                            request.Text, Environment.TickCount)
                        { ImeReplacementRange = (rangeStart, rangeLength) };
                        InputRoute.Raise(requestTarget!, preview, requestLifetime);
                        if (requestLifetime?.Invoke() == false) break;
                        if (preview.Handled) request.Applied = true;
                        else if (TryGetImeTarget(out UIElement? currentTarget, out _) &&
                            ReferenceEquals(currentTarget, requestTarget))
                        {
                            var input = new TextCompositionEventArgs(UIElement.TextInputEvent,
                                request.Text, Environment.TickCount)
                            { ImeReplacementRange = (rangeStart, rangeLength) };
                            InputRoute.Raise(requestTarget!, input, requestLifetime);
                            request.Applied = input.Handled;
                        }
                    }
                    else request.Applied = textSupport!.TrySetImeSelection(rangeStart, rangeLength);
                    _hasLastPlatformImeContext = false;
                    RefreshLinuxImeContext();
                }
                break;
            }

            case PlatformEventType.MacOSTablet:
                if (evt.MacOSTablet is { } tablet) HandleMacOSTablet(tablet);
                break;

            case PlatformEventType.MacOSGesture:
                if (evt.MacOSGesture is { } gesture) HandleMacOSGesture(gesture);
                break;

            case PlatformEventType.TextServicesRequest:
                if (evt.TextServicesRequest is { } textServicesRequest)
                    HandleMacOSTextServicesRequest(textServicesRequest);
                break;

            case PlatformEventType.ImeGeometryRequest:
                if (evt.ImeGeometryRequest is { } geometryRequest)
                    HandleMacOSImeGeometryRequest(geometryRequest);
                break;

            case PlatformEventType.DpiChanged:
            {
                var oldDpi = new DpiScale(_dpiScale, _dpiScale);
                _dpiScale = evt.DpiX / 96.0;
                FrameworkElement.LayoutDpiScale = _dpiScale;
                int physicalWidth = Math.Max(1, (int)Math.Round(Width * _dpiScale, MidpointRounding.AwayFromZero));
                int physicalHeight = Math.Max(1, (int)Math.Round(Height * _dpiScale, MidpointRounding.AwayFromZero));
                RenderTarget?.SetDpi((float)evt.DpiX, (float)evt.DpiY);
                TryResizeRenderTarget(physicalWidth, physicalHeight, "DpiChanged");
                UpdatePlatformSizeConstraints();
                if (OperatingSystem.IsMacOS() && _platformWindow != null)
                {
                    _platformWindow.GetPosition(out int x, out int y);
                    _isSyncingPosition = true;
                    try
                    {
                        SetCurrentWindowGeometryValue(LeftProperty, x / _dpiScale);
                        SetCurrentWindowGeometryValue(TopProperty, y / _dpiScale);
                    }
                    finally { _isSyncingPosition = false; }
                }
                RequestFullInvalidation();
                InvalidateMeasure();
                OnDpiChanged(new DpiChangedEventArgs(oldDpi, new DpiScale(_dpiScale, _dpiScale)));
                break;
            }

            case PlatformEventType.MonitorsChanged:
                SystemParameters.NotifyStaticPropertyChanged(null);
                if (IsCloseRequestedForPlatformTermination || _managedTeardownStarted)
                    break;
                RaisePlatformSystemSettingsChanged();
                UpdateRefreshRateForCurrentMonitor(force: true);
                break;

            case PlatformEventType.MouseLeave:
                _inputDispatcher.HandleMouseLeave();
                break;

            case PlatformEventType.Move:
            {
                _isSyncingPosition = true;
                try
                {
                    SetCurrentWindowGeometryValue(LeftProperty, evt.X / _dpiScale);
                    SetCurrentWindowGeometryValue(TopProperty, evt.Y / _dpiScale);
                }
                finally
                {
                    _isSyncingPosition = false;
                }
                OnLocationChanged(EventArgs.Empty);
                UpdateRefreshRateForCurrentMonitor(force: false);
                break;
            }

            case PlatformEventType.StateChanged:
            {
                _isSyncingWindowState = true;
                try
                {
                    var newState = MapPlatformWindowState(evt.NewState);
                    if (WindowState != newState)
                    {
                        SetCurrentValue(WindowStateProperty, newState);
                    }
                }
                finally
                {
                    _isSyncingWindowState = false;
                }
                break;
            }

            case PlatformEventType.PointerCancel:
            {
                long eventTimeMillis = ResolvePointerEventTimeMillis(evt);
                var pointerData = BuildPointerInputData(evt, eventTimeMillis);
                _inputDispatcher.HandlePointerCancel(
                    pointerData, ToPointerInputTimestamp(eventTimeMillis));
                break;
            }

            case PlatformEventType.AppPause:
                CompositionTarget.SuspendRendering();
                CancelDeferredRender();
                _renderRecoveryRetryTimer?.Stop();
                (Keyboard.FocusedElement as Styling.ICssCaretAnimationHost)?.OnCssCaretAnimationChanged();
                break;

            case PlatformEventType.AppResume:
                CompositionTarget.ResumeRendering();
                (Keyboard.FocusedElement as Styling.ICssCaretAnimationHost)?.OnCssCaretAnimationChanged();
                Jalium.UI.Styling.CssMediaQuery.RefreshPointingDevices();
                RequestFullInvalidation();
                InvalidateWindow();
                break;

            case PlatformEventType.AppDestroy:
                Application.Current?.Shutdown();
                break;

            case PlatformEventType.LowMemory:
                if (OperatingSystem.IsAndroid())
                {
                    _androidDeviceRetentionBlockedUntil = Environment.TickCount64 + AndroidLowMemoryCooldownMs;
                    DiscardDetachedAndroidTarget();
                }
                // Android dispatches trim notifications on the Jalium UI
                // thread. Release reproducible brush/bitmap uploads and the
                // native masks and composites together, between frames.
                if (OperatingSystem.IsAndroid() && !_rtActive)
                {
                    if (RenderTarget is not { IsDrawing: true })
                    {
                        _drawingContext?.ClearCache();
                        ReclaimIdleBackendResources(Environment.TickCount64, idleTimeoutMs: 0);
                    }
                    break;
                }
                // FIX: _drawingContext caches are render-thread-owned while _rtActive
                // (PresentCaptureOnRenderThread reads/writes them); draining first
                // avoids a two-thread Dictionary mutation + native bitmap use-after-free.
                // FIX #5 consistency: honor a failed park — skip the trim rather
                // than mutate caches under an in-flight present (same contract as
                // resize/recovery/SIZEMOVE callers).
                if (_rtActive)
                {
                    if (RequestRenderThreadIdle())
                    {
                        _drawingContext?.ClearBitmapCache();
                    }
                    ResumeRenderThread();
                }
                else
                {
                    _drawingContext?.ClearBitmapCache();
                }
                break;

            case PlatformEventType.SafeAreaChanged:
            {
                // Convert physical pixel insets to DIPs
                var insets = new Thickness(
                    evt.SafeAreaLeft / _dpiScale,
                    evt.SafeAreaTop / _dpiScale,
                    evt.SafeAreaRight / _dpiScale,
                    evt.SafeAreaBottom / _dpiScale);
                UpdateSafeAreaInsets(insets);
                break;
            }

            case PlatformEventType.KeyboardChanged:
            {
                bool visible = evt.KeyboardVisible != 0;
                double heightDip = evt.KeyboardHeightPx / _dpiScale;
                if (_softKeyboardVisible != visible || _softKeyboardHeight != heightDip)
                {
                    _softKeyboardVisible = visible;
                    _softKeyboardHeight = heightDip;
                    SoftKeyboardVisibilityChanged?.Invoke(this, EventArgs.Empty);
                    InvalidateMeasure();

                    // A ScrollViewer may shrink without re-arranging its child.
                    // Re-evaluate the current focus after the window layout,
                    // even when the editor itself receives no LayoutUpdated.
                    _focusVisibilityPending = visible;
                }
                break;
            }

            case PlatformEventType.OrientationChanged:
            {
                var newOrientation = (DeviceOrientation)evt.Orientation;
                if (_deviceOrientation != newOrientation)
                {
                    _deviceOrientation = newOrientation;
                    OrientationChanged?.Invoke(this, EventArgs.Empty);
                }
                break;
            }

            case PlatformEventType.DragEnter:
            case PlatformEventType.DragOver:
            case PlatformEventType.DragLeave:
            case PlatformEventType.Drop:
            case PlatformEventType.DragFinished:
                NativeDropTarget.ProcessEvent(this, evt);
                break;

            case PlatformEventType.Quit:
                Application.Current?.Shutdown();
                break;

            case PlatformEventType.PointerDown:
            case PlatformEventType.PointerUp:
            case PlatformEventType.PointerMove:
            {
                long eventTimeMillis = ResolvePointerEventTimeMillis(evt);
                var pointerData = BuildPointerInputData(evt, eventTimeMillis);
                bool isDown = evt.Type == PlatformEventType.PointerDown;
                bool isUp = evt.Type == PlatformEventType.PointerUp;
                _inputDispatcher.HandlePointerInput(
                    pointerData, isDown, isUp,
                    ToPointerInputTimestamp(eventTimeMillis));
                break;
            }
        }
    }

    /// <summary>
    /// Stops all rendering against the current Android Surface and releases
    /// every reference to it before SurfaceHolder.surfaceDestroyed returns.
    /// Must run synchronously on the Jalium UI dispatcher.
    /// </summary>
    internal bool DetachAndroidSurface(bool allowDeviceReuse = false)
    {
        if (!PlatformFactory.IsAndroid)
        {
            return true;
        }

        try
        {
            _dispatcher?.VerifyAccess();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AndroidSurface] Detach dispatcher check failed: {ex.Message}");
            return false;
        }

        lock (_renderLifecycleGate)
        {
            _androidSurfaceAvailable = false;
            unchecked { _renderLifecycleGeneration++; }
        }

        UpdateRenderableRegistration();
        CancelDeferredRender();
        _renderRecoveryRetryTimer?.Stop();
        _hasPendingResize = false;
        ClearPendingRenderThreadCapture();

        // Android currently renders inline, but retain a hard join boundary in
        // case a platform render worker is enabled later.  Returning while that
        // worker is still in Present would violate SurfaceHolder.Callback's
        // ownership contract.
        if (!StopRenderThread())
        {
            if (_renderThread is not { } stalledRenderThread ||
                stalledRenderThread == Thread.CurrentThread)
            {
                return false;
            }

            try
            {
                stalledRenderThread.Join();
                _ = Interlocked.CompareExchange(ref _renderThread, null, stalledRenderThread);
                ClearPendingRenderThreadCapture();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AndroidSurface] Render worker drain failed: {ex.Message}");
                return false;
            }
        }

        bool detached = true;
        try
        {
            // Retained backend handles must be retired while the old target is
            // still alive; the drawing context is then closed before RT.Dispose.
            Visual.ReleaseRetainedLayersRecursive(this);
        }
        catch (Exception ex)
        {
            detached = false;
            Debug.WriteLine($"[AndroidSurface] Retained resource release failed: {ex.Message}");
        }

        // A replacement surface gets its own drawing context. Release brush
        // rasters and font handles before disposing the old native target.
        try { ReleaseDrawingContextBeforeRenderTargetDisposal(clearAllCaches: true); }
        catch (Exception ex)
        {
            detached = false;
            Debug.WriteLine($"[AndroidSurface] Drawing context release failed: {ex.Message}");
        }

        try { StopFramePacer(); }
        catch (Exception ex)
        {
            detached = false;
            Debug.WriteLine($"[AndroidSurface] Frame pacer stop failed: {ex.Message}");
        }

        try { StopExternalPresentPacing(); }
        catch (Exception ex)
        {
            detached = false;
            Debug.WriteLine($"[AndroidSurface] Present pacing stop failed: {ex.Message}");
        }

        var renderTarget = RenderTarget;
        RenderTarget = null;
        try
        {
            if (!allowDeviceReuse || renderTarget != null)
                DiscardDetachedAndroidTarget();
            if (renderTarget != null &&
                (!allowDeviceReuse || !detached || !TryRetainAndroidDevice(renderTarget)))
            {
                renderTarget.Dispose();
            }
        }
        catch (Exception ex)
        {
            // Retain the failed target so a later lifecycle retry cannot report
            // success merely because the first attempt dropped the only handle.
            RenderTarget = renderTarget;
            detached = false;
            Debug.WriteLine($"[AndroidSurface] RenderTarget disposal failed: {ex.Message}");
        }

        // Only a fully drained render worker and successful resource teardown
        // authorizes AndroidActivityBridge to release the ANativeWindow ref.
        return detached && (_renderThread == null || !_renderThread.IsAlive);
    }

    private bool TryRetainAndroidDevice(RenderTarget target)
    {
        if (_isClosing || _managedTeardownStarted ||
            Environment.TickCount64 < _androidDeviceRetentionBlockedUntil)
            return false;

        try
        {
            if (!target.TryDetachAndroidSurface())
                return false;

            // Native detach releases the surface, images and frame buffers.
            // Keep one device and its compiled pipelines with the live Window.
            // LowMemory and teardown dispose it without a background timer.
            _detachedAndroidTarget = target;
            return true;
        }
        catch (Exception ex)
        {
            // The caller disposes the original target synchronously.
            Debug.WriteLine($"[AndroidSurface] Device retention unavailable: {ex.Message}");
            return false;
        }
    }

    private void DiscardDetachedAndroidTarget()
    {
        try { TakeDetachedAndroidTarget()?.Dispose(); }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AndroidSurface] Detached device cleanup failed: {ex.Message}");
        }
    }

    private RenderTarget? TakeDetachedAndroidTarget()
    {
        var target = _detachedAndroidTarget;
        _detachedAndroidTarget = null;
        return target;
    }

    /// <summary>
    /// Marks a replacement Android Surface usable before the native RESIZE event
    /// attempts to create its render target.
    /// </summary>
    internal void PrepareAndroidSurfaceAttach()
    {
        if (!PlatformFactory.IsAndroid)
        {
            return;
        }

        _dispatcher?.VerifyAccess();
        lock (_renderLifecycleGate)
        {
            _androidSurfaceAvailable = true;
            unchecked { _renderLifecycleGeneration++; }
        }
    }

    /// <summary>
    /// Recreates any target that the native resize callback could not create and
    /// schedules a full repaint on the replacement Android Surface.
    /// </summary>
    internal void CompleteAndroidSurfaceAttach()
    {
        if (!PlatformFactory.IsAndroid || !_androidSurfaceAvailable || Handle == nint.Zero)
        {
            return;
        }

        _dispatcher?.VerifyAccess();
        UpdateRenderableRegistration();
        try
        {
            EnsureRenderTarget();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AndroidSurface] RenderTarget recreation failed: {ex.Message}");
            ScheduleRenderRecoveryRetry();
        }

        RequestFullInvalidation();
        InvalidateMeasure();
        InvalidateWindow();
    }

    private static MouseButton MapPlatformMouseButton(int button) => button switch
    {
        0 => MouseButton.Left,
        1 => MouseButton.Right,
        2 => MouseButton.Middle,
        3 => MouseButton.XButton1,
        4 => MouseButton.XButton2,
        _ => MouseButton.Left,
    };

    private static MouseButtonStates GetPlatformMouseButtons(PlatformEvent evt) => evt.HasMouseButtonStates
        ? new MouseButtonStates
        {
            Left = (evt.MouseButtons & 1) != 0 ? MouseButtonState.Pressed : MouseButtonState.Released,
            Right = (evt.MouseButtons & 2) != 0 ? MouseButtonState.Pressed : MouseButtonState.Released,
            Middle = (evt.MouseButtons & 4) != 0 ? MouseButtonState.Pressed : MouseButtonState.Released,
            XButton1 = (evt.MouseButtons & 8) != 0 ? MouseButtonState.Pressed : MouseButtonState.Released,
            XButton2 = (evt.MouseButtons & 16) != 0 ? MouseButtonState.Pressed : MouseButtonState.Released,
        }
        : new MouseButtonStates { Left = Mouse.LeftButton, Right = Mouse.RightButton,
            Middle = Mouse.MiddleButton, XButton1 = Mouse.XButton1, XButton2 = Mouse.XButton2 };

    private static ModifierKeys MapPlatformModifiers(int modifiers)
    {
        var result = ModifierKeys.None;
        if ((modifiers & 0x01) != 0) result |= ModifierKeys.Shift;
        if ((modifiers & 0x02) != 0) result |= ModifierKeys.Control;
        if ((modifiers & 0x04) != 0) result |= ModifierKeys.Alt;
        // Jalium's cross-platform command gestures use Control. AppKit's
        // Command key must drive the same copy/paste/select-all gestures. When
        // physical Control is also held, retain Meta as an additional modifier
        // so a plain primary-command gesture cannot swallow that combination.
        if ((modifiers & 0x08) != 0)
            result |= OperatingSystem.IsMacOS() && (modifiers & 0x02) == 0
                ? ModifierKeys.Control : ModifierKeys.Windows;
        return result;
    }

    private static ModifierKeys MapPhysicalPlatformModifiers(int modifiers)
    {
        var result = ModifierKeys.None;
        if ((modifiers & 0x01) != 0) result |= ModifierKeys.Shift;
        if ((modifiers & 0x02) != 0) result |= ModifierKeys.Control;
        if ((modifiers & 0x04) != 0) result |= ModifierKeys.Alt;
        if ((modifiers & 0x08) != 0) result |= ModifierKeys.Windows;
        return result;
    }

    internal PointerInputData BuildPointerInputData(PlatformEvent evt)
        => BuildPointerInputData(evt, ResolvePointerEventTimeMillis(evt));

    private PointerInputData BuildPointerInputData(
        PlatformEvent evt, long eventTimeMillis)
    {
        const uint PointerFlagInRange = 1u << 0;
        const uint PointerFlagInContact = 1u << 1;
        const uint PointerFlagPrimary = 1u << 2;
        const uint PointerFlagEraser = 1u << 3;
        const uint PointerFlagInverted = 1u << 4;
        const uint PointerFlagBarrel = 1u << 5;
        const uint PointerFlagCoalesced = 1u << 6;
        const uint PointerFlagPredicted = 1u << 7;
        const uint PointerButtonPrimary = 1u << 0;
        const uint PointerButtonSecondary = 1u << 1;
        const uint PointerButtonTertiary = 1u << 2;
        const uint PointerButtonBarrel = 1u << 3;
        const uint PointerButtonEraser = 1u << 4;
        const int PointerToolEraser = 2;

        var position = new Point(evt.PointerX / _dpiScale, evt.PointerY / _dpiScale);
        var modifiers = MapPhysicalPlatformModifiers(evt.Modifiers);
        bool isDown = evt.Type == PlatformEventType.PointerDown;
        bool isUp = evt.Type == PlatformEventType.PointerUp;
        bool isTouch = evt.PointerType == 1;
        bool isInRange = (evt.PointerFlags & PointerFlagInRange) != 0;
        bool isInContact = (evt.PointerFlags & PointerFlagInContact) != 0;
        bool isPrimary = (evt.PointerFlags & PointerFlagPrimary) != 0;
        bool primaryButton = (evt.PointerButtons & PointerButtonPrimary) != 0;
        bool secondaryButton = (evt.PointerButtons & PointerButtonSecondary) != 0;
        bool tertiaryButton = (evt.PointerButtons & PointerButtonTertiary) != 0;
        bool barrelButton = (evt.PointerButtons & PointerButtonBarrel) != 0 ||
                            (evt.PointerFlags & PointerFlagBarrel) != 0;
        bool eraser = (evt.PointerFlags & PointerFlagEraser) != 0 ||
                      (evt.PointerButtons & PointerButtonEraser) != 0 ||
                      evt.PointerToolType == PointerToolEraser;

        var deviceType = isTouch ? PointerDeviceType.Touch
            : evt.PointerType == 0 ? PointerDeviceType.Mouse
            : PointerDeviceType.Pen;
        float pressure = float.IsFinite(evt.Pressure)
            ? Math.Clamp(evt.Pressure, 0f, 1f)
            : 0f;
        var kind = evt.PointerType switch
        {
            0 => PointerInputKind.Mouse,
            1 => PointerInputKind.Touch,
            2 => PointerInputKind.Pen,
            _ => PointerInputKind.Unknown
        };

        var properties = new PointerPointProperties
        {
            IsLeftButtonPressed = primaryButton,
            IsRightButtonPressed = secondaryButton,
            IsMiddleButtonPressed = tertiaryButton,
            IsBarrelButtonPressed = barrelButton,
            IsEraser = eraser,
            IsInverted = (evt.PointerFlags & PointerFlagInverted) != 0,
            IsCoalesced = (evt.PointerFlags & PointerFlagCoalesced) != 0,
            IsPredicted = (evt.PointerFlags & PointerFlagPredicted) != 0,
            Pressure = pressure,
            XTilt = evt.TiltX,
            YTilt = evt.TiltY,
            Twist = evt.Twist,
            PointerUpdateKind = GetPointerUpdateKind(
                isDown, isUp, primaryButton, secondaryButton, tertiaryButton, barrelButton),
            IsPrimary = isPrimary
        };

        var pointerPoint = new PointerPoint(
            evt.PointerId, position, deviceType,
            isInContact, properties, (ulong)eventTimeMillis, 0);

        var stylusPoints = new StylusPointCollection(
            [new StylusPoint(position.X, position.Y, pressure)]);

        return new PointerInputData(
            evt.PointerId, kind, pointerPoint, position, modifiers,
            IsInRange: isInRange,
            IsCanceled: evt.Type == PlatformEventType.PointerCancel,
            stylusPoints);
    }

    internal static long ResolvePointerEventTimeMillis(PlatformEvent evt)
        => evt.PointerTimestampMillis > 0
            ? evt.PointerTimestampMillis
            : Environment.TickCount64;

    internal static int ToPointerInputTimestamp(long eventTimeMillis)
        => unchecked((int)eventTimeMillis);

    private static PointerUpdateKind GetPointerUpdateKind(
        bool isDown,
        bool isUp,
        bool primary,
        bool secondary,
        bool tertiary,
        bool barrel)
    {
        if (!isDown && !isUp)
            return PointerUpdateKind.Other;

        if (secondary || barrel)
            return isDown ? PointerUpdateKind.RightButtonPressed : PointerUpdateKind.RightButtonReleased;
        if (tertiary)
            return isDown ? PointerUpdateKind.MiddleButtonPressed : PointerUpdateKind.MiddleButtonReleased;
        if (primary || isUp)
            return isDown ? PointerUpdateKind.LeftButtonPressed : PointerUpdateKind.LeftButtonReleased;
        return PointerUpdateKind.Other;
    }

    /// <summary>
    /// Tracks the first pointer that went down so we can synthesize mouse events
    /// for backward compatibility (controls that only handle Mouse* events).
    /// </summary>
    private uint? _primaryTouchPointerId;

    /// <summary>
    /// Handles PointerDown/Up/Move from the cross-platform path (Android, Linux).
    /// Routes through the full Touch → Stylus → Manipulation → Pointer pipeline,
    /// matching the behavior of <see cref="OnPointerMessage"/> on Win32.
    /// </summary>
    private void OnCrossPlatformPointerEvent(PlatformEvent evt)
    {
        // Mouse pointer type: route through the existing mouse event handlers.
        if (evt.PointerType == 0) // PointerTypeMouse
        {
            var fakeEvt = evt;
            fakeEvt.MouseX = evt.PointerX;
            fakeEvt.MouseY = evt.PointerY;
            fakeEvt.Modifiers = evt.Modifiers;
            switch (evt.Type)
            {
                case PlatformEventType.PointerDown:
                    fakeEvt.Type = PlatformEventType.MouseDown;
                    fakeEvt.Button = 0; // Left
                    fakeEvt.ClickCount = 1;
                    OnPlatformEvent(fakeEvt);
                    break;
                case PlatformEventType.PointerUp:
                    fakeEvt.Type = PlatformEventType.MouseUp;
                    fakeEvt.Button = 0;
                    OnPlatformEvent(fakeEvt);
                    break;
                case PlatformEventType.PointerMove:
                    fakeEvt.Type = PlatformEventType.MouseMove;
                    OnPlatformEvent(fakeEvt);
                    break;
            }
            return;
        }

        // Touch or Pen pointer: full pointer pipeline.
        bool isDown = evt.Type == PlatformEventType.PointerDown;
        bool isUp = evt.Type == PlatformEventType.PointerUp;
        int timestamp = Environment.TickCount;
        var position = new Point(evt.PointerX / _dpiScale, evt.PointerY / _dpiScale);
        var modifiers = MapPlatformModifiers(evt.Modifiers);
        bool isTouch = evt.PointerType == 1; // PointerTypeTouch
        bool isPen = evt.PointerType == 2;   // PointerTypePen

        // Build PointerPoint with correct device type.
        var deviceType = isTouch ? PointerDeviceType.Touch : PointerDeviceType.Pen;
        float pressure = evt.Pressure > 0 ? evt.Pressure : (isDown || !isUp ? 0.5f : 0f);
        bool isPrimary = isTouch && (_primaryTouchPointerId == null || _primaryTouchPointerId == evt.PointerId);

        var properties = new PointerPointProperties
        {
            IsLeftButtonPressed = isDown || !isUp,
            Pressure = pressure,
            XTilt = evt.TiltX,
            YTilt = evt.TiltY,
            Twist = evt.Twist,
            PointerUpdateKind = isDown ? PointerUpdateKind.LeftButtonPressed
                : isUp ? PointerUpdateKind.LeftButtonReleased
                : PointerUpdateKind.Other,
            IsPrimary = isPrimary
        };

        var pointerPoint = new PointerPoint(
            evt.PointerId,
            position,
            deviceType,
            isDown || !isUp, // isInContact
            properties,
            (ulong)timestamp,
            0);

        // Build StylusPointCollection for the stylus pipeline.
        var stylusPoints = new StylusPointCollection(
            new[] { new StylusPoint(position.X, position.Y, pressure) });

        var pointerData = new PointerInputData(
            evt.PointerId,
            isTouch ? PointerInputKind.Touch : PointerInputKind.Pen,
            pointerPoint,
            position,
            modifiers,
            IsInRange: true,
            IsCanceled: false,
            stylusPoints);

        // Track primary touch pointer for mouse synthesis.
        if (isTouch && isDown && _primaryTouchPointerId == null)
            _primaryTouchPointerId = evt.PointerId;

        // Hit test and target resolution.
        var captured = UIElement.MouseCapturedElement;
        var hitTarget = HitTestElement(position, "pointer-route");
        var fallbackTarget = captured ?? hitTarget ?? this;
        var target = isDown
            ? fallbackTarget
            : (_activePointerTargets.TryGetValue(evt.PointerId, out var existingTarget)
                ? existingTarget ?? fallbackTarget : fallbackTarget);

        _activePointerTargets[evt.PointerId] = target;
        _lastPointerPoints[evt.PointerId] = pointerPoint;

        // Dispatch source-level events (Touch or Stylus).
        bool sourceHandled = false;
        bool sourceCanceled = false;

        if (isTouch)
        {
            DispatchTouchSourcePipeline(target, pointerData, isDown, isUp, timestamp, ref sourceHandled, ref sourceCanceled);
        }
        else if (isPen)
        {
            DispatchStylusSourcePipeline(target, pointerData, isDown, isUp, timestamp, ref sourceHandled, ref sourceCanceled);
        }

        if (sourceCanceled)
        {
            CancelManipulationSession(evt.PointerId, timestamp);
            RaisePointerCancelPipeline(target, pointerPoint, modifiers, timestamp);
            CleanupPointerSession(evt.PointerId);
            if (isTouch && _primaryTouchPointerId == evt.PointerId)
                _primaryTouchPointerId = null;
            return;
        }

        // Manipulation pipeline.
        DispatchManipulationPipeline(target, pointerData, isDown, isUp, sourceHandled, timestamp);

        // Pointer events.
        if (!sourceHandled)
        {
            if (isDown)
                RaisePointerDownPipeline(target, pointerPoint, modifiers, timestamp);
            else if (isUp)
                RaisePointerUpPipeline(target, pointerPoint, modifiers, timestamp);
            else
                RaisePointerMovePipeline(target, pointerPoint, modifiers, timestamp);
        }

        // Synthesize mouse events for the primary touch pointer so that
        // controls handling only Mouse* events (Button, ScrollViewer, etc.) work.
        if (isTouch && _primaryTouchPointerId == evt.PointerId && !sourceHandled)
        {
            SynthesizeMouseFromTouch(evt, position, modifiers, isDown, isUp, hitTarget, timestamp);
        }

        if (isUp)
        {
            CleanupPointerSession(evt.PointerId);
            if (isTouch && _primaryTouchPointerId == evt.PointerId)
                _primaryTouchPointerId = null;
        }
    }

    /// <summary>
    /// Handles PointerCancel from the cross-platform path.
    /// Cancels any active touch/manipulation session and raises pointer cancel events.
    /// </summary>
    private void OnCrossPlatformPointerCancel(PlatformEvent evt)
    {
        int timestamp = Environment.TickCount;
        var position = new Point(evt.PointerX / _dpiScale, evt.PointerY / _dpiScale);
        var modifiers = MapPlatformModifiers(evt.Modifiers);

        if (_activePointerTargets.TryGetValue(evt.PointerId, out var target) && target != null)
        {
            if (!_lastPointerPoints.TryGetValue(evt.PointerId, out var point))
            {
                var deviceType = evt.PointerType == 1 ? PointerDeviceType.Touch : PointerDeviceType.Pen;
                point = new PointerPoint(
                    evt.PointerId, position, deviceType, false,
                    new PointerPointProperties(), (ulong)timestamp);
            }

            // Deactivate touch device if this was a touch pointer.
            if (evt.PointerType == 1) // Touch
            {
                var touchDevice = Touch.GetDevice((int)evt.PointerId);
                if (touchDevice != null)
                {
                    touchDevice.DeactivateForManager();
                    Touch.UnregisterTouchPoint((int)evt.PointerId);
                }
                _activeStylusDevices.Remove(evt.PointerId);
            }

            CancelManipulationSession(evt.PointerId, timestamp);
            RaisePointerCancelPipeline(target, point, modifiers, timestamp);
        }

        CleanupPointerSession(evt.PointerId);

        if (_primaryTouchPointerId == evt.PointerId)
        {
            _primaryTouchPointerId = null;
            // Synthesize mouse leave so controls reset hover state.
            _inputDispatcher.HandleMouseLeave();
        }
    }

    /// <summary>
    /// Synthesizes mouse events from the primary touch pointer so that controls
    /// that only handle Mouse* events continue to work on touch platforms.
    /// </summary>
    private void SynthesizeMouseFromTouch(
        PlatformEvent evt, Point position, ModifierKeys modifiers,
        bool isDown, bool isUp, UIElement? hitTarget, int timestamp)
    {
        var buttons = new MouseButtonStates
        {
            Left = isUp ? MouseButtonState.Released : MouseButtonState.Pressed
        };

        // Suppress mouse→pointer promotion: pointer events were already dispatched
        // directly from the touch pipeline with the correct PointerDeviceType.Touch.
        _inputDispatcher.SuppressMouseToPointerPromotion = true;
        try
        {
            if (isDown)
            {
                _inputDispatcher.HandleMouseDown(
                    MouseButton.Left, position, buttons, modifiers, clickCount: 1, timestamp);
            }
            else if (isUp)
            {
                _inputDispatcher.HandleMouseUp(MouseButton.Left, position, buttons, modifiers, timestamp);
            }
            else
            {
                _inputDispatcher.HandleMouseMove(position, buttons, modifiers, timestamp);
            }
        }
        finally
        {
            _inputDispatcher.SuppressMouseToPointerPromotion = false;
        }
    }

    private void EnableRoundedCorners()
    {
        if (Handle == nint.Zero || !PlatformFactory.IsWindows)
        {
            return;
        }

        // DWMWA_WINDOW_CORNER_PREFERENCE = 33
        // DWMWCP_ROUND = 2 (rounded corners)
        int cornerPreference = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPreference, sizeof(int));

        // Enable dark mode so DWM-owned UI (title bar, system menu, scrollbars) uses dark theme.
        int useDarkMode = 1;
        _ = DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDarkMode, sizeof(int));

        // Enable dark mode for popup menus (TrackPopupMenu) via undocumented uxtheme APIs.
        _ = SetPreferredAppMode(PreferredAppMode.ForceDark);
        _ = AllowDarkModeForWindow(Handle, true);
        FlushMenuThemes();

        // Set DWM caption/border color to dark to prevent white flash during resize.
        // DWMWA_CAPTION_COLOR = 35, DWMWA_BORDER_COLOR = 34
        // COLORREF format: 0x00BBGGRR
        int darkColor = 0x00282828; // #282828 in BGR
        _ = DwmSetWindowAttribute(Handle, 35, ref darkColor, sizeof(int));
        _ = DwmSetWindowAttribute(Handle, 34, ref darkColor, sizeof(int));

        // Extend frame into client area covering the effective title bar/button hit-test height.
        UpdateCustomTitleBarFrameMargins();
    }

    private void UpdateCustomTitleBarFrameMargins()
    {
        if (!PlatformFactory.IsWindows || Handle == nint.Zero || TitleBarStyle != WindowTitleBarStyle.Custom)
        {
            return;
        }

        int topMarginPhysical = GetCustomTitleBarTopMarginPhysical();
        if (_appliedDwmTopMarginPhysical == topMarginPhysical)
        {
            return;
        }

        MARGINS margins = new() { Left = 0, Right = 0, Top = topMarginPhysical, Bottom = 0 };
        if (DwmExtendFrameIntoClientArea(Handle, ref margins) >= 0)
        {
            _appliedDwmTopMarginPhysical = topMarginPhysical;
        }
    }

    // Cover the current title bar and any caption buttons extending below it.
    // Use the same client bounds as NC hit testing, converted to physical pixels.
    private int GetCustomTitleBarTopMarginPhysical()
    {
        if (!IsTitleBarVisible())
        {
            return 0;
        }

        double bottomDip = TitleBar!.VisualBounds.Y + GetCurrentTitleBarHeightDip();
        IncludeButton(GetTitleBarButtonByKind(TitleBarButtonKind.Minimize));
        IncludeButton(GetTitleBarButtonByKind(TitleBarButtonKind.Maximize));
        IncludeButton(GetTitleBarButtonByKind(TitleBarButtonKind.Close));
        return Math.Max((int)Math.Ceiling(bottomDip * _dpiScale), 1);

        void IncludeButton(TitleBarButton? button)
        {
            if (TryGetTitleBarButtonClientBoundsDip(button, out var bounds))
            {
                bottomDip = Math.Max(bottomDip, bounds.bottom);
            }
        }
    }

    private static double GetElementHeightDip(FrameworkElement element, double fallback)
    {
        if (element.ActualHeight > 0)
        {
            return element.ActualHeight;
        }

        if (element.DesiredSize.Height > 0)
        {
            return element.DesiredSize.Height;
        }

        if (!double.IsNaN(element.Height) && element.Height > 0)
        {
            return element.Height;
        }

        return fallback;
    }

    private void ApplySystemBackdrop(WindowBackdropType backdropType)
    {
        if (PlatformFactory.IsMacOS && _platformWindow != null)
        {
            if (_platformWindow.SetSystemBackdrop((int)backdropType))
            {
                RequestFullInvalidation();
                InvalidateWindow();
            }
            return;
        }

        if (Handle == nint.Zero || !PlatformFactory.IsWindows)
        {
            return; // System backdrops (Mica/Acrylic) only available on Windows
        }

        if (backdropType == WindowBackdropType.None)
        {
            // Disable system backdrop
            int none = DWMSBT_NONE;
            _ = DwmSetWindowAttribute(Handle, DWMWA_SYSTEMBACKDROP_TYPE, ref none, sizeof(int));

            // Restore frame extension covering title bar for Snap Layout support
            if (TitleBarStyle == WindowTitleBarStyle.Custom)
            {
                UpdateCustomTitleBarFrameMargins();
            }

            RequestFullInvalidation();
            InvalidateWindow();
            return;
        }

        // DwmExtendFrameIntoClientArea is already called by EnableRoundedCorners()
        // with title-bar-height margins. We intentionally avoid {-1,-1,-1,-1} here
        // because that makes DWM draw its own caption visuals over a custom title bar.

        // Step 1: Set dark mode for proper Mica tint (dark theme)
        int useDarkMode = 1;
        _ = DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDarkMode, sizeof(int));

        // Step 3: Set the DWM system backdrop type (Windows 11 22H2+)
        int dwmBackdropType = backdropType switch
        {
            WindowBackdropType.Mica => DWMSBT_MAINWINDOW,
            WindowBackdropType.MicaAlt => DWMSBT_TABBEDWINDOW,
            WindowBackdropType.Acrylic => DWMSBT_TRANSIENTWINDOW,
            _ => DWMSBT_AUTO
        };
        int result = DwmSetWindowAttribute(Handle, DWMWA_SYSTEMBACKDROP_TYPE, ref dwmBackdropType, sizeof(int));

        if (result != 0)
        {
            // DWM system backdrop not supported (Windows 10 or older Windows 11).
            // Fallback: SetWindowCompositionAttribute for Acrylic blur.
            ApplyAccentPolicy(backdropType);
        }

        RequestFullInvalidation();
        InvalidateWindow();
    }

    /// <summary>
    /// Fallback for Windows 10: applies Acrylic blur via SetWindowCompositionAttribute.
    /// </summary>
    private void ApplyAccentPolicy(WindowBackdropType backdropType)
    {
        if (Handle == nint.Zero) return;

        int accentState = backdropType == WindowBackdropType.None
            ? ACCENT_DISABLED
            : ACCENT_ENABLE_ACRYLICBLURBEHIND;

        // GradientColor in ABGR format: alpha in high byte
        // Dark tint with ~80% opacity
        uint gradientColor = 0xCC1A1A1A; // ABGR: A=0xCC, B=0x1A, G=0x1A, R=0x1A

        var accent = new ACCENT_POLICY
        {
            AccentState = accentState,
            AccentFlags = 2, // ACCENT_FLAG_DRAW_ALL_BORDERS
            GradientColor = gradientColor,
            AnimationId = 0
        };

        int accentSize = Marshal.SizeOf<ACCENT_POLICY>();
        nint accentPtr = Marshal.AllocHGlobal(accentSize);
        try
        {
            Marshal.StructureToPtr(accent, accentPtr, false);
            var data = new WINDOWCOMPOSITIONATTRIBDATA
            {
                Attribute = WCA_ACCENT_POLICY,
                Data = accentPtr,
                DataSize = accentSize
            };
            _ = SetWindowCompositionAttribute(Handle, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(accentPtr);
        }
    }

    private void UpdateWindowStyle()
    {
        if (Handle == nint.Zero)
        {
            return;
        }

        if (_platformWindow != null)
        {
            uint platformStyle = ComputePlatformWindowStyle(
                WindowStyle, ResizeMode, TitleBarStyle, Topmost, AllowsTransparency,
                IsShowCloseButton, IsShowMinimizeButton, IsShowMaximizeButton);
            if (_platformWindow.SetStyle(ApplyMacOSPopupStyle(platformStyle)))
            {
                RefreshLinuxWindowChrome();
                UpdatePlatformSizeConstraints();
                return;
            }
            bool resizable = ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip;
            _ = _platformWindow.SetResizable(resizable);

            bool decorated = WindowStyle != WindowStyle.None &&
                             TitleBarStyle != WindowTitleBarStyle.Custom;
            if (!_platformWindow.SetDecorated(decorated))
            {
                // Core xdg-shell has no dynamic decoration toggle. Keep the
                // managed title bar correct, but make that native limitation
                // observable instead of reporting a fake success.
                Debug.WriteLine("The active window system does not support changing native decorations at runtime.");
            }

            UpdatePlatformSizeConstraints();
            RefreshLinuxWindowChrome();
            return;
        }

        // While in fullscreen we don't want to re-apply the user's chosen frame
        // styles; they are re-applied on ExitFullScreen from the saved snapshot.
        if (_isFullScreen)
        {
            return;
        }

        long style = GetWindowLong(Handle, GWL_STYLE);
        long exStyle = GetWindowLong(Handle, GWL_EXSTYLE);

        // Always clear the bits we manage so transitions between WindowStyle
        // values drop the previously-applied frame cleanly.
        const uint FrameMask = WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU;
        style &= ~(long)FrameMask;

        if (WindowStyle == WindowStyle.None)
        {
            // Borderless popup. Do NOT set WS_CAPTION — the OS must not draw
            // a caption bar. Edge resize relies on WS_THICKFRAME when allowed.
            if (ResizeMode == ResizeMode.CanResize || ResizeMode == ResizeMode.CanResizeWithGrip)
            {
                style |= WS_THICKFRAME;
            }
        }
        else if (TitleBarStyle == WindowTitleBarStyle.Custom)
        {
            style |= WS_CAPTION | WS_SYSMENU;
            if (ResizeMode != ResizeMode.NoResize)
            {
                style |= WS_MINIMIZEBOX;
            }
            if (CanUserResize)
            {
                // Only a resizable window gets the sizing border + maximize box.
                // CanMinimize keeps just WS_MINIMIZEBOX (the OS grays the max box);
                // it must NOT get WS_THICKFRAME or WS_MAXIMIZEBOX.
                style |= WS_THICKFRAME | WS_MAXIMIZEBOX;
            }
            // Respect ShowInTaskbar here too: unconditionally forcing WS_EX_APPWINDOW
            // would drag a no-taskbar window back into the taskbar whenever this runs
            // (e.g. on a live ResizeMode / WindowStyle change).
            if (ShowInTaskbar)
            {
                exStyle |= WS_EX_APPWINDOW;
                exStyle &= ~(long)WS_EX_TOOLWINDOW;
            }
            else
            {
                exStyle |= WS_EX_TOOLWINDOW;
                exStyle &= ~(long)WS_EX_APPWINDOW;
            }
            EnableRoundedCorners();
        }
        else
        {
            style |= WS_CAPTION | WS_SYSMENU;
            if (ResizeMode != ResizeMode.NoResize)
            {
                style |= WS_MINIMIZEBOX;
            }
            if (CanUserResize)
            {
                style |= WS_THICKFRAME | WS_MAXIMIZEBOX;
            }
        }

        _ = SetWindowLong(Handle, GWL_STYLE, style);
        _ = SetWindowLong(Handle, GWL_EXSTYLE, exStyle);

        // Force window to redraw with new style
        _ = SetWindowPos(Handle, nint.Zero, 0, 0, 0, 0,
            SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOOWNERZORDER);
    }

    /// <summary>
    /// Enters fullscreen mode: saves current bounds/style, removes the frame,
    /// and resizes the window to cover the containing monitor (including taskbar).
    /// </summary>
    private void EnterFullScreen()
    {
        if (_isFullScreen || Handle == nint.Zero || _platformWindow != null)
        {
            return;
        }

        // Do not save the temporary Snap-hover style for fullscreen restoration.
        EndLiveResizeCaptionSuppression();
        // Snapshot current style + bounds so we can restore on exit.
        _fullScreenSavedStyle = (uint)GetWindowLong(Handle, GWL_STYLE);
        if (!GetWindowRect(Handle, out _fullScreenSavedRect))
        {
            return;
        }

        var monitor = MonitorFromWindow(Handle, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref mi))
        {
            return;
        }

        _isFullScreen = true;

        // Strip frame bits — leave WS_VISIBLE / WS_CLIPSIBLINGS / WS_CLIPCHILDREN untouched.
        const uint FrameMask = WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU | WS_OVERLAPPEDWINDOW;
        long newStyle = (long)_fullScreenSavedStyle & ~(long)FrameMask;
        newStyle |= (long)WS_POPUP;
        _ = SetWindowLong(Handle, GWL_STYLE, newStyle);

        var rc = mi.rcMonitor;
        _ = SetWindowPos(
            Handle,
            HWND_TOP,
            rc.left,
            rc.top,
            rc.right - rc.left,
            rc.bottom - rc.top,
            SWP_FRAMECHANGED | SWP_NOOWNERZORDER);
    }

    /// <summary>
    /// Exits fullscreen mode, restoring the style and bounds captured by
    /// <see cref="EnterFullScreen"/>.
    /// </summary>
    private void ExitFullScreen()
    {
        if (!_isFullScreen || Handle == nint.Zero || _platformWindow != null)
        {
            return;
        }

        _isFullScreen = false;

        // Restore only the frame. Live visibility/enabled/minimized flags may
        // have changed since entry (e.g. Hide followed by a fullscreen toggle).
        const uint FrameMask = WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX
            | WS_SYSMENU | WS_OVERLAPPEDWINDOW | WS_POPUP;
        long style = GetWindowLong(Handle, GWL_STYLE);
        _ = SetWindowLong(Handle, GWL_STYLE,
            (style & ~(long)FrameMask) | (_fullScreenSavedStyle & FrameMask));

        var rc = _fullScreenSavedRect;
        _ = SetWindowPos(
            Handle,
            nint.Zero,
            rc.left,
            rc.top,
            rc.right - rc.left,
            rc.bottom - rc.top,
            SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOOWNERZORDER);
        // Apply frame settings changed while fullscreen; extended styles were
        // never removed and may contain live topmost/taskbar/opacity changes.
        UpdateWindowStyle();
    }

    private static uint GetWindowStyleForTitleBarStyle(WindowTitleBarStyle titleBarStyle)
    {
        // Legacy helper retained for compatibility. Defers to the richer computation
        // that considers WindowStyle/ResizeMode below.
        return ComputeWin32WindowStyle(WindowStyle.SingleBorderWindow, ResizeMode.CanResize);
    }

    /// <summary>
    /// Computes the Win32 WS_* style bits corresponding to the given
    /// <paramref name="windowStyle"/> and <paramref name="resizeMode"/>.
    /// For <see cref="WindowStyle.None"/> the result is a borderless popup
    /// (no caption, no system menu, no min/max buttons). When resizing is
    /// permitted, <c>WS_THICKFRAME</c> is included so the window can be
    /// resized via its edges.
    /// </summary>
    private static uint ComputeWin32WindowStyle(WindowStyle windowStyle, ResizeMode resizeMode)
    {
        if (windowStyle == WindowStyle.None)
        {
            uint style = WS_POPUP;
            if (resizeMode == ResizeMode.CanResize || resizeMode == ResizeMode.CanResizeWithGrip)
            {
                // WS_THICKFRAME lets the OS handle edge resize + Aero Snap.
                style |= WS_THICKFRAME;
            }
            return style;
        }

        // Borders + caption + sys menu + optional min/max buttons.
        uint baseStyle = WS_POPUP | WS_CAPTION | WS_SYSMENU;
        switch (resizeMode)
        {
            case ResizeMode.NoResize:
                break;
            case ResizeMode.CanMinimize:
                baseStyle |= WS_MINIMIZEBOX;
                break;
            case ResizeMode.CanResize:
            case ResizeMode.CanResizeWithGrip:
            default:
                baseStyle |= WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX;
                break;
        }
        return baseStyle;
    }

    private bool ShouldUseCompositionRenderTarget()
    {
        return ShouldUseCompositionRenderTarget(
            AllowsTransparency,
            HasNoRedirectionBitmapStyle(),
            RenderTarget?.IsCompositionTarget == true);
    }

    /// <summary>
    /// Selects the surface kind independently of the rendering backend. Ordinary
    /// opaque windows keep DWM's HWND redirection surface; only windows that need
    /// per-pixel alpha, already carry the no-redirection style, or have already
    /// upgraded for embedded composition content use a composition target.
    /// </summary>
    internal static bool ShouldUseCompositionRenderTarget(
        bool allowsTransparency,
        bool hasNoRedirectionBitmapStyle,
        bool currentTargetIsComposition) =>
        allowsTransparency ||
        hasNoRedirectionBitmapStyle ||
        currentTargetIsComposition;

    private bool HasNoRedirectionBitmapStyle()
    {
        // WS_EX_NOREDIRECTIONBITMAP and GetWindowLong are Win32-only. A
        // non-Windows Window can legitimately have a native handle before its
        // managed render target is created, so Handle != 0 is not sufficient
        // evidence that this is an HWND.
        if (!PlatformFactory.IsWindows || Handle == nint.Zero)
        {
            return false;
        }

        long exStyle = GetWindowLong(Handle, GWL_EXSTYLE);
        return (exStyle & WS_EX_NOREDIRECTIONBITMAP) != 0;
    }

    private static bool IsBackendAvailable(RenderBackend backend)
        => backend != RenderBackend.Auto && NativeMethods.IsBackendAvailable(backend) != 0;

    /// <summary>
    /// Backend ladder this window walks when a render target cannot be built or
    /// keeps failing. Both GPU backends come before the software rasterizer:
    /// conceding to the CPU is the last rung, never the first fallback from a
    /// GPU backend the application selected on purpose.
    /// </summary>
    private static ReadOnlySpan<RenderBackend> GetBackendFallbackOrder()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return [RenderBackend.D3D12, RenderBackend.Vulkan, RenderBackend.Software];
        if (PlatformFactory.IsApple)
            return [RenderBackend.Metal, RenderBackend.Vulkan, RenderBackend.Software];
        return [RenderBackend.Vulkan, RenderBackend.Software];
    }

    private bool TryAdvanceRenderBackendFallback(RenderBackend failedBackend)
    {
        if (failedBackend != RenderBackend.Auto)
        {
            _exhaustedRenderBackends.Add(failedBackend);
        }

        // Scan the whole ladder rather than only the rungs below the failed
        // backend: a window that started on the backend the application selected
        // (Vulkan on Windows, say) sits below D3D12 in this order, and must still
        // be able to reach it before conceding to the software rasterizer. The
        // exhausted set is what keeps that from cycling.
        foreach (var candidate in GetBackendFallbackOrder())
        {
            if (!_exhaustedRenderBackends.Contains(candidate) &&
                IsBackendAvailable(candidate))
            {
                _renderBackendOverride = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// D3D12 only supports flip-model HWND swap chains. When DXGI says the HWND's
    /// monitor is owned by Microsoft Basic Render Driver, a frame rendered on a
    /// hardware adapter must cross into that software route before DWM can retire
    /// it. On affected hybrid/MUX states the frame-latency waitable signals at
    /// roughly 5-9 Hz even though the GPU work itself takes less than a millisecond.
    /// The redirected software HWND path avoids that cross-adapter flip entirely.
    /// </summary>
    internal static bool ShouldFallbackFromD3D12SoftwareDisplayRoute(
        RenderBackend backend,
        bool backendSelectionWasAutomatic,
        bool isCompositionTarget,
        bool usesSoftwareDisplayRoute,
        bool allowBasicDisplayRoute)
        => backendSelectionWasAutomatic &&
           backend == RenderBackend.D3D12 &&
           !isCompositionTarget &&
           usesSoftwareDisplayRoute &&
           !allowBasicDisplayRoute;

    private void EnableD3D12WarpFallback()
    {
        _renderBackendOverride = RenderBackend.D3D12;
        Environment.SetEnvironmentVariable(D3D12ForceWarpEnvironmentVariable, "1");
    }

    private void EnsureRenderTarget(bool forceNewContext = false)
    {
        if (RenderTarget != null)
        {
            return;
        }

        if (IsAndroidRenderingPaused)
        {
            return;
        }

        // Swap chain uses physical pixel dimensions — bail if the window hasn't
        // been sized yet (0×0 swap chains are rejected by DXGI).
        int physicalWidth = (int)(Width * _dpiScale);
        int physicalHeight = (int)(Height * _dpiScale);
        if (physicalWidth <= 0 || physicalHeight <= 0 || Handle == nint.Zero)
        {
            Debug.WriteLine($"[EnsureRenderTarget] BAIL: pw={physicalWidth} ph={physicalHeight} handle=0x{Handle:X}");
            return;
        }

        var requestedBackend = _renderBackendOverride != RenderBackend.Auto
            ? _renderBackendOverride
            : RenderBackend.Auto;
        RenderContext context;
        using (StartupDiagnostics.Begin("Window.RenderContextWaitOrCreate", blocksUiThread: true))
        {
            if (!TryGetAutomaticEmptyRenderingContext(
                    requestedBackend,
                    forceNewContext,
                    out context))
            {
                context = RenderContext.GetOrCreateCurrent(
                    requestedBackend,
                    forceReplace: forceNewContext);
            }
        }
        GpuPreference? fallbackGpuPreference =
            RenderBackendSelector.GetFallbackGpuPreference(context.GpuPreference);
        bool retriedWithFallbackGpu = fallbackGpuPreference is null;

        using var renderTargetCreation = StartupDiagnostics.Begin(
            "Window.RenderTargetCreate",
            blocksUiThread: true);
        while (true)
        {
            try
            {
                var candidate = CreateRenderTargetForPlatform(context, physicalWidth, physicalHeight);
                bool allowBasicDisplayRoute =
                    IsEnvironmentSwitchEnabled(D3D12AllowBasicDisplayRouteEnvironmentVariable) ||
                    IsEnvironmentSwitchEnabled(D3D12ForceWarpEnvironmentVariable);
                if (ShouldFallbackFromD3D12SoftwareDisplayRoute(
                        candidate.Backend,
                        RenderContext.IsBackendSelectionAutomatic(context),
                        candidate.IsCompositionTarget,
                        candidate.UsesSoftwareDisplayRoute,
                        allowBasicDisplayRoute) &&
                    IsBackendAvailable(RenderBackend.Software))
                {
                    candidate.Dispose();
                    _exhaustedRenderBackends.Add(RenderBackend.D3D12);
                    _renderBackendOverride = RenderBackend.Software;
                    Debug.WriteLine(
                        "[EnsureRenderTarget] Auto-selected D3D12 HWND is routed through Microsoft Basic; " +
                        "falling back to the redirected Software/GDI target. Set " +
                        $"{D3D12AllowBasicDisplayRouteEnvironmentVariable}=1 to keep cross-adapter D3D12.");
                    context = RenderContext.GetOrCreateCurrent(
                        RenderBackend.Software, GpuPreference.Auto, forceReplace: true);
                    fallbackGpuPreference = null;
                    retriedWithFallbackGpu = true;
                    continue;
                }

                RenderTarget = candidate;
                ResetPresentHandshakeQueue();
                TrackAutomaticRenderingContext(context);
                break;
            }
            catch (Exception ex)
            {
                if (!retriedWithFallbackGpu &&
                    fallbackGpuPreference is { } fallbackPreference)
                {
                    retriedWithFallbackGpu = true;
                    Debug.WriteLine(
                        $"[EnsureRenderTarget] GPU fallback " +
                        $"{context.GpuPreference} -> {fallbackPreference}: {ex.Message}");
                    context = RenderContext.GetOrCreateCurrent(
                        context.Backend, fallbackPreference, forceReplace: true);
                    continue;
                }

                // RenderBackend.Auto is a request, not the backend that actually
                // won selection.  On Android it commonly resolves to Vulkan; if
                // Vulkan context creation succeeds but VkSurface/swapchain creation
                // fails on a device, advance from the *actual* context backend to
                // Software instead of testing requestedBackend (which is Auto).
                RenderBackend failedBackend = context.Backend;
                if (!TryAdvanceRenderBackendFallback(failedBackend))
                {
                    throw;
                }

                Debug.WriteLine(
                    $"[EnsureRenderTarget] backend fallback {failedBackend} -> {_renderBackendOverride}: {ex.Message}");
                context = RenderContext.GetOrCreateCurrent(
                    _renderBackendOverride, GpuPreference.Auto, forceReplace: true);
                retriedWithFallbackGpu = true;
            }
        }

        using var renderTargetSetup = StartupDiagnostics.Begin(
            "Window.RenderTargetSetup",
            blocksUiThread: true);

        // Set D2D DPI so DIP coordinates map correctly to physical pixels
        float dpi = (float)(_dpiScale * 96.0);
        RenderTarget?.SetDpi(dpi, dpi);

        // Apply the app-selected path anti-aliasing quality (app.UsePathAntiAliasing).
        // Here so it covers both initial creation and device-lost recovery (both flow
        // through EnsureRenderTarget). The native side clamps to a supported sample
        // count. Filled paths (stencil-then-cover MSAA) dominate the per-present GPU
        // cost on weak GPUs, so this is the biggest single quality/perf lever.
        RenderTarget?.SetPathMsaaSampleCount(Jalium.UI.Hosting.RenderQualityOptions.Current.ResolvePathMsaaSampleCount());

        // Publish the capability before choosing the steady-state present owner.
        // RenderingMode.Performance promises the damage-scoped inline path; without
        // this bridge DamageScopedAvailable stayed false forever and, more
        // importantly, StartRenderThreadIfSupported ignored AllowRenderThread and
        // started the full-frame worker anyway.  On a high-refresh display that
        // turned every hover transition into a whole-window GPU replay despite the
        // application explicitly selecting the low-power mode.
        // The lightweight Software target is a per-window implementation detail.
        // Do not overwrite the process-wide rendering-mode capability while other
        // windows may already be using a damage-capable GPU target. Promotion (or
        // a normal target) publishes the real application capability below.
        if (!UsesAutomaticEmptySoftwareContext)
        {
            ConfigureRenderingModeForTarget(
                Jalium.UI.Hosting.RenderingModeOptions.Current,
                RenderTarget?.SupportsPartialPresentation == true);
        }

        // VSync default: ON. With FRAME_LATENCY_WAITABLE_OBJECT +
        // SetMaximumFrameLatency(1) the swap chain already aligns CPU pacing
        // to vsync, and Present(1) lets the BeginDraw waitable wait collapse
        // to ~0 ms (buffer is genuinely ready when CPU returns from Present)
        // instead of the ~100 ms waitable-timeout pattern observed when
        // Present(0) is used. The matching DisableVSync override on
        // WM_ENTERSIZEMOVE keeps resizes snappy.
        // Opt-out via JALIUM_DISABLE_VSYNC=1 for benchmark / animation cases.
        RenderTarget?.SetVSyncEnabled(!VSyncDisabledByEnv);

        StartFramePacerIfSupported();
        StartRenderThreadIfSupported();
        // After StartRenderThreadIfSupported — render-thread mode keeps native
        // pacing (it is the waitable's sole consumer there); this no-ops then.
        StartExternalPresentPacingIfSupported();

        // Also completes retries after a promotion target failed transiently and
        // RenderFrame/FrameStarting recreated it later. The guard retains the
        // lease when this target still depends on an auxiliary Software context.
        if (_emptyRenderingState == EmptyRenderingState.FullRequested)
        {
            CompleteFullRenderingTransition();
        }
    }

    /// <summary>
    /// Creates a render target using the appropriate method for the current platform.
    /// </summary>
    private RenderTarget CreateRenderTargetForPlatform(RenderContext context, int width, int height)
    {
        using var platformTargetCreation = StartupDiagnostics.Begin(
            "Window.PlatformRenderTargetCreate",
            blocksUiThread: true);

        if (_platformWindow != null)
        {
            var surface = _platformWindow.GetSurface();
            if (OperatingSystem.IsAndroid() && TakeDetachedAndroidTarget() is { } previous)
            {
                try
                {
                    if (previous.TryAttachAndroidSurface(context, surface, width, height))
                        return previous;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[AndroidSurface] Reattach failed: {ex.Message}");
                }
                previous.Dispose();
            }
            return context.CreateRenderTarget(surface, width, height);
        }

        if (PlatformFactory.IsWindows && context.Backend == RenderBackend.D3D12)
        {
            using (StartupDiagnostics.Begin("Window.CompositionQueue", blocksUiThread: true))
            {
                Dispatcher.CoreDispatcher.EnsureWindowsCompositionQueue();
            }
            RenderTarget target;
            using (StartupDiagnostics.Begin("Window.NativeRenderTargetCreate", blocksUiThread: true))
            {
                target = context.CreateRenderTargetForComposition(Handle, width, height);
            }
            _preserveGdiPresentation |= ShouldPreserveGdiPresentation(
                true, context.Backend, RenderContext.IsBackendSelectionAutomatic(context));
            return target;
        }

        // D3D12 uses a compositor-relative surface so the stationary resize edge
        // does not wait for the next recorded viewport. Other opaque targets keep
        // their native HWND surface; transparency uses the existing backend gate.
        // On Vulkan, asking for a composition surface also selects a compatible
        // premultiplied-alpha WSI format while retaining the HWND redirection surface.
        // Opaque GDI/WSI targets use a captionless presentation child when the
        // parent is composition-only. Its HWND remains stable across Auto transitions.
        if (PlatformFactory.IsWindows && context.Backend != RenderBackend.D3D12 &&
            !AllowsTransparency && SystemBackdrop == WindowBackdropType.None)
            return context.CreateRenderTarget(Handle, width, height);

        if (ShouldUseCompositionRenderTarget())
            return context.CreateRenderTargetForComposition(Handle, width, height);

        return context.CreateRenderTarget(Handle, width, height);
    }

    /// <summary>
    /// Ensures this window uses a composition render target that can host external visuals (for WebView composition controller).
    /// Recreates the render target if needed.
    /// </summary>
    internal bool EnsureCompositionRenderTargetForEmbeddedContent()
    {
        // Embedded child visuals require the ordinary GPU/composition contract.
        // Latch the demand even before HWND creation so a later first target never
        // starts on the empty-window Software path.
        RequireFullRendering(EmptyRenderingDemand.EmbeddedSurface);

        if (Handle == nint.Zero)
            return false;

        EnsureRenderTarget();
        if (RenderTarget == null || !RenderTarget.IsValid)
            return false;

        // Fast path: already supports composition child visuals.
        if (RenderTarget.TryCreateWebViewCompositionVisual(out var existingVisual) && existingVisual != nint.Zero)
        {
            try
            {
                RenderTarget.DestroyWebViewCompositionVisual(existingVisual);
                CompleteFullRenderingTransition();
                return true;
            }
            catch (RenderPipelineException)
            {
                // Device lost between probe-create and probe-destroy (e.g. GPU
                // switch). Fall through to the full rebuild path below, which
                // recreates the composition target on the recovered device. The
                // leaked probe visual is reclaimed when the old RenderTarget is
                // disposed there.
            }
        }

        try
        {
            // FIX #2: a composition (DComp) swap chain is incompatible with the
            // render thread (StartRenderThreadIfSupported refuses composition), so
            // a window transitioning to composition must stop+join the render
            // thread BEFORE disposing the RenderTarget it owns.
            if (!StopRenderThread())
            {
                return false;
            }

            var context = RenderContext.GetOrCreateCurrent(RenderBackend.Auto);

            // Dispose the old render target BEFORE changing the window style.
            // SetWindowPos(SWP_FRAMECHANGED) can trigger a synchronous WM_PAINT,
            // which would call RenderFrame with the old non-composition swap chain
            // on a window that now has WS_EX_NOREDIRECTIONBITMAP — the old swap
            // chain's Present fails, dirty state is lost, and the stale frame
            // from before the transition stays on screen permanently.
            // Nulling the render target first causes the intermediate RenderFrame
            // to early-return (RenderTarget == null check at the top).
            ReleaseDrawingContextBeforeRenderTargetDisposal(clearAllCaches: true);

            var oldRenderTarget = RenderTarget;
            RenderTarget = null;
            // The swap wait targets the old swap chain's waitable HANDLE —
            // unregister before Dispose closes it. (The DComp replacement
            // target never re-arms pacing: StartExternalPresentPacingIfSupported
            // skips composition swap chains.)
            StopExternalPresentPacing();
            oldRenderTarget?.Dispose();
            CompleteFullRenderingTransition();

            // Now safe to change window style — any WM_PAINT during SetWindowPos
            // will see RenderTarget == null and skip rendering.
            long exStyle = GetWindowLong(Handle, GWL_EXSTYLE);
            if ((exStyle & WS_EX_NOREDIRECTIONBITMAP) == 0)
            {
                _ = SetWindowLong(Handle, GWL_EXSTYLE, exStyle | WS_EX_NOREDIRECTIONBITMAP);
                _ = SetWindowPos(Handle, nint.Zero, 0, 0, 0, 0,
                    SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_NOACTIVATE);
            }

            int widthDip = ActualWidth > 0 ? (int)Math.Ceiling(ActualWidth) : (int)Math.Ceiling(Width);
            int heightDip = ActualHeight > 0 ? (int)Math.Ceiling(ActualHeight) : (int)Math.Ceiling(Height);
            int physicalWidth = Math.Max(1, (int)Math.Ceiling(widthDip * _dpiScale));
            int physicalHeight = Math.Max(1, (int)Math.Ceiling(heightDip * _dpiScale));

            RenderTarget = context.CreateRenderTargetForComposition(Handle, physicalWidth, physicalHeight);
            // The new composition swap chain has its own frame-latency waitable
            // (with fresh pre-armed capacity signals), and the disposed HWND
            // target's in-flight presents will never retire. Serials queued
            // against the old chain must not be paired with the new chain's
            // signals — same reset EnsureRenderTarget does for its replacement.
            ResetPresentHandshakeQueue();

            ConfigureRenderingModeForTarget(
                Jalium.UI.Hosting.RenderingModeOptions.Current,
                RenderTarget.SupportsPartialPresentation);

            float dpi = (float)(_dpiScale * 96.0);
            RenderTarget.SetDpi(dpi, dpi);

            // Composition swap chains use DXGI_ALPHA_MODE_PREMULTIPLIED, so
            // any semi-transparent window Background becomes truly transparent
            // (DWM blends with the desktop).  When there is no system backdrop
            // this is almost certainly unintentional and causes ghost-image
            // artifacts (sidebar text doubled, desktop bleeding through).
            // Force the background to fully opaque to prevent the bleed-through.
            //
            // AllowsTransparency=true 表示调用方明确想要真透明背景（接受 ghost-image
            // 风险），跳过强制不透明逻辑——典型场景是浮动 / 拖拽指示器 window 故意要透明
            // 给用户看到下方内容。
            if (!AllowsTransparency &&
                SystemBackdrop == WindowBackdropType.None &&
                Background is Media.SolidColorBrush bgBrush &&
                bgBrush.Color.A < 255)
            {
                var c = bgBrush.Color;
                Background = new Media.SolidColorBrush(Media.Color.FromArgb(255, c.R, c.G, c.B));
            }

            ForceRenderFrame();

            if (RenderTarget.TryCreateWebViewCompositionVisual(out var visualAfterSwitch) && visualAfterSwitch != nint.Zero)
            {
                RenderTarget.DestroyWebViewCompositionVisual(visualAfterSwitch);
                return true;
            }
        }
        catch (Exception ex)
        {
            LogRenderFailure(ex, "EnsureCompositionRenderTargetForEmbeddedContent");

            // Ensure a full re-render is scheduled so the window doesn't stay
            // stuck with stale content from before the render target swap.
            lock (_dirtyLock)
            {
                MarkFullInvalidationLocked();
            }
            if (RenderTarget != null && RenderTarget.IsValid)
            {
                ScheduleRenderAfterRecovery();
            }
        }

        return false;
    }


    private static void OnTitleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Window window)
        {
            if (window.Handle != nint.Zero)
            {
                if (window._platformWindow != null)
                    window._platformWindow.SetTitle((string?)e.NewValue ?? "");
                else
                    _ = SetWindowText(window.Handle, (string?)e.NewValue ?? "");
            }

            window._platformTaskbarIntegration?.Refresh();
            window.ApplyTitleBarPresentation();
        }
    }

    private static void OnWindowStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Window window && e.NewValue is WindowState newState)
        {
            bool macOS = OperatingSystem.IsMacOS();
            bool nativeStateUpdate = window._isSyncingWindowState;
            // Consume the native-update marker for this property change only.
            // Keep it consumed for subsequent property listeners and derived
            // overrides too; their requests must reach the native queue.
            if (macOS || OperatingSystem.IsLinux()) window._isSyncingWindowState = false;
            if (macOS && !nativeStateUpdate)
            {
                unchecked { window._macOSWindowStateRequestVersion++; }
                window._macOSRequestedWindowState = newState;
            }
            var oldState = e.OldValue is WindowState os ? os : WindowState.Normal;

            if (newState == WindowState.FullScreen && oldState != WindowState.FullScreen
                && (!window._isSyncingWindowState || oldState != WindowState.Minimized))
            {
                window._fullScreenPreviousState = oldState == WindowState.Maximized
                    ? WindowState.Maximized : WindowState.Normal;
            }

            // Capture restore bounds when leaving Normal state
            if (oldState == WindowState.Normal && newState != WindowState.Normal
                && window.Handle != nint.Zero)
            {
                window.CaptureRestoreBounds();
            }

            window.ApplyTitleBarPresentation();
            if (newState != WindowState.Normal)
                window.UpdateAppBarRegistration();
            window.UpdateCustomTitleBarFrameMargins();

            // Sync the native window state when set programmatically.
            // Skip if we're already syncing from WM_SIZE to avoid infinite loop.
            if (!nativeStateUpdate && window.Handle != nint.Zero)
            {
                window.ApplyNativeWindowState(oldState, newState);
            }

            window.UpdateAppBarRegistration();
            window.OnStateChanged(EventArgs.Empty);
            // Fullscreen can change display-mode queries without changing CSS viewport metrics.
            if (Jalium.UI.Styling.CssEngine.IsActive)
                Jalium.UI.Styling.CssEvaluationScheduler.InvalidateSubtree(
                    Jalium.UI.Styling.CssNode.Get(window));
        }
    }

    private static void OnWindowStyleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Window window)
        {
            if (window.Handle != nint.Zero) window.UpdateWindowStyle();
            window.ApplyTitleBarPresentation();
            window.InvalidateMeasure();
        }
    }

    private static void OnResizeModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Window window)
        {
            return;
        }

        // ResizeMode is a live dependency property (WPF parity): a change after the
        // window exists must re-apply the Win32 frame bits (WS_THICKFRAME /
        // WS_MINIMIZEBOX / WS_MAXIMIZEBOX) and re-derive the custom title-bar buttons.
        // UpdateWindowStyle() self-guards the pre-handle, cross-platform
        // (_platformWindow) and fullscreen cases, so this is safe to call
        // unconditionally; ApplyTitleBarPresentation() no-ops when there is no TitleBar.
        window.UpdateWindowStyle();
        window.ApplyTitleBarPresentation();
    }

    private static void OnTitleBarStyleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Window window)
        {
            window.RemoveMacOSWindowCommands();
            window.RemoveTitleBar();

            if (e.NewValue is WindowTitleBarStyle windowTitleBarStyle)
            {
                if (window.UsesManagedTitleBar)
                {
                    window.CreateTitleBar();
                }
            }

            // Update window style if already created
            if (window.Handle != nint.Zero)
            {
                window.UpdateWindowStyle();
            }

            window.ApplyTitleBarPresentation();
            window.InvalidateMeasure();
            window.UpdateCustomTitleBarFrameMargins();
        }
    }

    private static void OnTitleBarStyleResolutionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Window window)
        {
            if (e.NewValue != null)
            {
                window.RequestFullRendering(EmptyRenderingDemand.CustomDrawing);
            }
            window.ResolveAndApplyTitleBarStyle();
        }
    }

    /// <summary>
    /// Resolves the effective <see cref="Style"/> for the custom <see cref="TitleBar"/>
    /// from <see cref="CustomTitleBarStyle"/> (preferred) or <see cref="TitleBarStyleKey"/>
    /// (looked up via <see cref="FrameworkElement.TryFindResource"/>), and assigns it to
    /// <see cref="Controls.TitleBar.Style"/>. Clearing both restores the implicit style.
    /// </summary>
    private void ResolveAndApplyTitleBarStyle()
    {
        if (TitleBar == null)
        {
            return;
        }

        Style? resolved = CustomTitleBarStyle;

        if (resolved == null)
        {
            var key = TitleBarStyleKey;
            if (key != null)
            {
                resolved = TryFindResource(key) as Style;
            }
        }

        // Setting Style to null re-engages implicit-style lookup in FrameworkElement.OnStyleChanged.
        if (!ReferenceEquals(TitleBar.Style, resolved))
        {
            TitleBar.Style = resolved;
        }
    }

    private static void OnSystemBackdropChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Window window && e.NewValue is WindowBackdropType backdropType)
        {
            if (backdropType != WindowBackdropType.None)
            {
                window.RequestFullRendering(EmptyRenderingDemand.SystemBackdrop);
            }
            window.ApplySystemBackdrop(backdropType);
        }
    }

    private static void OnTopmostChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Window window && window.Handle != nint.Zero)
        {
            bool topmost = e.NewValue is bool b && b;

            if (window._platformWindow != null)
            {
                // X11 toggles _NET_WM_STATE_ABOVE; Wayland has no stacking
                // control (compositor-owned) and reports unsupported.
                _ = window._platformWindow.SetTopmost(topmost);
                return;
            }

            // SetWindowPos with HWND_TOPMOST / HWND_NOTOPMOST
            nint insertAfter = topmost ? HWND_TOPMOST : HWND_NOTOPMOST;
            _ = SetWindowPos(window.Handle, insertAfter, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    private static void OnWindowTitleBarPresentationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Window window)
        {
            return;
        }

        if (e.Property == WindowIconProperty && e.NewValue == null)
        {
            window._attemptedAutoWindowIcon = false;
        }

        if (e.Property == WindowIconProperty)
        {
            window.UpdatePlatformWindowIcon();
        }

        if ((e.Property == LeftWindowCommandsProperty ||
             e.Property == RightWindowCommandsProperty) &&
            e.NewValue != null)
        {
            window.RequestFullRendering(EmptyRenderingDemand.Content);
        }

        if (OperatingSystem.IsMacOS() &&
            (e.Property == IsShowCloseButtonProperty ||
             e.Property == IsShowMinimizeButtonProperty ||
             e.Property == IsShowMaximizeButtonProperty))
            window.UpdateWindowStyle();

        window.ApplyTitleBarPresentation();
        window.InvalidateMeasure();
        window.UpdateCustomTitleBarFrameMargins();
    }

    private static void OnPositionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Window window && window.Handle != nint.Zero && !window._isSyncingPosition)
        {
            int x = double.IsNaN(window.Left) ? 0 : (int)(window.Left * window._dpiScale);
            int y = double.IsNaN(window.Top) ? 0 : (int)(window.Top * window._dpiScale);
            if (double.IsNaN(window.Left) || double.IsNaN(window.Top))
            {
                return;
            }

            if (window._platformWindow != null)
            {
                window._platformWindow.Move(x, y);
            }
            else
            {
                uint flags = SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE;
                _ = SetWindowPos(window.Handle, nint.Zero, x, y, 0, 0, flags);
            }
        }
    }

    private static void OnShowInTaskbarChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Window window && window.Handle != nint.Zero)
        {
            bool show = e.NewValue is true;
            if (window._platformWindow != null)
            {
                _ = window._platformWindow.SetShowInTaskbar(show);
                window._platformTaskbarIntegration?.Refresh();
                return;
            }

            long exStyle = GetWindowLong(window.Handle, GWL_EXSTYLE);
            if (show)
            {
                exStyle &= ~(long)WS_EX_TOOLWINDOW;
                exStyle |= WS_EX_APPWINDOW;
            }
            else
            {
                exStyle |= WS_EX_TOOLWINDOW;
                exStyle &= ~(long)WS_EX_APPWINDOW;
            }
            _ = SetWindowLong(window.Handle, GWL_EXSTYLE, exStyle);
            // Force the shell to re-evaluate taskbar presence
            _ = SetWindowPos(window.Handle, nint.Zero, 0, 0, 0, 0,
                SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }



    private const string WindowClassName = "JaliumUIWindow";
    private static bool _classRegistered;
    private static readonly Dictionary<nint, Window> _windows = [];
    private static WndProcDelegate? _wndProcDelegate;
    private bool _isSizing; // True during drag resize
    private bool _insideWindowPosChanged;

    // Cursor cache - stores loaded cursor handles to avoid repeated LoadCursor calls
    private static readonly Dictionary<CursorType, nint> _cursorCache = [];

    internal static Window? TryGetOpenWindow(nint handle)
    {
        return handle != nint.Zero && _windows.TryGetValue(handle, out var window)
            ? window
            : null;
    }

    internal static Window? TryGetActiveWindowForDialog() => _windows.Values.FirstOrDefault(window =>
        window.IsActive && window.IsEnabled && !window._nativeWindowHidden &&
        window.Handle != nint.Zero && !window.IsCloseRequestedForPlatformTermination);

    /// <summary>
    /// Snapshots the set of currently-open <see cref="Window"/> instances.
    /// The returned array is a copy — safe to iterate without holding any
    /// lock and resilient to windows opening/closing during traversal.
    /// </summary>
    /// <remarks>
    /// Used by the idle-resource reclaimer to walk every active render
    /// target and ask its backend to drop accumulated caches. The list is
    /// snapshotted intentionally: callers that want a live view need to
    /// re-snapshot each frame.
    /// </remarks>
    internal static Window[] SnapshotApplicationWindows() => SnapshotOpenWindows().Where(w => !w.IsMacOSPopupHost).ToArray();

    internal static Window[] SnapshotOpenWindows()
    {
        // _windows is mutated only on the UI thread (WM_NCCREATE / WM_DESTROY
        // run inside the message pump); the reclaimer is also on the UI
        // thread, so a plain ToArray() is race-free in practice. We still
        // copy to a fresh array so iteration cannot be invalidated by a
        // window closing later in the same call chain (e.g. a reclaim
        // implementation that destroys a popup).
        var result = new Window[_windows.Count];
        var i = 0;
        foreach (var w in _windows.Values)
        {
            result[i++] = w;
        }
        return result;
    }

    /// <summary>
    /// Gets the Windows cursor handle for a CursorType.
    /// </summary>
    private static nint GetCursorHandle(CursorType cursorType)
    {
        if (_cursorCache.TryGetValue(cursorType, out var handle))
        {
            return handle;
        }

        nint cursorId = cursorType switch
        {
            CursorType.Arrow => IDC_ARROW,
            CursorType.IBeam => IDC_IBEAM,
            CursorType.Wait => IDC_WAIT,
            CursorType.Cross => IDC_CROSS,
            CursorType.UpArrow => IDC_UPARROW,
            CursorType.SizeNWSE => IDC_SIZENWSE,
            CursorType.SizeNESW => IDC_SIZENESW,
            CursorType.SizeWE => IDC_SIZEWE,
            CursorType.SizeNS => IDC_SIZENS,
            CursorType.SizeAll => IDC_SIZEALL,
            CursorType.No => IDC_NO,
            CursorType.Hand => IDC_HAND,
            CursorType.AppStarting => IDC_APPSTARTING,
            CursorType.Help => IDC_HELP,
            CursorType.None => nint.Zero, // Will hide cursor
            _ => IDC_ARROW
        };

        handle = cursorId != nint.Zero ? LoadCursor(nint.Zero, cursorId) : nint.Zero;
        _cursorCache[cursorType] = handle;
        return handle;
    }

    /// <summary>
    /// Handles WM_SETCURSOR by finding the element under the cursor and setting the appropriate cursor.
    /// </summary>
    private bool OnSetCursor(nint lParam)
    {
        // Only handle if the cursor is in the client area
        int hitTest = (short)(lParam.ToInt64() & 0xFFFF);
        if (hitTest != HTCLIENT_SETCURSOR)
        {
            return false; // Let Windows handle non-client area cursors
        }

        // Get the current mouse position
        if (!GetCursorPos(out POINT screenPt))
        {
            return false;
        }

        _ = ScreenToClient(Handle, ref screenPt);
        // Convert physical client pixels to DIPs
        Point clientPos = new(screenPt.X / _dpiScale, screenPt.Y / _dpiScale);

        var element = HitTestElement(clientPos, "cursor");

        // Walk up the visual tree to find the first element with a non-null Cursor
        var cursor = Mouse.OverrideCursor ?? ResolveCursor(element);

        // Set the cursor
        Cursor effectiveCursor = cursor ?? Cursors.Arrow;
        Mouse.SetCursor(effectiveCursor);
        nint cursorHandle = GetCursorHandle(effectiveCursor.CursorType);

        if (cursorHandle != nint.Zero)
        {
            _ = SetCursor(cursorHandle);
            return true;
        }

        return false;
    }

    private static Cursor? ResolveCursor(UIElement? element)
    {
        // A disabled element shows the standard arrow — neither its own Cursor
        // nor any inherited/ancestor cursor applies. IsEnabled is the effective
        // value (walks the parent chain); an enabled hit element guarantees the
        // whole ancestor chain is enabled too. Returning null makes OnSetCursor
        // fall back to CursorType.Arrow.
        if (element is { IsEnabled: false })
            return null;

        while (element != null)
        {
            if (element is FrameworkElement fe)
            {
                return FrameworkElement.ResolveEffectiveCursor(fe);
            }

            element = element.VisualParent as UIElement;
        }

        return null;
    }

    private DevToolsWindow? _devToolsWindow;
    internal DevToolsOverlay? DevToolsOverlay { get; set; }

    /// <summary>
    /// Gets whether this window can open DevTools.
    /// Default: reads <see cref="Jalium.UI.Hosting.DeveloperToolsOptions.EnableDevTools"/>
    /// from the application's DI container — apps must call
    /// <c>app.UseDevTools()</c> on the built <see cref="JaliumApp"/> to opt in.
    /// Without that call F12 is inert. Subclasses (e.g. <c>DevToolsWindow</c>)
    /// can still override to force a stricter policy (hard-disable regardless
    /// of the service flag).
    /// </summary>
    protected virtual bool CanOpenDevTools
        => Jalium.UI.Hosting.DeveloperToolsResolver.IsDevToolsEnabled;

    internal static (int left, int top, int right, int bottom) ComputeCustomNcCalcSizeRect(
        (int left, int top, int right, int bottom) originalRect,
        (int left, int top, int right, int bottom) defClientRect,
        bool isMaximized,
        (int left, int top, int right, int bottom)? workAreaRect)
    {
        // Cover the native side and bottom frame as well as the caption.
        // A constant full-window client rect also survives WS_CAPTION changes.
        if (!isMaximized) return originalRect;

        if (isMaximized && workAreaRect.HasValue)
        {
            return workAreaRect.Value;
        }

        if (!IsValidRect(defClientRect))
        {
            return originalRect;
        }

        // Fall back to the native maximized frame if the work area is unavailable.
        return (defClientRect.left, originalRect.top, defClientRect.right, defClientRect.bottom);
    }

    private static (int width, int height) GetNonClientFrameSize(nint hwnd)
    {
        if (!GetWindowRect(hwnd, out RECT windowRect) ||
            !GetClientRect(hwnd, out RECT clientRect))
        {
            return default;
        }

        return (
            Math.Max(
                0,
                (windowRect.right - windowRect.left) -
                (clientRect.right - clientRect.left)),
            Math.Max(
                0,
                (windowRect.bottom - windowRect.top) -
                (clientRect.bottom - clientRect.top)));
    }

    private void ApplyInitialWin32SizeConstraints()
    {
        if (!GetClientRect(Handle, out RECT clientRect))
            return;

        int clientWidth = clientRect.right - clientRect.left;
        int clientHeight = clientRect.bottom - clientRect.top;
        int constrainedWidth = ConstrainClientSizeInPixels(clientWidth, MinWidth, MaxWidth, _dpiScale);
        int constrainedHeight = ConstrainClientSizeInPixels(clientHeight, MinHeight, MaxHeight, _dpiScale);
        if (constrainedWidth == clientWidth && constrainedHeight == clientHeight)
            return;

        var frame = GetNonClientFrameSize(Handle);
        _ = SetWindowPos(Handle, nint.Zero, 0, 0,
            ComputeWindowTrackSizeFromClientDip(constrainedWidth, 1, frame.width, isMinimum: true),
            ComputeWindowTrackSizeFromClientDip(constrainedHeight, 1, frame.height, isMinimum: true),
            SWP_NOMOVE | SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_NOACTIVATE);
    }

    internal static int ConstrainClientSizeInPixels(
        int clientSizePixels, double minimumDip, double maximumDip, double dpiScale)
    {
        int minimum = ComputeWindowTrackSizeFromClientDip(minimumDip, dpiScale, 0, isMinimum: true);
        int maximum = ComputeWindowTrackSizeFromClientDip(maximumDip, dpiScale, 0, isMinimum: false);
        return Math.Clamp(clientSizePixels, minimum, Math.Max(minimum, maximum));
    }

    internal static int ComputeWindowTrackSizeFromClientDip(
        double clientSizeDip,
        double dpiScale,
        int nonClientSizePixels,
        bool isMinimum)
    {
        double scaledClientSize = clientSizeDip * dpiScale;
        double roundedClientSize = isMinimum
            ? Math.Ceiling(scaledClientSize)
            : Math.Floor(scaledClientSize);

        return (int)Math.Clamp(
            roundedClientSize + Math.Max(0, nonClientSizePixels),
            0,
            int.MaxValue);
    }

    internal static int ComputeNcCalcSizeResult(bool hasNcCalcSizeParams)
    {
        // With wParam == TRUE, returning zero asks USER32 to preserve the old
        // client image at the new client's top-left. A retained/composited
        // renderer may not publish its resized surface until the next frame,
        // leaving newly exposed pixels uncovered in the meantime. Match WPF's
        // WindowChrome contract: invalidate the complete client area whenever
        // NCCALCSIZE_PARAMS is present. For wParam == FALSE, WVR_* flags are not
        // valid and the documented result is zero.
        return hasNcCalcSizeParams ? WVR_REDRAW : 0;
    }

    internal static bool TryGetDwmCaptionButtonBounds(
        nint hwnd,
        out (int left, int top, int right, int bottom) captionBounds)
    {
        captionBounds = default;
        if (hwnd == nint.Zero)
        {
            return false;
        }

        int hr = DwmGetWindowAttribute(hwnd, DWMWA_CAPTION_BUTTON_BOUNDS, out RECT rect, Marshal.SizeOf<RECT>());
        if (hr != 0)
        {
            return false;
        }

        // DWMWA_CAPTION_BUTTON_BOUNDS is window-relative; convert to screen coordinates
        // so it can be mapped against WM_NC* lParam points (also screen coordinates).
        if (!GetWindowRect(hwnd, out RECT windowRect))
        {
            return false;
        }

        var bounds = (
            rect.left + windowRect.left,
            rect.top + windowRect.top,
            rect.right + windowRect.left,
            rect.bottom + windowRect.top);

        if (!IsValidRect(bounds))
        {
            return false;
        }

        captionBounds = bounds;
        return true;
    }

    internal static bool TryGetDwmMaxButtonBounds(
        (int left, int top, int right, int bottom) captionBounds,
        bool showMinimizeButton,
        bool showMaximizeButton,
        bool showCloseButton,
        out (int left, int top, int right, int bottom) maxButtonBounds)
    {
        maxButtonBounds = default;
        if (!showMaximizeButton || !IsValidRect(captionBounds))
        {
            return false;
        }

        int visibleCount = (showMinimizeButton ? 1 : 0) + (showMaximizeButton ? 1 : 0) + (showCloseButton ? 1 : 0);
        if (visibleCount <= 0)
        {
            return false;
        }

        double totalWidth = captionBounds.right - captionBounds.left;
        double buttonWidth = totalWidth / visibleCount;
        if (buttonWidth <= 0)
        {
            return false;
        }

        double maxLeft = showMinimizeButton
            ? captionBounds.left + buttonWidth
            : captionBounds.left;
        double maxRight = maxLeft + buttonWidth;

        int left = Math.Clamp((int)Math.Floor(maxLeft), captionBounds.left, captionBounds.right - 1);
        int right = Math.Clamp((int)Math.Ceiling(maxRight), left + 1, captionBounds.right);
        maxButtonBounds = (left, captionBounds.top, right, captionBounds.bottom);
        return IsValidRect(maxButtonBounds);
    }

    internal static bool TryGetCustomMaxButtonScreenBounds(
        (double left, double top, double right, double bottom) customMaxClientRectDip,
        double dpiScale,
        (int x, int y) clientOriginScreenPoint,
        out (int left, int top, int right, int bottom) customMaxScreenRect)
    {
        customMaxScreenRect = default;
        if (dpiScale <= 0)
        {
            return false;
        }

        double widthDip = customMaxClientRectDip.right - customMaxClientRectDip.left;
        double heightDip = customMaxClientRectDip.bottom - customMaxClientRectDip.top;
        if (widthDip <= 0 || heightDip <= 0)
        {
            return false;
        }

        int left = clientOriginScreenPoint.x + (int)Math.Floor(customMaxClientRectDip.left * dpiScale);
        int top = clientOriginScreenPoint.y + (int)Math.Floor(customMaxClientRectDip.top * dpiScale);
        int right = clientOriginScreenPoint.x + (int)Math.Ceiling(customMaxClientRectDip.right * dpiScale);
        int bottom = clientOriginScreenPoint.y + (int)Math.Ceiling(customMaxClientRectDip.bottom * dpiScale);
        customMaxScreenRect = (left, top, right, bottom);
        return IsValidRect(customMaxScreenRect);
    }

    internal static bool TryBuildMaxButtonProxyScreenPoint(
        (int x, int y) realScreenPoint,
        (int left, int top, int right, int bottom) customMaxRect,
        (int left, int top, int right, int bottom) dwmMaxRect,
        out (int x, int y) proxyScreenPoint)
    {
        proxyScreenPoint = default;
        if (!IsValidRect(customMaxRect) || !IsValidRect(dwmMaxRect))
        {
            return false;
        }

        int safeLeft = dwmMaxRect.left + 1;
        int safeTop = dwmMaxRect.top + 1;
        int safeRight = dwmMaxRect.right - 2;
        int safeBottom = dwmMaxRect.bottom - 2;
        if (safeRight < safeLeft)
        {
            safeLeft = dwmMaxRect.left;
            safeRight = dwmMaxRect.right - 1;
        }

        if (safeBottom < safeTop)
        {
            safeTop = dwmMaxRect.top;
            safeBottom = dwmMaxRect.bottom - 1;
        }

        if (safeRight < safeLeft || safeBottom < safeTop)
        {
            return false;
        }

        double customWidth = customMaxRect.right - customMaxRect.left;
        if (customWidth <= 0)
        {
            return false;
        }

        double normalizedX = (realScreenPoint.x - customMaxRect.left) / customWidth;
        normalizedX = Math.Clamp(normalizedX, 0.0, 1.0);
        int proxyX = safeLeft + (int)Math.Round((safeRight - safeLeft) * normalizedX, MidpointRounding.AwayFromZero);
        proxyX = Math.Clamp(proxyX, safeLeft, safeRight);
        int proxyY = safeTop + ((safeBottom - safeTop) / 2);
        proxyScreenPoint = (proxyX, proxyY);
        return true;
    }

    private static bool IsValidRect((int left, int top, int right, int bottom) rect)
    {
        return rect.right > rect.left && rect.bottom > rect.top;
    }

    private bool ShouldUseWin11SnapNcRouting()
    {
        return IsTitleBarVisible() &&
               IsShowMaximizeButton &&
               CanUserResize &&
               OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
    }

    private static bool IsSnapRelevantNcMessage(uint msg)
    {
        return msg == WM_NCHITTEST ||
               msg == WM_NCMOUSEMOVE ||
               msg == WM_NCMOUSEHOVER ||
               msg == WM_NCMOUSELEAVE ||
               msg == WM_NCLBUTTONDOWN ||
               msg == WM_NCLBUTTONUP ||
               msg == WM_NCLBUTTONDBLCLK;
    }

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);

    private void RegisterWindowClass()
    {
        if (_classRegistered)
        {
            return;
        }

        _wndProcDelegate = StaticWndProc;

        // Window icon (taskbar thumbnail header, Alt-Tab, window menu). Left unset, both slots
        // are 0 and Windows draws its generic default — which is what made an app with a correct
        // <ApplicationIcon> still show a stale icon in Alt-Tab: the taskbar BUTTON is resolved
        // from the executable by the shell, but the WINDOW icon comes from here (or WM_SETICON,
        // which this framework does not send). Sourcing both from the running executable keeps
        // them in agreement with <ApplicationIcon> for free.
        //
        // The handles are intentionally never destroyed: the class owns them for as long as it is
        // registered, and this class lives for the life of the process.
        var (largeIcon, smallIcon) = Controls.Helpers.IconHelper.ExtractProcessIconHandles();

        WNDCLASSEX wc = new()
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            style = 0x0008, // CS_DBLCLKS: receive WM_*BUTTONDBLCLK messages
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = GetModuleHandle(null),
            hIcon = largeIcon,
            hIconSm = smallIcon,
            hCursor = LoadCursor(nint.Zero, IDC_ARROW),
            hbrBackground = nint.Zero, // No background brush - we handle all painting
            lpszClassName = WindowClassName
        };

        var atom = RegisterClassEx(ref wc);
        if (atom == 0)
        {
            throw new InvalidOperationException("Failed to register window class.");
        }

        _classRegistered = true;
    }

    private static nint StaticWndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        if (_windows.TryGetValue(hWnd, out var window))
        {
            return window.WndProc(hWnd, msg, wParam, lParam);
        }

        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    protected virtual nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            return WndProcCore(hWnd, msg, wParam, lParam);
        }
        catch (Exception)
        {
            // Never allow managed exceptions to escape the native window procedure.
            // If they do, the OS callback chain can become unstable and future
            // messages may appear to stop reaching the window entirely.
            return hWnd == nint.Zero
                ? nint.Zero
                : DefWindowProc(hWnd, msg, wParam, lParam);
        }
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2050:CorrectnessOfComInteropCannotBeGuaranteed",
        Justification = "The WM_GETOBJECT path passes an IRawElementProviderSimple to the UiaReturnRawElementProvider P/Invoke for native UIA interop. That COM interface is preserved by the <type fullname=\"Jalium.UI.Controls.Automation.Uia.IRawElementProviderSimple\" preserve=\"all\" /> entry in Jalium.UI.Managed/ILLink.Descriptors.xml (as documented on UiaNativeMethods), so the trimmer keeps the vtable members the runtime calls through this P/Invoke.")]
    private nint WndProcCore(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        Window? window = null;
        if (!_windows.TryGetValue(hWnd, out window))
        {
            // Unit tests invoke WndProc via reflection with hWnd = 0.
            // In that path, process against this instance directly.
            if (hWnd == nint.Zero)
            {
                window = this;
            }
            else
            {
                return DefWindowProc(hWnd, msg, wParam, lParam);
            }
        }

        if (Jalium.UI.Diagnostics.HoverTrace.Enabled)
        {
            switch (msg)
            {
                case WM_NCMOUSEMOVE: Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.NCMM); break;
                case WM_NCHITTEST: Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.NCHT); break;
                case WM_SETCURSOR: Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.SETCUR); break;
                case WM_MOUSEMOVE: Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.MM); break;
                case WM_NCMOUSEHOVER: Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.NCHOVER); break;
                case WM_PAINT: Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.PAINT); break;
            }
        }

        if (window != null)
        {
            if (window.HandleEffectPipelineReadyMessage(msg, wParam))
                return nint.Zero;

            if (window._appBarRegistration?.HandleMessage(msg, wParam, lParam) == true)
                return nint.Zero;

            switch (msg)
            {
                case WM_GETMINMAXINFO:
                {
                    var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);

                    // A borderless (WindowStyle.None / WS_POPUP) window would, when
                    // maximized, otherwise follow the system default that leaves the
                    // taskbar uncovered.  To match WPF — where Maximized +
                    // WindowStyle.None fills the entire monitor — override the
                    // maximized size/position to the full monitor rect (rcMonitor).
                    // It is computed for the monitor the window is on so multi-monitor
                    // setups maximize onto the correct display; ptMaxPosition is
                    // expressed relative to that monitor's origin, so (0,0) is its
                    // top-left corner.  Bordered windows are left untouched here, so
                    // their maximize keeps respecting the taskbar (work area).
                    if (window._isFullScreen || window.WindowStyle == WindowStyle.None)
                    {
                        var maximizeMonitor = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
                        MONITORINFO maximizeMonitorInfo = new() { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
                        if (maximizeMonitor != nint.Zero && GetMonitorInfo(maximizeMonitor, ref maximizeMonitorInfo))
                        {
                            var rcMonitor = maximizeMonitorInfo.rcMonitor;
                            mmi.ptMaxPosition.X = 0;
                            mmi.ptMaxPosition.Y = 0;
                            mmi.ptMaxSize.X = rcMonitor.right - rcMonitor.left;
                            mmi.ptMaxSize.Y = rcMonitor.bottom - rcMonitor.top;
                        }
                    }

                    double dpi = window._dpiScale;
                    double minW = window.MinWidth;
                    double minH = window.MinHeight;
                    double maxW = window.MaxWidth;
                    double maxH = window.MaxHeight;
                    // FrameworkElement constraints describe the client layout,
                    // while MINMAXINFO expects the outer window track size.
                    // Reserve the live non-client frame so layout never receives
                    // a client area smaller than its own MinWidth/MinHeight.
                    var nonClientFrame = GetNonClientFrameSize(hWnd);
                    if (!double.IsNaN(minW) && minW > 0)
                        mmi.ptMinTrackSize.X = ComputeWindowTrackSizeFromClientDip(
                            minW, dpi, nonClientFrame.width, isMinimum: true);
                    if (!double.IsNaN(minH) && minH > 0)
                        mmi.ptMinTrackSize.Y = ComputeWindowTrackSizeFromClientDip(
                            minH, dpi, nonClientFrame.height, isMinimum: true);
                    if (!double.IsInfinity(maxW) && maxW > 0)
                        mmi.ptMaxTrackSize.X = ComputeWindowTrackSizeFromClientDip(
                            maxW, dpi, nonClientFrame.width, isMinimum: false);
                    if (!double.IsInfinity(maxH) && maxH > 0)
                        mmi.ptMaxTrackSize.Y = ComputeWindowTrackSizeFromClientDip(
                            maxH, dpi, nonClientFrame.height, isMinimum: false);
                    Marshal.StructureToPtr(mmi, lParam, true);
                    return nint.Zero;
                }

                case WM_GETOBJECT:
                {
                    if ((int)lParam == -25 /* UiaRootObjectId */)
                    {
                        // A real UIA client (Narrator, Inspect, an automation test
                        // harness, or a translation/OCR tool that scans window text such
                        // as Qwen/Tongyi) is asking for the root provider. Hand it off to
                        // the bridge, which marshals the provider defensively: under
                        // NativeAOT (no built-in COM interop, no registered ComWrappers)
                        // the marshal cannot succeed, and the bridge latches that state
                        // and returns 0 rather than letting NotSupportedException escape.
                        // It also arms the event sink ONLY after a marshal actually
                        // succeeds — never a tick earlier — so a failed marshal here can
                        // no longer leave a live sink that crashes a later layout pass,
                        // and UIAutomationCore.dll is still not forced to load on startup.
                        var peer = window.GetAutomationPeer();
                        if (peer != null)
                        {
                            var result = Controls.Automation.Uia.UiaAccessibilityBridge.TryGetRootProvider(
                                peer, hWnd, wParam, lParam);
                            if (result > 0)
                                return result;
                        }
                    }
                    break;
                }

                case WM_SYSCOMMAND:
                {
                    int command = (int)(wParam.ToInt64() & 0xFFF0);
                    if (command is SC_SIZE or SC_MOVE)
                    {
                        window._nativeSizingCommand = command == SC_SIZE;
                        if (command == SC_SIZE)
                            window.PublishLiveResizeEdge((int)(wParam.ToInt64() & 0xF));
                        else
                            window.ClearLiveResizeEdge();
                    }
                    if (command is SC_MAXIMIZE or SC_MINIMIZE or SC_RESTORE)
                    {
                        window.EndLiveResizeCaptionSuppression();
                        return DefWindowProc(hWnd, msg, wParam, lParam);
                    }
                    break;
                }

                case WM_CLOSE:
                    // Route through Close() so Closing event can cancel
                    window.Close();
                    return nint.Zero;

                case WM_DESTROY:
                    window.ClearLiveResizeEdge();
                    Controls.Automation.Uia.UiaAccessibilityBridge.NotifyWindowDestroyed(hWnd);
                    // Native destruction can bypass Close. Release the same managed
                    // resources, but do not recursively destroy the HWND or post quit.
                    window.OnNativeDestroyed(hWnd);
                    return nint.Zero;

                case WM_NCPAINT:
                case WM_NCUAHDRAWCAPTION:
                case WM_NCUAHDRAWFRAME:
                    if (window.TitleBarStyle == WindowTitleBarStyle.Custom)
                    {
                        // Jalium paints this caption. Default themed NC drawing
                        // leaves native buttons in the HWND bitmap that Windows
                        // can expose when an interactive resize outruns a frame.
                        return nint.Zero;
                    }
                    break;

                case WM_NCACTIVATE:
                    if (window.TitleBarStyle == WindowTitleBarStyle.Custom)
                    {
                        // Preserve native activation while suppressing its paint.
                        // WS_CAPTION stays available for system animations.
                        return DefWindowProc(hWnd, msg, wParam, new nint(-1));
                    }
                    break;

                case WM_NCCALCSIZE:
                    // WindowStyle=None: swallow the entire non-client area so there's
                    // no DWM-drawn frame strip (otherwise WS_THICKFRAME leaves a thin
                    // white bar at the top on Win11). Edge resize is still available
                    // via WM_NCHITTEST below.
                    if (window._isFullScreen || window.WindowStyle == WindowStyle.None)
                    {
                        bool hasNcCalcSizeParams = wParam != nint.Zero;
                        if (hasNcCalcSizeParams)
                        {
                            // WVR_REDRAW invalidates the HWND update region. Jalium's
                            // retained renderer is dispatcher-driven, so explicitly
                            // queue its matching full frame as well; the later WM_SIZE
                            // updates layout and queues the matching native target resize
                            // before that dispatcher operation can run.
                            window.RequestFullInvalidation();
                            window.InvalidateWindow();
                        }

                        // Leaving the proposed rect unchanged makes the entire window
                        // client area. With NCCALCSIZE_PARAMS, never preserve/copy the
                        // old client image into it.
                        return ComputeNcCalcSizeResult(hasNcCalcSizeParams);
                    }
                    // For custom title bar:
                    // 1) call DefWindowProc first to keep native NC contract intact
                    // 2) cover the complete window with the custom client area in normal state
                    // 3) in maximized state, clamp to monitor work area
                    if (window.TitleBarStyle == WindowTitleBarStyle.Custom)
                    {
                        // Per WM_NCCALCSIZE contract, return 0 when wParam == FALSE.
                        if (wParam == nint.Zero)
                        {
                            return nint.Zero;
                        }

                        // Save pre-DefWindowProc rect before NC calculations mutate it.
                        var ncParams = Marshal.PtrToStructure<NCCALCSIZE_PARAMS>(lParam);
                        var originalRect = (ncParams.rgrc0.left, ncParams.rgrc0.top, ncParams.rgrc0.right, ncParams.rgrc0.bottom);
                        var oldClientRect = (ncParams.rgrc2.left, ncParams.rgrc2.top, ncParams.rgrc2.right, ncParams.rgrc2.bottom);

                        // Let DefWindowProc compute default non-client metrics first.
                        // Its return flags describe the default preservation policy;
                        // Jalium owns the final client rectangle and deliberately
                        // selects its own client-image preservation policy below.
                        _ = DefWindowProc(hWnd, msg, wParam, lParam);

                        // Re-read DefWindowProc-computed rect and only apply minimal fixups.
                        ncParams = Marshal.PtrToStructure<NCCALCSIZE_PARAMS>(lParam);
                        var defClientRect = (ncParams.rgrc0.left, ncParams.rgrc0.top, ncParams.rgrc0.right, ncParams.rgrc0.bottom);
                        var maximizedWorkArea = ((int left, int top, int right, int bottom)?)null;
                        bool isMaximized = IsZoomed(hWnd);

                        if (isMaximized)
                        {
                            // When maximized, adjust to work area to respect the taskbar.
                            var monitor = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
                            MONITORINFO monitorInfo = new() { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
                            if (GetMonitorInfo(monitor, ref monitorInfo))
                            {
                                maximizedWorkArea = (monitorInfo.rcWork.left, monitorInfo.rcWork.top, monitorInfo.rcWork.right, monitorInfo.rcWork.bottom);
                            }
                        }

                        var computedRect = ComputeCustomNcCalcSizeRect(originalRect, defClientRect, isMaximized, maximizedWorkArea);
                        ncParams.rgrc0.left = computedRect.left;
                        ncParams.rgrc0.top = computedRect.top;
                        ncParams.rgrc0.right = computedRect.right;
                        ncParams.rgrc0.bottom = computedRect.bottom;

                        Marshal.StructureToPtr(ncParams, lParam, false);
                        window.RequestFullInvalidation();
                        window.InvalidateWindow();
                        if (window._isSizing && !isMaximized &&
                            window.RenderTarget is { Backend: RenderBackend.D3D12, IsCompositionTarget: true })
                        {
                            return ComputeLiveResizePreservation(oldClientRect, computedRect);
                        }
                        return ComputeNcCalcSizeResult(hasNcCalcSizeParams: true);
                    }
                    break;

                case WM_NCHITTEST:
                    if (window._isFullScreen)
                        return HTCLIENT;

                    // WindowStyle=None (with a native title bar style): provide edge
                    // resize hit-testing ourselves since DefWindowProc won't — the
                    // frame area has been swallowed by WM_NCCALCSIZE.
                    if (window.WindowStyle == WindowStyle.None
                        && window.TitleBarStyle != WindowTitleBarStyle.Custom)
                    {
                        var hit = window.HandleNcHitTest(lParam);
                        return hit == HTNOWHERE ? HTCLIENT : hit;
                    }
                    if (window.TitleBarStyle == WindowTitleBarStyle.Custom)
                    {
                        window.UpdateCustomTitleBarFrameMargins();
                        var customHitResult = window.HandleNcHitTest(lParam);
                        window.UpdateNativeCaptionForSnapHover(customHitResult == HTMAXBUTTON);

                        // Custom chrome owns the resize strips inside every client
                        // edge. Resolve them before DWM classifies caption pixels.
                        if (IsResizeHitTestResult(customHitResult))
                        {
                            return customHitResult;
                        }

                        // Keep DWM informed, but the current custom layout owns the
                        // button hit regions. DWM's system-sized caption bounds can
                        // overlap a different custom button after a size/style change.
                        bool dwmHandled = DwmDefWindowProc(hWnd, msg, wParam, lParam, out nint dwmHit);

                        if (customHitResult != HTNOWHERE)
                        {
                            return customHitResult;
                        }
                        if (dwmHandled)
                        {
                            return dwmHit;
                        }
                    }
                    break;

                case WM_NCMOUSEMOVE:
                    if (window.TitleBarStyle == WindowTitleBarStyle.Custom)
                    {
                        window.OnNcMouseMove(wParam, lParam);
                        // Let DefWindowProc handle NC hover tracking so Windows 11 can
                        // arm the Snap Layouts flyout timer. Do not swallow this message.
                    }
                    break;

                case WM_NCMOUSEHOVER:
                    // Let DefWindowProc forward this to DWM/Shell for Snap Layouts.
                    break;

                case WM_NCMOUSELEAVE:
                    if (window.TitleBarStyle == WindowTitleBarStyle.Custom)
                    {
                        window.OnNcMouseLeave();
                    }
                    break;

                case WM_NCLBUTTONDOWN:
                    if (window.TryDismissLightDismissPopupsForNonClientPress())
                    {
                        return nint.Zero;
                    }

                    if (window.TitleBarStyle == WindowTitleBarStyle.Custom)
                    {
                        if (window.OnNcLButtonDown(wParam, lParam))
                        {
                            return nint.Zero;
                        }
                    }
                    break;

                case WM_NCLBUTTONUP:
                    if (window.TitleBarStyle == WindowTitleBarStyle.Custom)
                    {
                        if (window.OnNcLButtonUp(wParam, lParam))
                        {
                            return nint.Zero;
                        }
                    }
                    break;

                case WM_NCLBUTTONDBLCLK:
                    if (window.TryDismissLightDismissPopupsForNonClientPress())
                    {
                        return nint.Zero;
                    }

                    if (window.TitleBarStyle == WindowTitleBarStyle.Custom)
                    {
                        if (window.OnNcLButtonDblClk(wParam, lParam))
                        {
                            return nint.Zero;
                        }
                    }
                    break;

                case WM_NCRBUTTONDOWN:
                    if (window.TryDismissLightDismissPopupsForNonClientPress())
                    {
                        return nint.Zero;
                    }

                    if (window.TitleBarStyle == WindowTitleBarStyle.Custom)
                    {
                        if (window.ShouldUseWin11SnapNcRouting())
                        {
                            break;
                        }

                        int ncRbDownX = (short)(lParam.ToInt64() & 0xFFFF);
                        int ncRbDownY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                        POINT ncRbDownPt = new() { X = ncRbDownX, Y = ncRbDownY };
                        _ = ScreenToClient(hWnd, ref ncRbDownPt);
                        if (window.GetTitleBarButtonAtPoint(new Point(ncRbDownPt.X / window._dpiScale, ncRbDownPt.Y / window._dpiScale)) != null)
                        {
                            return nint.Zero;
                        }
                    }
                    break;

                case WM_NCRBUTTONUP:
                    if (window.TitleBarStyle == WindowTitleBarStyle.Custom)
                    {
                        int ncRbX = (short)(lParam.ToInt64() & 0xFFFF);
                        int ncRbY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                        POINT ncRbPt = new() { X = ncRbX, Y = ncRbY };
                        _ = ScreenToClient(hWnd, ref ncRbPt);
                        // Suppress right-click on title bar buttons
                        if (window.GetTitleBarButtonAtPoint(new Point(ncRbPt.X / window._dpiScale, ncRbPt.Y / window._dpiScale)) != null)
                        {
                            return nint.Zero;
                        }

                        // Show system menu on caption area right-click
                        int ncHitTest = (int)wParam.ToInt64();
                        if (ncHitTest == HTCAPTION || ncHitTest == HTSYSMENU)
                        {
                            window.ShowWin32SystemMenu(ncRbX, ncRbY);
                            return nint.Zero;
                        }
                    }
                    break;

                case WM_WINDOWPOSCHANGING:
                    window.UpdateLiveResizeImagePreservation(lParam);
                    break;

                case WM_WINDOWPOSCHANGED:
                    // DefWindowProc translates this sent message into WM_SIZE.
                    // Let the outer SetWindowPos transaction finish before
                    // applying the viewport. The compositor keeps displaying
                    // the previous frame while the client bounds settle.
                    window._insideWindowPosChanged = true;
                    try
                    {
                        return DefWindowProc(hWnd, msg, wParam, lParam);
                    }
                    finally
                    {
                        window._insideWindowPosChanged = false;
                    }

                case WM_SIZE:
                    int sizeType = (int)wParam.ToInt64();
                    int width = (int)(lParam.ToInt64() & 0xFFFF);
                    int height = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                    if (ResizeTraceEnabled) Debug.WriteLine($"[resize-trace] WM_SIZE {width}x{height} type={sizeType} isSizing={window._isSizing}");

                    // Synchronize WindowState with the actual window state
                    // This handles system-forced state changes (Win+Down, taskbar click, etc.)
                    // Use _isSyncingWindowState to prevent OnWindowStateChanged from
                    // calling ShowWindow again (which would cause infinite WM_SIZE loop).
                    bool wasSyncingWindowState = window._isSyncingWindowState;
                    window._isSyncingWindowState = true;
                    try
                    {
                        if (!window._isApplyingWindowState) switch (sizeType)
                        {
                            case SIZE_MAXIMIZED:
                                if (window.WindowState != WindowState.Maximized)
                                {
                                    window.WindowState = WindowState.Maximized;
                                }
                                break;
                            case SIZE_RESTORED:
                                // While in fullscreen we intentionally resize to the
                                // monitor bounds, which produces a SIZE_RESTORED
                                // message. Do NOT drop the FullScreen state in that case.
                                var restoredState = window._isFullScreen ? WindowState.FullScreen : WindowState.Normal;
                                if (window.WindowState != restoredState)
                                {
                                    window.WindowState = restoredState;
                                }
                                break;
                            case SIZE_MINIMIZED:
                                if (window.WindowState != WindowState.Minimized)
                                {
                                    window.WindowState = WindowState.Minimized;
                                }
                                return nint.Zero; // finally block ensures _isSyncingWindowState is reset
                        }
                    }
                    finally
                    {
                        window._isSyncingWindowState = wasSyncingWindowState;
                    }

                    if (sizeType == SIZE_MINIMIZED)
                        return nint.Zero;

                    window.OnSizeChanged(width, height);

                    // Programmatic maximize/restore still gets the legacy deferred
                    // repaint. During an interactive drag the frame clock owns
                    // rendering so repeated SIZE_RESTORED messages cannot force a
                    // synchronous frame for every mouse move.
                    if (!window._isSizing && (sizeType is SIZE_MAXIMIZED or SIZE_RESTORED))
                    {
                        _ = PostMessage(hWnd, WM_APP_REPAINT, nint.Zero, nint.Zero);
                    }
                    return nint.Zero;

                case WM_MOVING:
                    break; // Allow default processing

                case WM_MOVE:
                {
                    // Sync Left/Top from native window rect (outer bounds)
                    if (GetWindowRect(hWnd, out RECT windowRect))
                    {
                        window._isSyncingPosition = true;
                        try
                        {
                            window.Left = windowRect.left / window._dpiScale;
                            window.Top = windowRect.top / window._dpiScale;
                        }
                        finally
                        {
                            window._isSyncingPosition = false;
                        }
                    }
                    window.OnLocationChanged(EventArgs.Empty);
                    // A left/top resize also emits WM_MOVE even though the window
                    // remains on the same display. Re-querying on every such message
                    // lets transient hybrid-GPU display data globally downgrade all
                    // frame-paced scrolling. Refresh only when the monitor changed.
                    window.UpdateRefreshRateForCurrentMonitor(force: false);
                    return nint.Zero;
                }

                case WM_DISPLAYCHANGE:
                    // Display settings changed (resolution, refresh rate, etc.)
                    window.UpdateRefreshRateForCurrentMonitor(force: true);
                    window.ResizeFullScreenToMonitor();
                    return nint.Zero;

                case WM_DPICHANGED:
                {
                    // Per-monitor DPI change (window moved to different DPI monitor)
                    var oldDpiScale = window._dpiScale;
                    uint newDpi = (uint)((wParam.ToInt64() >> 16) & 0xFFFF);
                    window._dpiScale = newDpi / 96.0;
                    FrameworkElement.LayoutDpiScale = window._dpiScale;

                    // Update DPI BEFORE SetWindowPos: SetWindowPos triggers WM_SIZE
                    // synchronously, which calls Resize() → CreateSnapshotResources().
                    // Snapshot bitmaps bake DPI into their D2D1_BITMAP_PROPERTIES1,
                    // so dpiX_/dpiY_ must already reflect the new DPI at that point.
                    window.RenderTarget?.SetDpi((float)newDpi, (float)newDpi);

                    // Windows provides a suggested window rect at the new DPI
                    var suggestedRect = Marshal.PtrToStructure<RECT>(lParam);
                    _ = SetWindowPos(hWnd, nint.Zero,
                        suggestedRect.left, suggestedRect.top,
                        suggestedRect.right - suggestedRect.left,
                        suggestedRect.bottom - suggestedRect.top,
                        SWP_NOZORDER | SWP_NOACTIVATE);

                    // Keep DWM extended-frame hover region in sync with new DPI.
                    window.UpdateCustomTitleBarFrameMargins();

                    // Re-detect refresh rate (different monitor may have different rate)
                    window.UpdateRefreshRateForCurrentMonitor(force: true);

                    window.OnDpiChanged(new DpiChangedEventArgs(
                        new DpiScale(oldDpiScale, oldDpiScale),
                        new DpiScale(window._dpiScale, window._dpiScale)));

                    window.ResizeFullScreenToMonitor();
                    window.UpdateAppBarRegistration();

                    return nint.Zero;
                }

                case WM_APP_REPAINT:
                    // A repaint posted before WM_ENTERSIZEMOVE may arrive after the
                    // modal sizing loop has started. Keep that stale message from
                    // bypassing frame-clock coalescing with RDW_UPDATENOW.
                    if (window._isSizing)
                    {
                        window.RequestFullInvalidation();
                        window.InvalidateWindow();
                    }
                    else
                    {
                        _ = RedrawWindow(hWnd, nint.Zero, nint.Zero, RDW_INVALIDATE | RDW_UPDATENOW);
                    }
                    return nint.Zero;

                case WM_SIZING:
                    if (window._nativeSizingCommand)
                        window.PublishLiveResizeEdge((int)wParam.ToInt64());
                    break;

                case WM_ENTERSIZEMOVE:
                    window.BeginLiveResizeCaptionSuppression();
                    window._isSizing = true;
                    window.PrepareLiveResizeBackground();
                    // Disable VSync during resize for faster frame updates.
                    // FIX #2: drain the render thread around the swap-chain param
                    // change — Present is not safe against a concurrent sync-interval
                    // mutation from another thread. (No-op when the render thread is off.)
                    // FIX #5 consistency: honor a failed park — skip the mutation
                    // rather than race an in-flight Present; the resize degrade
                    // path works (slightly slower) with vsync still on.
                    //
                    // External pacing 下跳过：Present 本就恒 sync-interval 0（关 vsync
                    // 零收益），而 vsyncEnabled_=false 会让 presentFlags 引入
                    // DXGI_PRESENT_ALLOW_TEARING——远程/虚拟显示器(IDD)环境实测
                    // tearing present 不被 DWM 合成，整个拖拽期间窗口停在旧帧、
                    // 新暴露区域全黑（"resize 空白不刷新"的根因）。
                    if (!window._swapPacingActive)
                    {
                        if (window.RequestRenderThreadIdle())
                        {
                            window.RenderTarget?.SetVSyncEnabled(false);
                        }
                        window.ResumeRenderThread();
                    }
                    return nint.Zero;

                case WM_EXITSIZEMOVE:
                    window.EndLiveResizeCaptionSuppression();
                    window._isSizing = false;
                    // Re-enable VSync after resize (honour the JALIUM_DISABLE_VSYNC
                    // opt-out so a benchmark session that disabled it stays disabled).
                    // FIX #2: drain the render thread around the swap-chain param change.
                    // FIX #5 consistency: honor a failed park (see WM_ENTERSIZEMOVE).
                    // External pacing 下对称跳过（ENTERSIZEMOVE 没改过 vsync）。
                    if (!window._swapPacingActive)
                    {
                        if (window.RequestRenderThreadIdle())
                        {
                            window.RenderTarget?.SetVSyncEnabled(!VSyncDisabledByEnv);
                        }
                        window.ResumeRenderThread();
                    }
                    // Flush any final size which did not reach a frame boundary.
                    // Width/Height and layout were already updated by WM_SIZE; calling
                    // OnSizeChanged again would invalidate the whole layout tree once
                    // more at mouse-up.
                    var (finalPhysW, finalPhysH) = window.GetFinalPhysicalResizeSize();
                    window.TryResizeRenderTarget(finalPhysW, finalPhysH, "ExitSizeMove");
                    // 强制重画一帧 _isSizing=false 的正常帧。拖拽期间每帧画的是 _isSizing=true 的
                    // live-resize 降级帧（背景折射与元素离屏特效被简化/跳过），松手时 _isSizing 刚变 false，但
                    // 内容没变（无 dirty）、最后一帧已把 _fullInvalidation 清为 false、且本帧
                    // TryResizeRenderTarget 多半因尺寸已一致而 no-op（不重设 _fullInvalidation）——
                    // 若不在此显式 RequestFullInvalidation，下面 InvalidateWindow 安排的 RenderFrame 会在
                    // "!_fullInvalidation && 无 dirty" 处 skip，屏幕停在 _isSizing=true 的降级坏帧
                    // （所有特效失效），直到鼠标移动经 InvalidateWindow 才恢复。这才是 resize 后
                    // "特效失效 + 需鼠标刷新" 的主因（与 TryBeginDrawOrScheduleRetry 的重试修复互补：
                    // 此处保证发起重画，那里保证重画帧 GPU 忙时也会重试到成功）。
                    window.RequestFullInvalidation();
                    window.InvalidateWindow();
                    return nint.Zero;

                case WM_ERASEBKGND:
                    // Seed the HWND's own redirection surface with the window
                    // background colour before claiming the erase. The composited
                    // backends only ever draw into the DirectComposition layer, so
                    // without this the surface keeps its undefined allocation
                    // content; every region the composition layer leaves at
                    // alpha 0 — a client area that just grew past the last
                    // rendered frame, most visibly during a live resize — shows
                    // that surface through DWM's premultiplied blend as white.
                    window.EraseBackgroundToWindowColor(wParam);
                    return 1;

                case WM_PAINT:
                    window.OnPaint();
                    return nint.Zero;

                case EmptyStorageTimerMessage when (nuint)wParam == EmptyStorageTimerId:
                    window.OnEmptyStorageTimer();
                    return nint.Zero;

                // Keyboard input
                case WM_KEYDOWN:
                    if (IsShellReservedVirtualKey(wParam))
                    {
                        break;
                    }

                    bool keyDownHandled = window.OnNativeKeyDown(wParam, lParam);
                    if (keyDownHandled || hWnd == nint.Zero)
                    {
                        return nint.Zero;
                    }
                    break;

                case WM_KEYUP:
                    if (IsShellReservedVirtualKey(wParam))
                    {
                        break;
                    }

                    bool keyUpHandled = window.OnNativeKeyUp(wParam, lParam);
                    if (keyUpHandled || hWnd == nint.Zero)
                    {
                        return nint.Zero;
                    }
                    break;

                case WM_SYSKEYDOWN:
                    bool sysKeyDownHandled = window.OnNativeKeyDown(wParam, lParam);
                    if (sysKeyDownHandled || hWnd == nint.Zero)
                    {
                        return nint.Zero;
                    }
                    break;

                case WM_SYSKEYUP:
                    bool sysKeyUpHandled = window.OnNativeKeyUp(wParam, lParam);
                    if (sysKeyUpHandled || hWnd == nint.Zero)
                    {
                        return nint.Zero;
                    }
                    break;

                case WM_CHAR:
                    window.OnChar(wParam, lParam);
                    return nint.Zero;

                // IME input
                case WM_IME_STARTCOMPOSITION:
                    if (window.CanHandleImeMessages())
                    {
                        window.OnImeStartComposition();
                        return nint.Zero;
                    }

                    break;

                case WM_IME_ENDCOMPOSITION:
                    if (window.CanHandleImeMessages() || InputMethod.IsComposing)
                    {
                        window.OnImeEndComposition();
                        return nint.Zero;
                    }

                    break;

                case WM_IME_COMPOSITION:
                    if (window.CanHandleImeMessages() && window.OnImeComposition(lParam))
                    {
                        return nint.Zero;
                    }

                    break;

                case WM_IME_CHAR:
                    // IME character - let it fall through to default processing
                    // or handle specially if needed
                    break;

                case WM_IME_SETCONTEXT:
                    // When the focused element disallows IME (read-only text controls),
                    // swallow the activation so DefWindowProc does not show the IME
                    // composition / candidate window. The IME context itself is detached
                    // in UpdateInputMethodAssociation; intercepting this message stops the
                    // candidate list that Microsoft Pinyin (and other IMEs) would otherwise
                    // pop up despite the detached context. Editable targets fall through so
                    // the IME UI keeps working normally.
                    if (!window.CanHandleImeMessages())
                    {
                        return nint.Zero;
                    }

                    break;

                // Cursor
                case WM_SETCURSOR:
                    if (window.OnSetCursor(lParam))
                    {
                        return 1; // Return TRUE to indicate we handled the message
                    }
                    break;

                // Mouse input
                case Win32PointerInterop.WM_POINTERDOWN:
                case Win32PointerInterop.WM_POINTERUPDATE:
                case Win32PointerInterop.WM_POINTERUP:
                    window.OnPointerMessage(msg, wParam, lParam);
                    return nint.Zero;

                case Win32PointerInterop.WM_POINTERWHEEL:
                case Win32PointerInterop.WM_POINTERHWHEEL:
                    window.OnPointerWheel(wParam, lParam);
                    return nint.Zero;

                case Win32PointerInterop.WM_POINTERCAPTURECHANGED:
                    window.OnPointerCaptureChanged(wParam);
                    return nint.Zero;

                case WM_MOUSEMOVE:
                    if (Win32PointerInterop.IsPromotedMouseMessage())
                    {
                        return nint.Zero;
                    }
                    window.OnMouseMove(wParam, lParam);
                    return nint.Zero;

                // NOTE: Do NOT filter promoted mouse messages here.
                // OnPointerMessage already returns early for Mouse-kind pointers,
                // so WM_xBUTTON* / WM_MOUSEWHEEL are the sole delivery path for
                // mouse clicks on systems with WM_POINTER support.
                case WM_LBUTTONDOWN:
                    window.OnMouseButtonDown(MouseButton.Left, wParam, lParam, clickCount: 1);
                    return nint.Zero;

                case WM_LBUTTONDBLCLK:
                    window.OnMouseButtonDown(MouseButton.Left, wParam, lParam, clickCount: 2);
                    return nint.Zero;

                case WM_LBUTTONUP:
                    window.OnMouseButtonUp(MouseButton.Left, wParam, lParam);
                    return nint.Zero;

                case WM_RBUTTONDOWN:
                    window.OnMouseButtonDown(MouseButton.Right, wParam, lParam, clickCount: 1);
                    return nint.Zero;

                case WM_RBUTTONDBLCLK:
                    window.OnMouseButtonDown(MouseButton.Right, wParam, lParam, clickCount: 2);
                    return nint.Zero;

                case WM_RBUTTONUP:
                    window.OnMouseButtonUp(MouseButton.Right, wParam, lParam);
                    return nint.Zero;

                case WM_MBUTTONDOWN:
                    window.OnMouseButtonDown(MouseButton.Middle, wParam, lParam, clickCount: 1);
                    return nint.Zero;

                case WM_MBUTTONDBLCLK:
                    window.OnMouseButtonDown(MouseButton.Middle, wParam, lParam, clickCount: 2);
                    return nint.Zero;

                case WM_MBUTTONUP:
                    window.OnMouseButtonUp(MouseButton.Middle, wParam, lParam);
                    return nint.Zero;

                case WM_MOUSEWHEEL:
                    window.OnMouseWheel(wParam, lParam);
                    return nint.Zero;

                case WM_MOUSELEAVE:
                    window.OnMouseLeave();
                    return nint.Zero;

                case WM_CAPTURECHANGED:
                    // lParam = 即将拿到捕获的窗口；等于自己时不算丢捕获，理由见 HandleNativeCaptureChanged。
                    if (lParam != hWnd)
                    {
                        window._nonClientMouseLeaveWindow = nint.Zero;
                        window.UpdateNativeCaptionForSnapHover(false);
                    }
                    window._inputDispatcher.HandleNativeCaptureChanged(lParam, hWnd);
                    return nint.Zero;

                case WM_CANCELMODE:
                    window.OnCancelMode();
                    return nint.Zero;

                case WM_ACTIVATE:
                    int activateState = (int)(wParam.ToInt64() & 0xFFFF);
                    window.OnActivateChanged(activateState, lParam);
                    break;

                case WM_ACTIVATEAPP:
                    // Unlike WM_ACTIVATE, this is process-wide. Every top-level HWND receives
                    // it, and Application de-duplicates those identical notifications.
                    Application.Current?.SetPlatformActivationState(wParam != nint.Zero);
                    break;

                case WM_SETFOCUS:
                    window.OnSetFocus();
                    // Notify UIA that this window received focus so Narrator can announce it.
                    // Routed through EventSink (instead of UiaAccessibilityBridge directly)
                    // so the UIAutomationCore.dll first-touch is gated on a real UIA client
                    // having attached via WM_GETOBJECT — otherwise the [DllImport] inside
                    // UiaClientsAreListening() forces UIAutomationCore + Oleacc to load on
                    // every process startup. Must be deferred either way: UIA COM calls
                    // during input-synchronous messages cause RPC_E_CANTCALLOUT.
                    if (OperatingSystem.IsWindows())
                    {
                        window.Dispatcher.BeginInvoke(() =>
                        {
                            var focusPeer = window.GetAutomationPeer();
                            if (focusPeer != null)
                                Jalium.UI.Automation.Peers.AutomationPeer.EventSink?.OnFocusChanged(focusPeer);
                        });
                    }
                    break;

                case WM_KILLFOCUS:
                    window.OnKillFocus(wParam);
                    break;

                case WM_SETTINGCHANGE:
                    SystemParameters.InvalidateWheelScrollLinesForInput();
                    Jalium.UI.Styling.CssMediaQuery.RefreshPointingDevices();
                    window.OnSystemSettingsChanged(EventArgs.Empty);
                    SystemParameters.NotifyStaticPropertyChanged(null);
                    break;
                case WM_THEMECHANGED:
                case WM_SYSCOLORCHANGE:
                    window.OnSystemSettingsChanged(EventArgs.Empty);
                    SystemParameters.NotifyStaticPropertyChanged(null);
                    break;

                case WM_DEVICECHANGE:
                    if (wParam == DBT_DEVNODES_CHANGED)
                        Jalium.UI.Styling.CssMediaQuery.RefreshPointingDevices();
                    break;

                case WM_QUERYENDSESSION:
                {
                    // lParam bit 0 set = shutdown, else logoff
                    var reason = (lParam.ToInt64() & 1) != 0
                        ? ReasonSessionEnding.Shutdown
                        : ReasonSessionEnding.Logoff;
                    var args = new SessionEndingCancelEventArgs(reason);
                    // Window-level handler first, then application-level so either
                    // can cancel the end-session request.
                    window.OnSessionEnding(args);
                    Application.Current?.RaiseSessionEnding(args);
                    // Return 0 to prevent, non-zero to allow
                    return args.Cancel ? nint.Zero : 1;
                }

                case WM_ENDSESSION:
                    if (wParam != nint.Zero)
                    {
                        // Session is definitely ending — close gracefully
                        window.Close();
                    }
                    return nint.Zero;
            }
        }

        if (hWnd == nint.Zero)
        {
            return nint.Zero;
        }

        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void OnMouseLeave()
    {
        _inputDispatcher.HandleMouseLeave();
    }

    /// <summary>
    /// Handles window size changes. Width/height are physical pixels from WM_SIZE.
    /// </summary>
    private void OnSizeChanged(int physicalWidth, int physicalHeight)
    {
        if (physicalWidth <= 0 || physicalHeight <= 0)
        {
            return;
        }

        // Preserve the authoritative physical client size. Reconstructing it
        // later from DIPs is lossy at fractional DPI scales (for example,
        // (115 / 1.75) * 1.75 can evaluate to 114.999... and truncate to 114).
        _latestPhysicalClientWidth = physicalWidth;
        _latestPhysicalClientHeight = physicalHeight;

        // Width/Height can already contain a programmatic or automatic size
        // request. Compare accepted logical sizes so its native acknowledgement
        // still publishes one event, with stable DIPs across scale changes.
        var previousSize = _lastAcceptedClientSize ?? new Size(
            ActualWidth > 0 ? ActualWidth : double.IsFinite(Width) ? Width : 0,
            ActualHeight > 0 ? ActualHeight : double.IsFinite(Height) ? Height : 0);
        var acceptedSize = new Size(physicalWidth / _dpiScale, physicalHeight / _dpiScale);
        _lastAcceptedClientSize = acceptedSize;

        // Convert physical pixels to DIPs for layout
        _isSyncingPlatformSize = true;
        try
        {
            SetCurrentWindowGeometryValue(WidthProperty, acceptedSize.Width);
            SetCurrentWindowGeometryValue(HeightProperty, acceptedSize.Height);
        }
        finally { _isSyncingPlatformSize = false; }

        // Always use WM_SIZE client dimensions as the single source of truth.
        // This keeps layout and swapchain size stable during drag resize.
        TryResizeRenderTarget(physicalWidth, physicalHeight, "OnSizeChanged");

        // A new logical viewport needs a full frame even when D3D12 can retain its
        // monitor-sized buffers. Capacity growth and the other backends may also
        // discard their images, so partial dirty rendering is never sufficient here.
        RequestFullInvalidation();

        bool widthChanged = previousSize.Width != acceptedSize.Width;
        bool heightChanged = previousSize.Height != acceptedSize.Height;
        if (widthChanged || heightChanged)
        {
            // Android also sends Resize when a surface is reattached at the same
            // size. Preserve the user's scroll position in that case. A real
            // rotation or split-screen resize can obscure the active editor even
            // when the keyboard insets haven't changed.
            if (OperatingSystem.IsAndroid() && TryGetImeTarget(out _, out _))
                _focusVisibilityPending = true;

            OnSizeChanged(new SizeChangedEventArgs(previousSize, acceptedSize, widthChanged, heightChanged));
        }
    }

    // ── Swap-chain resize serialization (0xC000041D fix) ────────────────────
    // Root cause of the "resize too fast" crash: during a drag-resize the OS
    // delivers WM_SIZE / WM_WINDOWPOSCHANGED as *sent* messages that reenter
    // this WndProc through KiUserCallbackDispatcher — including while we are in
    // the middle of a RenderFrame (between BeginDraw and EndDraw). Resizing the
    // swap chain there makes the native backend AbortFrame()+ResizeBuffers() out
    // from under the still-running managed frame, which then keeps issuing draw
    // commands into freed back buffers → AccessViolation. An AVE is a corrupted-
    // state exception that NEITHER the inner nor the outer WndProc catch(Exception)
    // can intercept (the CLR does not deliver CSEs to managed handlers by
    // default), so it escapes the user callback and Windows raises
    // STATUS_FATAL_USER_CALLBACK_EXCEPTION (0xC000041D).
    //
    // Fix: never touch the swap chain while a frame is in flight. A resize that
    // arrives at an unsafe moment is stashed and applied at the next safe point
    // (after layout at the final safe point before BeginDraw — see
    // FlushPendingRenderTargetResize).
    private enum RenderTargetResizeCommitResult
    {
        Completed,
        Deferred,
        Unavailable
    }

    private bool _resizeInProgress;
    private bool _hasPendingResize;
    private int _pendingResizeWidth;
    private int _pendingResizeHeight;
    private long _pendingResizeVersion;
    private int _latestPhysicalClientWidth;
    private int _latestPhysicalClientHeight;
    private Size? _lastAcceptedClientSize;

    private (int Width, int Height) GetFinalPhysicalResizeSize()
    {
        if (_hasPendingResize)
        {
            return (_pendingResizeWidth, _pendingResizeHeight);
        }

        if (_latestPhysicalClientWidth > 0 && _latestPhysicalClientHeight > 0)
        {
            return (_latestPhysicalClientWidth, _latestPhysicalClientHeight);
        }

        // Defensive startup fallback for a window that enters/exits a move loop
        // before receiving its first non-zero WM_SIZE.
        return (
            Math.Max(1, (int)Math.Round(Width * _dpiScale, MidpointRounding.AwayFromZero)),
            Math.Max(1, (int)Math.Round(Height * _dpiScale, MidpointRounding.AwayFromZero)));
    }

    private void QueueLatestRenderTargetResize(
        int physicalWidth,
        int physicalHeight)
    {
        _pendingResizeWidth = physicalWidth;
        _pendingResizeHeight = physicalHeight;
        unchecked { _pendingResizeVersion++; }
        _hasPendingResize = true;

        // RequestFullInvalidation records state but does not itself schedule a
        // frame. Wake the normal frame pipeline so a Busy/park-failed resize
        // cannot remain pending until the next unrelated input event.
        RequestFullInvalidation();
        InvalidateWindow();
    }

    private void AcknowledgeCommittedRenderThreadResize()
    {
        if (!_hasPendingResize)
        {
            return;
        }

        long committedVersion = Interlocked.Read(ref _rtCommittedResizeVersion);
        if (committedVersion != _pendingResizeVersion)
        {
            return;
        }

        _hasPendingResize = false;
    }

    private void TryResizeRenderTarget(int physicalWidth, int physicalHeight, string stage)
    {
        if (physicalWidth <= 0 || physicalHeight <= 0)
            return;

        // Latest-size-wins. Interactive WM_SIZE messages update managed layout
        // immediately. A D3D12 composition target can advance its logical viewport
        // inside an existing reserved allocation; the normal HWND target coalesces
        // ResizeBuffers to a safe frame boundary like the other native-window
        // backends.
        QueueLatestRenderTargetResize(physicalWidth, physicalHeight);

        // The render worker owns the D3D12 target for its entire lifetime. Keep
        // WM_SIZE fully real-time (managed Width/Height and layout are already
        // current), but hand the native logical-viewport transition to the next
        // captured frame instead of parking the worker from the UI thread.
        if (_rtActive || _renderThread?.IsAlive == true)
        {
            if (ResizeTraceEnabled) Debug.WriteLine($"[resize-trace] QUEUE-WORKER {physicalWidth}x{physicalHeight} stage={stage}");
            return;
        }

        // Defer if it is unsafe to touch the swap chain right now:
        //   • inside RenderFrame (a command list may be open), or
        //   • the render target is mid BeginDraw..EndDraw, or
        //   • another resize's native call is already in flight (reentrancy).
        // Stash the LATEST requested size; a scheduled frame flushes it safely.
        var rt = RenderTarget;
        bool canUpdateD3D12LogicalViewport =
            _isSizing &&
            !_insideWindowPosChanged &&
            rt?.Backend == RenderBackend.D3D12 &&
            ShouldUseCompositionRenderTarget();
        if ((_isSizing && !canUpdateD3D12LogicalViewport) ||
            _resizeInProgress ||
            HasRenderFlag(RenderFlag_Rendering) ||
            (rt != null && rt.IsDrawing))
        {
            if (ResizeTraceEnabled) Debug.WriteLine($"[resize-trace] DEFER {physicalWidth}x{physicalHeight} stage={stage} sizing={_isSizing} inProg={_resizeInProgress} rendering={HasRenderFlag(RenderFlag_Rendering)} drawing={rt?.IsDrawing}");
            return;
        }

        if (ResizeTraceEnabled) Debug.WriteLine($"[resize-trace] FLUSH-LATEST {physicalWidth}x{physicalHeight} stage={stage}");
        FlushPendingRenderTargetResize();
    }

    // Applies a resize that was deferred because it arrived mid-frame. MUST only
    // be called from a safe point — never between BeginDraw and EndDraw. Called
    // by RenderFrame after layout and just before it begins drawing.
    // 临时诊断（JALIUM_RESIZE_TRACE=1）：定位"拖拽中交换链不跟新尺寸"的断点。
    private static readonly bool ResizeTraceEnabled = IsEnvironmentSwitchEnabled("JALIUM_RESIZE_TRACE");

    // 临时诊断（JALIUM_PACING_TRACE=1）：定位"extPacing=1 但 Present 仍阻塞"
    // 的调度旁路——打印 pacing 激活分支与每次 BeginDraw 时的调度状态。
    private static readonly bool PacingTraceEnabled = IsEnvironmentSwitchEnabled("JALIUM_PACING_TRACE");
    private long _pacingTraceCount;

    private void FlushPendingRenderTargetResize()
    {
        if (!_hasPendingResize || _resizeInProgress)
            return;

        int w = _pendingResizeWidth;
        int h = _pendingResizeHeight;
        long version = _pendingResizeVersion;
        if (ResizeTraceEnabled) Debug.WriteLine($"[resize-trace] FLUSH {w}x{h}");
        var result = ApplyRenderTargetResize(w, h, "PendingResize");

        if (result == RenderTargetResizeCommitResult.Deferred)
        {
            // Keep the same request pending. The next frame boundary retries it
            // without manufacturing an EndDraw for a draw session we do not own.
            RequestFullInvalidation();
            InvalidateWindow();
            return;
        }

        // A reentrant WM_SIZE may have queued a newer size while the native size
        // transition ran. Complete only the version we actually attempted.
        if (_hasPendingResize && _pendingResizeVersion == version)
        {
            _hasPendingResize = false;
        }

        if (result == RenderTargetResizeCommitResult.Completed)
        {
            // The logical viewport changed even when D3D12 retained its larger
            // physical buffers. Force a full repaint at the committed size so
            // the newly visible region and responsive layout are both current.
            RequestFullInvalidation();
        }
    }

    private RenderTargetResizeCommitResult ApplyRenderTargetResize(
        int physicalWidth,
        int physicalHeight,
        string stage)
    {
        var renderTarget = RenderTarget;
        if (renderTarget == null || !renderTarget.IsValid)
        {
            // Render target not yet created (e.g., first RESIZE event on Android arrives
            // before EnsureRenderTarget succeeded). Try to create it now that we have
            // valid dimensions — Width/Height are already updated by the caller.
            EnsureRenderTarget();
            renderTarget = RenderTarget;
            if (renderTarget == null || !renderTarget.IsValid)
                return RenderTargetResizeCommitResult.Unavailable;
        }

        // Repeated same-size WM_SIZE/WM_EXITSIZEMOVE messages must not rebuild
        // backends whose size is already authoritative. Vulkan owns this guard
        // natively because an OUT_OF_DATE WSI can require a same-size rebuild.
        if (renderTarget.Backend != RenderBackend.Vulkan &&
            renderTarget.Width == physicalWidth && renderTarget.Height == physicalHeight)
        {
            if (ResizeTraceEnabled) Debug.WriteLine($"[resize-trace] SKIP-SAME-SIZE {physicalWidth}x{physicalHeight} stage={stage}");
            return RenderTargetResizeCommitResult.Completed;
        }

        // Reentrancy gate for the actual native call. While this is set, both
        // TryResizeRenderTarget and RenderFrame defer rather than touch the swap
        // chain — see their guards.
        _resizeInProgress = true;

        // Park the render thread before changing the native target size. A D3D12
        // composition target may only change its 1:1 clip, while the normal HWND
        // target uses ResizeBuffers and discards the old buffers.
        // (No-op when the render thread is disabled, which is the default.)
        // FIX #5: if it didn't park in time (a hung present), do NOT ResizeBuffers
        // under an in-flight frame — skip this resize and let a later tick retry.
        if (!RequestRenderThreadIdle())
        {
            ResumeRenderThread();
            _resizeInProgress = false;
            if (ResizeTraceEnabled) Debug.WriteLine($"[resize-trace] PARK-BUSY {physicalWidth}x{physicalHeight} stage={stage}");
            return RenderTargetResizeCommitResult.Deferred;
        }
        try
        {
            if (renderTarget.IsDrawing)
            {
                if (!renderTarget.IsDrawingOwnedByCurrentThread)
                {
                    if (ResizeTraceEnabled) Debug.WriteLine($"[resize-trace] DRAWING-OTHER-THREAD {physicalWidth}x{physicalHeight} stage={stage}");
                    return RenderTargetResizeCommitResult.Deferred;
                }

                if (ResizeTraceEnabled) Debug.WriteLine($"[resize-trace] CLOSE-OWNED-DRAW {physicalWidth}x{physicalHeight} stage={stage}");
                renderTarget.EndDraw();
            }

            _debugHud.OnResize();
            if (ResizeTraceEnabled) Debug.WriteLine($"[resize-trace] NATIVE-RESIZE {physicalWidth}x{physicalHeight} stage={stage}");
            // Drop handshake serials BEFORE the native resize, and only when
            // the resize actually rebuilds the swap chain: ResizeBuffers (and
            // the latency re-assert after it) leaves the waitable's signal
            // count in an unspecified state, so a retire callback that fires
            // mid-resize must not be able to pop a serial the resize is about
            // to invalidate. Keeping the swap-chain allocation alone does not
            // guarantee this: native may also restart its present queue. Keep
            // serials only when the backend guarantees that pairing survives.
            bool resizePreservesPendingPresents =
                renderTarget.ResizePreservesPendingPresents(physicalWidth, physicalHeight);
            if (!resizePreservesPendingPresents)
            {
                ResetPresentHandshakeQueue();
            }
            var resizeResult = renderTarget.Resize(physicalWidth, physicalHeight);
            if (resizeResult == JaliumResult.Busy)
            {
                // Native still sees an open back-buffer reference. Preserve the
                // pending version and retry only from another frame boundary.
                if (ResizeTraceEnabled) Debug.WriteLine($"[resize-trace] NATIVE-RESIZE BUSY→deferred {physicalWidth}x{physicalHeight} stage={stage}");
                return RenderTargetResizeCommitResult.Deferred;
            }
            if (ResizeTraceEnabled) Debug.WriteLine($"[resize-trace] NATIVE-RESIZE OK rt={renderTarget.Width}x{renderTarget.Height}");
            // Capacity growth leaves the frame-latency waitable's signal count in
            // an unspecified state because in-flight presents were discarded.
            // Re-credit optimistically; a clip-only resize reaches the same clamp,
            // where this is harmless because the credit cap is one.
            ReturnSwapCreditAfterFailedPresent();
            return RenderTargetResizeCommitResult.Completed;
        }
        catch (RenderPipelineException ex)
        {
            if (TryRecoverFromRenderPipelineFailure(ex, stage))
            {
                // Recovery replaced the render target — void any per-result
                // EndDraw failure run recorded against the retired one.
                ResetEndDrawInvalidStateTracking();
                return RenderTargetResizeCommitResult.Completed;
            }

            if (IsRecoverableRenderPipelineException(ex))
            {
                ScheduleRenderRecoveryRetry();
                return RenderTargetResizeCommitResult.Deferred;
            }

            LogRenderFailure(ex, stage);
            return RenderTargetResizeCommitResult.Unavailable;
        }
        finally
        {
            ResumeRenderThread();
            _resizeInProgress = false;
        }
    }

    private static bool IsRecoverableRenderPipelineException(RenderPipelineException exception)
        => exception.Result is JaliumResult.DeviceLost
            or JaliumResult.InvalidState
            or JaliumResult.ResourceCreationFailed
            || (exception.Result == JaliumResult.Unknown &&
                string.Equals(exception.Stage, "Create", StringComparison.OrdinalIgnoreCase));

    private static bool IsRecoverableRenderPipelineFailure(JaliumResult result, string stage)
        => result is JaliumResult.DeviceLost
            or JaliumResult.InvalidState
            or JaliumResult.ResourceCreationFailed
            || (result == JaliumResult.Unknown &&
                string.Equals(stage, "Create", StringComparison.OrdinalIgnoreCase));

    private bool TryRecoverFromRenderPipelineFailure(RenderPipelineException exception, string stage)
    {
        if (!IsRecoverableRenderPipelineException(exception) ||
            Handle == nint.Zero ||
            _isClosing ||
            _renderRecoveryInProgress)
        {
            return false;
        }

        _renderRecoveryInProgress = true;
        // A recovered target must start with a fresh render worker and drawing
        // context. Joining the old worker is stronger than merely parking it:
        // after this point it cannot resume and touch either the retired target
        // or a newly-created drawing context.
        if (!StopRenderThread())
        {
            _renderRecoveryInProgress = false;
            ScheduleRenderRecoveryRetry(escalateBackoff: false);
            return false;
        }

        bool recovered = false;
        try
        {
            // A capture recorded before the device-loss boundary can contain
            // retained-layer/effect commands whose native handles belong to the
            // failed context. The render thread is parked and this callback runs
            // on the publishing (UI) thread, so discard that queued capture before
            // retiring the old target. Recovery already requests a full repaint;
            // the next capture is rebuilt entirely against the replacement device.
            ClearPendingRenderThreadCapture();

            RenderBackend failedBackend = RenderTarget?.Backend ?? RenderBackend.Auto;
            if (failedBackend == RenderBackend.Auto &&
                Enum.TryParse<RenderBackend>(exception.Backend, ignoreCase: true, out var parsedBackend))
            {
                failedBackend = parsedBackend;
            }

            // Retained GPU layers bake textures on the failed device. Evict the
            // whole tree's handles and destroy them through the OLD render
            // target NOW, while its backend graveyard still exists (a removed
            // device's fence reads completed, so reclamation never blocks).
            // Skipping this would composite stale-device textures into the new
            // device's first frame (the original GPU-switch AV signature), and
            // draining later would destroy the handles on the NEW target whose
            // backend pointer they don't belong to.
            Visual.ReleaseRetainedLayersRecursive(this);
            ReleaseDrawingContextBeforeRenderTargetDisposal(clearAllCaches: true);

            // The registered swap wait targets the waitable HANDLE that
            // RenderTarget.Dispose is about to close — unregister first
            // (waiting on a closed handle is undefined behaviour).
            StopExternalPresentPacing();
            RenderTarget?.Dispose();
            RenderTarget = null;

            if (exception.Result == JaliumResult.DeviceLost &&
                _consecutiveRecoverableRenderFailures >= DeviceLostBackendFallbackThreshold &&
                failedBackend != RenderBackend.Auto)
            {
                if (!TryAdvanceRenderBackendFallback(failedBackend) &&
                    failedBackend == RenderBackend.D3D12)
                {
                    EnableD3D12WarpFallback();
                }
            }

            bool forceNewContext = exception.Result == JaliumResult.DeviceLost ||
                string.Equals(exception.Stage, "Create", StringComparison.OrdinalIgnoreCase);
            EnsureRenderTarget(forceNewContext: forceNewContext);
            if (RenderTarget == null || !RenderTarget.IsValid)
            {
                return false;
            }

            lock (_dirtyLock)
            {
                _dirtyElements.Clear();
                _dirtyFreeRects.Clear();
                MarkFullInvalidationLocked();
            }

            InvalidateMeasure();
            ScheduleRenderRecoveryRetry(escalateBackoff: false);
            recovered = true;
            return true;
        }
        catch (RenderPipelineException recoveryException) when (IsRecoverableRenderPipelineException(recoveryException))
        {
            LogRenderFailure(recoveryException, $"{stage}:Recover");
            return false;
        }
        catch (Exception recoveryException)
        {
            LogRenderFailure(recoveryException, $"{stage}:Recover");
            return false;
        }
        finally
        {
            _renderRecoveryInProgress = false;
            if (recovered)
            {
                StartRenderThreadIfSupported();
            }
        }
    }

    private bool TryRecoverFromRenderPipelineFailure(JaliumResult result, string stage)
    {
        if (!IsRecoverableRenderPipelineFailure(result, stage) ||
            Handle == nint.Zero ||
            _isClosing ||
            _renderRecoveryInProgress)
        {
            return false;
        }

        _renderRecoveryInProgress = true;
        // Same stop-and-join ownership boundary as the exception overload.
        if (!StopRenderThread())
        {
            _renderRecoveryInProgress = false;
            ScheduleRenderRecoveryRetry(escalateBackoff: false);
            return false;
        }

        bool recovered = false;
        try
        {
            // See the exception overload above: no pre-recovery command stream
            // may be replayed after its creating device has been retired.
            ClearPendingRenderThreadCapture();

            RenderBackend failedBackend = RenderTarget?.Backend ?? RenderBackend.Auto;

            // Evict + drain retained layers on the OLD target before disposing
            // it (same rule as the exception-typed recovery overload above).
            Visual.ReleaseRetainedLayersRecursive(this);
            ReleaseDrawingContextBeforeRenderTargetDisposal(clearAllCaches: true);

            // Unregister the swap wait before Dispose closes its HANDLE
            // (same rule as the exception-typed recovery overload above).
            StopExternalPresentPacing();
            RenderTarget?.Dispose();
            RenderTarget = null;

            if (result == JaliumResult.DeviceLost &&
                _consecutiveRecoverableRenderFailures >= DeviceLostBackendFallbackThreshold &&
                failedBackend != RenderBackend.Auto)
            {
                if (!TryAdvanceRenderBackendFallback(failedBackend) &&
                    failedBackend == RenderBackend.D3D12)
                {
                    EnableD3D12WarpFallback();
                }
            }

            bool forceNewContext = result == JaliumResult.DeviceLost ||
                string.Equals(stage, "Create", StringComparison.OrdinalIgnoreCase);
            EnsureRenderTarget(forceNewContext: forceNewContext);
            if (RenderTarget == null || !RenderTarget.IsValid)
            {
                return false;
            }

            lock (_dirtyLock)
            {
                _dirtyElements.Clear();
                _dirtyFreeRects.Clear();
                MarkFullInvalidationLocked();
            }

            InvalidateMeasure();
            ScheduleRenderRecoveryRetry(escalateBackoff: false);
            recovered = true;
            return true;
        }
        catch (RenderPipelineException recoveryException) when (IsRecoverableRenderPipelineException(recoveryException))
        {
            LogRenderFailure(recoveryException, $"{stage}:Recover");
            return false;
        }
        catch (Exception recoveryException)
        {
            LogRenderFailure(recoveryException, $"{stage}:Recover");
            return false;
        }
        finally
        {
            _renderRecoveryInProgress = false;
            if (recovered)
            {
                StartRenderThreadIfSupported();
            }
        }
    }

    private void ScheduleRenderAfterRecovery()
    {
        if (Handle == nint.Zero || _dispatcher == null)
        {
            return;
        }

        if (TrySetRenderFlag(RenderFlag_Scheduled))
        {
            _dispatcher.BeginInvokeCritical(ProcessRender);
        }
    }

    /// <summary>
    /// Replays a frame that the native backend intentionally abandoned while its
    /// device is still healthy. InvalidState at End means the command list/frame
    /// was already closed or aborted (for example by a serialized resize); it is
    /// not evidence that the render target or device must be rebuilt.
    /// </summary>
    private void ScheduleDroppedFrameRetry()
    {
        RequestFullInvalidation();
        ScheduleRenderAfterRecovery();
    }

    /// <summary>
    /// Counts one EndDraw InvalidState frame and reports whether the run of
    /// consecutive failures just reached <see cref="EndDrawInvalidStateEscalationFrames"/>.
    /// The count restarts on escalation, so the NEXT escalation again requires a
    /// full uninterrupted run. Callable from the UI thread or the render worker.
    /// </summary>
    private bool NoteEndDrawInvalidStateFrame()
    {
        if (Interlocked.Increment(ref _consecutiveEndDrawInvalidStateFrames) <
            EndDrawInvalidStateEscalationFrames)
        {
            return false;
        }

        Interlocked.Exchange(ref _consecutiveEndDrawInvalidStateFrames, 0);
        return true;
    }

    /// <summary>
    /// Counts one EndDraw PresentFailed frame and reports whether the run of
    /// consecutive failures just reached <see cref="PresentFailedEscalationFrames"/>.
    /// Same restart-on-escalation contract as <see cref="NoteEndDrawInvalidStateFrame"/>.
    /// </summary>
    private bool NotePresentFailedFrame()
    {
        if (Interlocked.Increment(ref _consecutivePresentFailedFrames) <
            PresentFailedEscalationFrames)
        {
            return false;
        }

        Interlocked.Exchange(ref _consecutivePresentFailedFrames, 0);
        return true;
    }

    /// <summary>
    /// Shared reset point for the per-result EndDraw failure runs (InvalidState
    /// and PresentFailed). Called on every successfully presented frame and
    /// after a DeviceLost/ResourceCreationFailed recovery replaces the render
    /// target — a fresh target must not inherit a retired target's failure run.
    /// </summary>
    private void ResetEndDrawInvalidStateTracking()
    {
        Interlocked.Exchange(ref _consecutiveEndDrawInvalidStateFrames, 0);
        Interlocked.Exchange(ref _consecutivePresentFailedFrames, 0);
        // Concurrency note: this reset CAN race the UI-thread escalation
        // writers (RecoverFromPersistentEndDrawInvalidState /
        // RecoverFromPersistentPresentFailed) — e.g. a render-worker success
        // presented between a failure run reaching its threshold and the
        // marshalled escalation actually running. The race is benign: at worst
        // the rebuilt-once flag is cleared early (one extra render-target
        // rebuild before the backend fallback rung) or set against an already
        // healthy target (the next escalation needs a brand-new full failure
        // run anyway). Neither outcome loses the escalation ladder — it only
        // shifts it by one recovery cycle.
        _endDrawInvalidStateRebuildAttempted = false;
        _presentFailedRebuildAttempted = false;
    }

    /// <summary>
    /// Escalation for a target whose EndDraw fails with InvalidState every
    /// frame. First full failure run: dispose and recreate the render target
    /// (same recovery funnel device loss uses). Second full run after that
    /// rebuild: advance the backend fallback order (e.g. Vulkan → Software)
    /// and rebuild on the fallback backend — EnsureRenderTarget enforces an
    /// explicit backend override against the current context, so the fallback
    /// takes effect without a forced context replace. UI thread only.
    /// </summary>
    private void RecoverFromPersistentEndDrawInvalidState()
    {
        if (Handle == nint.Zero || _isClosing)
        {
            return;
        }

        bool firstEscalation = !_endDrawInvalidStateRebuildAttempted;
        if (firstEscalation)
        {
            Debug.WriteLine(
                $"[EndDraw] {EndDrawInvalidStateEscalationFrames} consecutive InvalidState frames; rebuilding render target");
        }
        else
        {
            var failedBackend = RenderTarget?.Backend ?? RenderBackend.Auto;
            if (failedBackend != RenderBackend.Auto &&
                TryAdvanceRenderBackendFallback(failedBackend))
            {
                Debug.WriteLine(
                    $"[EndDraw] InvalidState persists after render-target rebuild; backend fallback {failedBackend} -> {_renderBackendOverride}");
            }
            else
            {
                Debug.WriteLine(
                    "[EndDraw] InvalidState persists after render-target rebuild; no further backend fallback available");
            }
        }

        lock (_dirtyLock)
        {
            MarkFullInvalidationLocked();
        }

        if (TryRecoverFromRenderPipelineFailure(JaliumResult.InvalidState, "End"))
        {
            // Arm the fallback rung only after the rebuild actually ran: a
            // deferred recovery (park timeout, recovery already in progress,
            // rebuild exception) leaves the old target's problem unsolved, and
            // the NEXT full failure run must retry the rebuild rather than
            // skip straight to a backend downgrade.
            if (firstEscalation)
            {
                _endDrawInvalidStateRebuildAttempted = true;
            }
        }
        else
        {
            ScheduleRenderRecoveryRetry(escalateBackoff: false);
        }
    }

    /// <summary>
    /// Escalation for a target whose EndDraw fails with PresentFailed every
    /// frame (e.g. a software backend whose present-buffer lock keeps failing).
    /// Mirrors <see cref="RecoverFromPersistentEndDrawInvalidState"/>: first
    /// full failure run rebuilds the render target; a second full run after a
    /// completed rebuild advances the backend fallback order. When no further
    /// fallback exists (software is already the floor) the rebuild cadence
    /// simply continues. UI thread only — PresentFailed is produced exclusively
    /// by the inline (externally paced) present path.
    /// </summary>
    private void RecoverFromPersistentPresentFailed()
    {
        if (Handle == nint.Zero || _isClosing)
        {
            return;
        }

        bool firstEscalation = !_presentFailedRebuildAttempted;
        if (firstEscalation)
        {
            Debug.WriteLine(
                $"[Present] {PresentFailedEscalationFrames} consecutive PresentFailed frames; rebuilding render target");
        }
        else
        {
            var failedBackend = RenderTarget?.Backend ?? RenderBackend.Auto;
            if (failedBackend != RenderBackend.Auto &&
                TryAdvanceRenderBackendFallback(failedBackend))
            {
                Debug.WriteLine(
                    $"[Present] PresentFailed persists after render-target rebuild; backend fallback {failedBackend} -> {_renderBackendOverride}");
            }
            else
            {
                Debug.WriteLine(
                    "[Present] PresentFailed persists after render-target rebuild; no further backend fallback available");
            }
        }

        lock (_dirtyLock)
        {
            MarkFullInvalidationLocked();
        }

        // TryRecoverFromRenderPipelineFailure gates on the recoverable-result
        // whitelist, which deliberately excludes PresentFailed so that a single
        // PresentFailed frame stays a no-rebuild hiccup on every other path.
        // Enter the shared rebuild funnel through its InvalidState door: the
        // recovery this escalation needs is identical (park/join the render
        // worker, dispose the target, EnsureRenderTarget honoring any backend
        // override, no forced context replace).
        if (TryRecoverFromRenderPipelineFailure(JaliumResult.InvalidState, "End"))
        {
            // Same completed-rebuild gate as the InvalidState escalation above.
            if (firstEscalation)
            {
                _presentFailedRebuildAttempted = true;
            }
        }
        else
        {
            ScheduleRenderRecoveryRetry(escalateBackoff: false);
        }
    }

    private void MarkRecoverableRenderFailure()
    {
        _consecutiveRecoverableRenderFailures = Math.Min(_consecutiveRecoverableRenderFailures + 1, 8);
        if (_consecutiveRecoverableRenderFailures <= 1)
        {
            _renderRecoveryRetryDelayMs = RenderRecoveryRetryInitialDelayMs;
            return;
        }

        _renderRecoveryRetryDelayMs = Math.Min(RenderRecoveryRetryMaxDelayMs, _renderRecoveryRetryDelayMs * 2);
    }

    private void ResetRenderRecoveryBackoff()
    {
        _consecutiveRecoverableRenderFailures = 0;
        _renderRecoveryRetryDelayMs = RenderRecoveryRetryInitialDelayMs;
        _renderRecoveryRetryTimer?.Stop();
    }

    private bool HandleRecoverableRenderPipelineFailure(RenderPipelineException exception, string stage)
    {
        if (!IsRecoverableRenderPipelineException(exception))
        {
            return false;
        }

        // The failed frame may have consumed a present credit at BeginDraw
        // without reaching a successful Present. This is the single funnel all
        // recoverable mid-frame failures pass through (the RenderFrame inner
        // catches return via here without touching the outer catch), so return
        // the credit here or the event-driven scheduler deadlocks when the
        // recovery is deferred (_renderRecoveryInProgress / park failure) and
        // no RT rebuild resets pacing. Over-return is harmless: the flag
        // saturates at 1 and a spurious credit degrades to one bounded DXGI
        // queue wait inside Present.
        ReturnSwapCreditAfterFailedPresent();

        // Preserve a full repaint request when a frame dies after we already
        // committed dirty state, so the eventual retry never resumes from a
        // partially-rendered dirty set.
        lock (_dirtyLock)
        {
            MarkFullInvalidationLocked();
        }

        MarkRecoverableRenderFailure();

        if (TryRecoverFromRenderPipelineFailure(exception, stage))
        {
            // Same rule as the End-result funnel: a successful recovery just
            // replaced the render target, so any InvalidState / PresentFailed
            // run accumulated against the retired target is void.
            ResetEndDrawInvalidStateTracking();
            return true;
        }

        ScheduleRenderRecoveryRetry(escalateBackoff: false);
        return true;
    }

    // Last-frame snapshot of the unified native path-stats struct. We diff
    // each ulong field against the next frame to publish per-frame deltas
    // to DevTools. The whole struct is grabbed in one P/Invoke so producers
    // (D3D12 / Vulkan) and the reader (managed) see a single atomic point.
    private Interop.NativeMethods.JaliumPathStats _prevPathStats;

    private void PublishPathCacheStatsFromNative()
    {
        Interop.NativeMethods.JaliumPathStats cur = default;
        try
        {
            unsafe
            {
                Interop.NativeMethods.QueryPathStats(&cur);
            }
        }
        catch
        {
            // Backend not loaded / DLL missing — skip stats this frame.
            return;
        }
        var prev = _prevPathStats;
        _prevPathStats = cur;

        Jalium.UI.Diagnostics.RenderDiagnostics.PublishPathCacheStats(
            new Jalium.UI.Diagnostics.RenderDiagnostics.PathCacheFrameStats
            {
                Timestamp            = DateTime.Now,
                StrokeHits           = (long)(cur.StrokeHits           - prev.StrokeHits),
                StrokeMisses         = (long)(cur.StrokeMisses         - prev.StrokeMisses),
                FillHits             = (long)(cur.FillHits             - prev.FillHits),
                FillMisses           = (long)(cur.FillMisses           - prev.FillMisses),
                StrokeRectsTotal     = (long)(cur.StrokeRects          - prev.StrokeRects),
                FillRectsTotal       = (long)(cur.FillRects            - prev.FillRects),
                GeometryHits         = (long)(cur.GeometryHits         - prev.GeometryHits),
                GeometryMisses       = (long)(cur.GeometryMisses       - prev.GeometryMisses),
                FlattenNs            = (long)(cur.FlattenNs            - prev.FlattenNs),
                FlattenInputSegments = (long)(cur.FlattenInputSegments - prev.FlattenInputSegments),
                FlattenOutputVerts   = (long)(cur.FlattenOutputVerts   - prev.FlattenOutputVerts),
                TriangulateNs        = (long)(cur.TriangulateNs        - prev.TriangulateNs),
                TriangulateOk        = (long)(cur.TriangulateOk        - prev.TriangulateOk),
                TriangulateFail      = (long)(cur.TriangulateFail      - prev.TriangulateFail),
                CacheEvictions       = (long)(cur.CacheEvictions       - prev.CacheEvictions),
            });

        // Bitmap upload telemetry — same diff-from-last-frame pattern, now
        // through the unified core ABI (jalium_query_bitmap_stats). Single
        // struct grab so all 9 counters move in lockstep.
        Interop.NativeMethods.JaliumBitmapStats curBmp = default;
        try
        {
            unsafe
            {
                Interop.NativeMethods.QueryBitmapStats(&curBmp);
            }
        }
        catch
        {
            return;
        }
        var prevBmp = _prevBitmapStats;
        _prevBitmapStats = curBmp;

        // Managed-side downscale cache evictions ride alongside native cache
        // evictions in the unified CacheEvictions field — DevTools doesn't
        // need to distinguish the source.
        long managedDownscaleEvictions = Jalium.UI.Diagnostics.RenderDiagnostics.BitmapDownscaleEvictionsTotal;
        long deltaManagedEvictions = managedDownscaleEvictions - _prevBitmapDownscaleEvictions;
        _prevBitmapDownscaleEvictions = managedDownscaleEvictions;

        Jalium.UI.Diagnostics.RenderDiagnostics.PublishBitmapUploadStats(
            new Jalium.UI.Diagnostics.RenderDiagnostics.BitmapUploadFrameStats
            {
                Timestamp           = DateTime.Now,
                UploadCount         = (long)(curBmp.UploadCount         - prevBmp.UploadCount),
                UploadBytes         = (long)(curBmp.UploadBytes         - prevBmp.UploadBytes),
                FastPathHits        = (long)(curBmp.FastPathHits        - prevBmp.FastPathHits),
                DynamicReuses       = (long)(curBmp.DynamicReuses       - prevBmp.DynamicReuses),
                MemcmpShortCircuits = (long)(curBmp.MemcmpShortCircuits - prevBmp.MemcmpShortCircuits),
                GpuResidentBytes    = curBmp.GpuResidentBytes - prevBmp.GpuResidentBytes,
                AtlasHits           = (long)(curBmp.AtlasHits           - prevBmp.AtlasHits),
                CacheEvictions      = (long)(curBmp.CacheEvictions      - prevBmp.CacheEvictions)
                                       + deltaManagedEvictions,
            });
    }

    // Unified bitmap stats last-frame snapshot — single struct (the C ABI
    // returns the whole thing in one call so producers and reader observe
    // a consistent atomic point).
    private Interop.NativeMethods.JaliumBitmapStats _prevBitmapStats;
    private long _prevBitmapDownscaleEvictions;

    // Unified text stats last-frame snapshot.  Same pattern as path / bitmap:
    // diff against the next call to publish per-frame deltas.
    private Interop.NativeMethods.JaliumTextStats _prevTextStats;

    private void PublishTextCacheStatsFromNative()
    {
        Interop.NativeMethods.JaliumTextStats cur = default;
        try
        {
            unsafe
            {
                Interop.NativeMethods.QueryTextStats(&cur);
            }
        }
        catch
        {
            return;
        }
        var prev = _prevTextStats;
        _prevTextStats = cur;

        Jalium.UI.Diagnostics.RenderDiagnostics.PublishTextCacheStats(
            new Jalium.UI.Diagnostics.RenderDiagnostics.TextCacheFrameStats
            {
                Timestamp          = DateTime.Now,
                LayoutHits         = (long)(cur.LayoutHits         - prev.LayoutHits),
                LayoutMisses       = (long)(cur.LayoutMisses       - prev.LayoutMisses),
                LayoutEvictions    = (long)(cur.LayoutEvictions    - prev.LayoutEvictions),
                InstanceHits       = (long)(cur.InstanceHits       - prev.InstanceHits),
                InstanceMisses     = (long)(cur.InstanceMisses     - prev.InstanceMisses),
                InstanceEvictions  = (long)(cur.InstanceEvictions  - prev.InstanceEvictions),
                GlyphRasterHits    = (long)(cur.GlyphRasterHits    - prev.GlyphRasterHits),
                GlyphRasterMisses  = (long)(cur.GlyphRasterMisses  - prev.GlyphRasterMisses),
                AtlasResets        = (long)(cur.AtlasResets        - prev.AtlasResets),
                DrawTextCalls      = (long)(cur.DrawTextCalls      - prev.DrawTextCalls),
                EmittedGlyphs      = (long)(cur.EmittedGlyphs      - prev.EmittedGlyphs),
                EmittedDecorations = (long)(cur.EmittedDecorations - prev.EmittedDecorations),
            });
    }

    // Retained-cache last-frame snapshots — Visual.s_retainedCache* are global
    // counters incremented by every Visual that runs RenderDirect this frame.
    private long _prevRetainedRecords;
    private long _prevRetainedReplays;
    private long _prevRetainedBypasses;

    private void PublishRetainedCacheStatsFromManaged()
    {
        long records  = Visual.RetainedCacheRecordsTotal;
        long replays  = Visual.RetainedCacheReplaysTotal;
        long bypasses = Visual.RetainedCacheBypassesTotal;
        long deltaR   = records  - _prevRetainedRecords;
        long deltaRP  = replays  - _prevRetainedReplays;
        long deltaB   = bypasses - _prevRetainedBypasses;
        _prevRetainedRecords  = records;
        _prevRetainedReplays  = replays;
        _prevRetainedBypasses = bypasses;
        Jalium.UI.Diagnostics.RenderDiagnostics.PublishRetainedCacheStats(
            new Jalium.UI.Diagnostics.RenderDiagnostics.RetainedCacheFrameStats
            {
                Timestamp = DateTime.Now,
                Records  = deltaR,
                Replays  = deltaRP,
                Bypasses = deltaB,
            });
    }

    private bool CompleteEndDrawOrHandleFailure()
    {
        var renderTarget = RenderTarget;
        if (renderTarget == null || !renderTarget.IsValid)
        {
            return false;
        }

        JaliumResult endResult = renderTarget.TryEndDraw();
        if (endResult == JaliumResult.Ok)
        {
            RecordSuccessfulPresent();
            ScheduleEmptyStorageCompaction(renderTarget);
            _debugHud.OnEndDraw();
            // This frame's BeginDraw blocking wait (swap-chain frame-latency
            // waitable + GPU fence) in ns — peeled out of the "BeginDraw"
            // DRAW-API row below so a multi-ms wait doesn't masquerade as CPU
            // work. Filled inside the gpuStats block; stays 0 when unavailable.
            long beginBlockingWaitNs = 0;
            // This frame's Present blocking time in ns — peeled out of the
            // "EndDraw" DRAW-API row the same way. Under a slow compositor a
            // vsync-aligned Present stalls for the whole DWM buffer-retire
            // interval; without the split that stall reads as EndDraw CPU work.
            long presentBlockNs = 0;
            if (Jalium.UI.Diagnostics.HoverTrace.Enabled)
                Jalium.UI.Diagnostics.RenderDiagnostics.ApiStatsEnabled = true;
            bool publishDiagnostics = Jalium.UI.Diagnostics.RenderDiagnostics.ApiStatsEnabled &&
                Jalium.UI.Diagnostics.RenderDiagnostics.ShouldPublishFor(this);
            bool cacheSwapBufferCount = Volatile.Read(ref _lastSwapBufferCount) == 0 &&
                RequiresBackBufferConvergence(renderTarget.Backend, renderTarget.SupportsPartialPresentation);
            // Metal's resource snapshot walks its GPU heaps and textures. Sample
            // only for diagnostics, with a one-time D3D12 read to size the idle flush.
            GpuResourceStats gpuStats = default;
            bool hasGpuStats = (publishDiagnostics || cacheSwapBufferCount) &&
                renderTarget.TryQueryGpuStats(out gpuStats);
            if (cacheSwapBufferCount && ReferenceEquals(RenderTarget, renderTarget))
                Volatile.Write(ref _lastSwapBufferCount, Math.Max(DefaultSwapBufferCount, gpuStats.SwapBufferCount));

            if (publishDiagnostics && hasGpuStats)
            {
                Jalium.UI.Diagnostics.RenderDiagnostics.PublishGpuSnapshot(
                    gpuStats.GlyphSlotsUsed, gpuStats.GlyphSlotsTotal, gpuStats.GlyphBytes,
                    gpuStats.PathEntries, gpuStats.PathBytes,
                    gpuStats.TextureCount, gpuStats.TextureBytes,
                    gpuStats.VelloDispatchCount,
                    gpuStats.SoftwareRasterNs,
                    gpuStats.SoftwarePixelsVisited,
                    gpuStats.SoftwarePixelsBlended,
                    gpuStats.SoftwareAaSamples,
                    gpuStats.SoftwareClipRejectedPixels,
                    gpuStats.SoftwareParallelNs,
                    gpuStats.SoftwareCacheBytes,
                    gpuStats.SoftwareEffectCacheHits,
                    gpuStats.SoftwareEffectCacheMisses,
                    gpuStats.SoftwareWorkerCount,
                    gpuStats.SoftwareWorkerUtilizationPermille,
                    gpuStats.SoftwareEffectCacheEntries,
                    gpuStats.SoftwareGradientCacheEntries);
                Jalium.UI.Diagnostics.RenderDiagnostics.PublishFramePacing(
                    gpuStats.FrameGpuWaitNs,
                    gpuStats.SwapBufferCount,
                    gpuStats.LastFramePresentToReadyNs,
                    gpuStats.FrameWaitableWaitNs);
                beginBlockingWaitNs = gpuStats.FrameWaitableWaitNs + gpuStats.FrameGpuWaitNs;
                presentBlockNs = gpuStats.PresentBlockNs;
            }
            // GPU breakdown via hardware timestamp queries — gated behind the
            // same ApiStatsEnabled flag the path/bitmap/retained queries use.
            // Backends without timestamp support return NOT_SUPPORTED here and
            // DevTools renders a "—" placeholder.
            if (QueryWindowGpuTiming(renderTarget, publishDiagnostics, out var gpuTiming) && publishDiagnostics)
            {
                Jalium.UI.Diagnostics.RenderDiagnostics.PublishGpuTiming(
                    gpuTiming.TimingValid,
                    gpuTiming.TotalGpuNs,
                    gpuTiming.SdfRectNs, gpuTiming.TextNs, gpuTiming.BitmapNs, gpuTiming.PathNs,
                    gpuTiming.BackdropNs, gpuTiming.LiquidGlassNs, gpuTiming.OtherNs,
                    gpuTiming.BatchCount);
                if (Jalium.UI.Diagnostics.HoverTrace.Enabled && gpuTiming.TimingValid)
                {
                    Jalium.UI.Diagnostics.HoverTrace.Gauge(Jalium.UI.Diagnostics.HoverTrace.G_GPU_TOTAL_US, gpuTiming.TotalGpuNs / 1000);
                    Jalium.UI.Diagnostics.HoverTrace.Gauge(Jalium.UI.Diagnostics.HoverTrace.G_GPU_OTHER_US, gpuTiming.OtherNs / 1000);
                    Jalium.UI.Diagnostics.HoverTrace.Gauge(Jalium.UI.Diagnostics.HoverTrace.G_GPU_PATH_US, gpuTiming.PathNs / 1000);
                    Jalium.UI.Diagnostics.HoverTrace.Gauge(Jalium.UI.Diagnostics.HoverTrace.G_GPU_SDF_US, gpuTiming.SdfRectNs / 1000);
                    Jalium.UI.Diagnostics.HoverTrace.Gauge(Jalium.UI.Diagnostics.HoverTrace.G_GPU_TEXT_US, gpuTiming.TextNs / 1000);
                    Jalium.UI.Diagnostics.HoverTrace.Gauge(Jalium.UI.Diagnostics.HoverTrace.G_GPU_BITMAP_US, gpuTiming.BitmapNs / 1000);
                }
            }
            // Per-frame draw-API call counters → DevTools Perf tab. Only
            // publishes when ApiStatsEnabled (set by the Perf tab while it's
            // visible) so production frames pay zero overhead.
            Jalium.UI.Diagnostics.RenderDiagnostics.PublishAndResetApiStats(
                publishDiagnostics, beginBlockingWaitNs, presentBlockNs);
            // Native path-rasterization cache hit/miss counters (D3D12 Impeller).
            // Cumulative atomics in native — diff against the previous frame's
            // values to get per-frame deltas.
            if (publishDiagnostics)
            {
                PublishPathCacheStatsFromNative();
                PublishTextCacheStatsFromNative();
                PublishRetainedCacheStatsFromManaged();
            }
            if (ResizeTraceEnabled) Debug.WriteLine($"[resize-trace] PRESENTED rt={renderTarget.Width}x{renderTarget.Height} win={Width:F0}x{Height:F0}");
            Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.PRESENT);
            _lastRenderTicks = Environment.TickCount64;
            ResetRenderRecoveryBackoff();
            ResetEndDrawInvalidStateTracking();
            // Pre-arm the swap wait right after a successful present: the DWM
            // retire signal then converts to a credit as soon as it lands, so a
            // continuous animation's next tick finds the credit already in hand
            // (inline fast path) instead of paying a miss → register → callback
            // → dispatch round-trip every frame. No-op when pacing is inactive;
            // a spare armed wait is harmless (the callback just banks the credit).
            if (_swapPacingActive) EnsureSwapWaitRegistered();
            return true;
        }

        // The frame consumed a present credit at BeginDraw but never reached a
        // successful Present — return the credit or the event-driven scheduler
        // waits forever for a DWM retire that will never come. (Recoverable and
        // throwing paths both end without a present; the RT-recreation path
        // also resets pacing state, making a double return harmless.)
        ReturnSwapCreditAfterFailedPresent();

        if (endResult == JaliumResult.PresentFailed)
        {
            // Transient Present failure (mode change, resize race) on a HEALTHY
            // device — native reports it (instead of swallowing it as Ok) only
            // under external pacing, precisely so the credit return above runs.
            // The device needs no recovery: repaint fully (the dropped frame
            // breaks the FLIP_SEQUENTIAL dirty-rect chain's assumption that the
            // previous frame reached the screen) and schedule a retry. No
            // RT rebuild, no backoff escalation, no exception — any of those
            // would turn a one-frame hiccup into a visible stall.
            //
            // Unless it happens EVERY frame: a full run of consecutive failures
            // escalates (log + render-target rebuild, then backend fallback —
            // see RecoverFromPersistentPresentFailed), so a permanently failing
            // present no longer spins black forever with zero evidence. The
            // escalation log doubles as the throttled trace: one line per
            // PresentFailedEscalationFrames-frame run. This branch deliberately
            // leaves the DEVICE_LOST backoff counter and the InvalidState run
            // untouched — their incidents are tracked independently.
            lock (_dirtyLock)
            {
                MarkFullInvalidationLocked();
            }

            if (NotePresentFailedFrame())
            {
                RecoverFromPersistentPresentFailed();
                return false;
            }

            ScheduleRenderRecoveryRetry(escalateBackoff: false);
            return false;
        }

        if (endResult == JaliumResult.InvalidState)
        {
            // The native frame has already been aborted/closed. Preserve the
            // same render target and retry a full frame; recreating it here turns
            // a transient command-state collision into an observable recovery.
            // A device that reports InvalidState EVERY frame never leaves this
            // branch, though — a full run of consecutive failures escalates to
            // an RT rebuild and then to a backend fallback.
            if (NoteEndDrawInvalidStateFrame())
            {
                RecoverFromPersistentEndDrawInvalidState();
                return false;
            }

            ScheduleDroppedFrameRetry();
            return false;
        }

        if (IsRecoverableRenderPipelineFailure(endResult, "End"))
        {
            lock (_dirtyLock)
            {
                MarkFullInvalidationLocked();
            }

            MarkRecoverableRenderFailure();

            if (TryRecoverFromRenderPipelineFailure(endResult, "End"))
            {
                // A DeviceLost / ResourceCreationFailed recovery just replaced
                // the render target. Clear the per-result failure runs so a
                // stale InvalidState / PresentFailed streak from the retired
                // target cannot count against the fresh one — "consecutive"
                // must not span a device swap.
                ResetEndDrawInvalidStateTracking();
            }
            else
            {
                ScheduleRenderRecoveryRetry(escalateBackoff: false);
            }

            return false;
        }

        throw new RenderPipelineException(
            stage: "End",
            result: endResult,
            resultCode: (int)endResult,
            hwnd: Handle,
            width: renderTarget.Width,
            height: renderTarget.Height,
            dpiX: (float)(_dpiScale * 96.0),
            dpiY: (float)(_dpiScale * 96.0),
            backend: renderTarget.Backend.ToString());
    }

    private void ScheduleRenderRecoveryRetry(bool escalateBackoff = true)
    {
        if (Handle == nint.Zero || _dispatcher == null || _isClosing || IsAndroidRenderingPaused)
        {
            return;
        }

        if (escalateBackoff)
        {
            MarkRecoverableRenderFailure();
        }

        _renderRecoveryRetryTimer ??= CreateRenderRecoveryRetryTimer();
        _renderRecoveryRetryTimer.Interval = TimeSpan.FromMilliseconds(_renderRecoveryRetryDelayMs);
        if (!_renderRecoveryRetryTimer.IsEnabled)
        {
            _renderRecoveryRetryTimer.Start();
        }
    }

    private DispatcherTimer CreateRenderRecoveryRetryTimer()
    {
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(_renderRecoveryRetryDelayMs)
        };
        timer.Tick += OnRenderRecoveryRetryTimerTick;
        return timer;
    }

    private void OnRenderRecoveryRetryTimerTick(object? sender, EventArgs e)
    {
        _renderRecoveryRetryTimer?.Stop();

        if (Handle == nint.Zero || _isClosing || IsAndroidRenderingPaused)
        {
            return;
        }

        if (TrySetRenderFlag(RenderFlag_Scheduled))
        {
            _dispatcher?.BeginInvokeCritical(ProcessRender);
        }
    }

    private void StopRenderRecoveryRetry()
    {
        if (_renderRecoveryRetryTimer == null)
        {
            return;
        }

        _renderRecoveryRetryTimer.Stop();
        _renderRecoveryRetryTimer.Tick -= OnRenderRecoveryRetryTimerTick;
        _renderRecoveryRetryTimer = null;
    }

    private RenderTargetDrawingContext? _drawingContext;
    private UIElement? _lastMouseOverElement;
    // Per-frame hit-test memoize. `_hitMemoLayoutGeneration` snapshots
    // LayoutManager.Generation at the time of the cached hit; any later
    // measure/arrange (including ScrollViewer scrolling, animation, theme
    // changes, etc.) bumps Generation and invalidates the memo automatically.
    // The hit-test epoch also invalidates this memo for CSS pointer-events and
    // native hit-test source changes that do not alter layout. Cache only hits
    // for the same point, generation and epoch.
    private Point _hitMemoPoint;
    private UIElement? _hitMemoElement;
    private long _hitMemoLayoutGeneration = -1;
    private long _hitMemoScreenOffsetEpoch;
    private long _hitMemoHitTestEpoch = -1;
    private readonly List<UIElement> _mousePressedChain = [];
    private readonly List<UIElement> _keyboardPressedChain = [];
    private nint _detachedImeContext;
    private bool _imeContextDetached;
    private bool _keyboardPressActive;
    private const int EscapeReactivateSuppressionMs = 250;

    /// <summary>
    /// WM_PAINT handler. Used for OS-initiated repaints (window uncovered, initial show, resize).
    /// Validates the update region via BeginPaint/EndPaint and delegates to RenderFrame
    /// except while interactive resize is owned by the frame clock.
    /// </summary>
    private void OnPaint()
    { _debugHud.OnPaint();
        // A composition-only parent has no paint DC. Preserve its OS damage
        // before BeginPaint empties rcPaint; Software presents in its child HWND.
        bool softwarePaintPending = _isSizing && RenderTarget?.Backend == RenderBackend.Software &&
            GetUpdateRect(Handle, nint.Zero, false);
        PAINTSTRUCT ps = new();
        _ = BeginPaint(Handle, out ps);
        if (_isSizing)
        {
            // Validate the OS update region, but do not let a natural WM_PAINT
            // bypass resize coalescing. The frame clock will apply the latest
            // queued size and render once at its next safe point.
            EndPaint(Handle, ref ps);
            // A full Software frame can have validated this region after the
            // OS queued WM_PAINT. An empty paint must not create another full
            // invalidation; already pending framework work keeps its own wake.
            if (softwarePaintPending || (ps.rcPaint.right > ps.rcPaint.left && ps.rcPaint.bottom > ps.rcPaint.top))
            {
                if (!TryPresentUnchangedSoftwareResizeFrame())
                {
                    RequestFullInvalidation();
                    InvalidateWindow();
                }
            }
            return;
        }
        RenderFrame();
        EndPaint(Handle, ref ps);
    }

    /// <summary>
    /// Processes a scheduled render from the Dispatcher queue.
    /// This is the primary render path 鈥?called via Dispatcher.BeginInvokeCritical
    /// after InvalidateMeasure/InvalidateArrange/InvalidateVisual.
    ///
    /// WPF-style: rendering is a Dispatcher operation, not WM_PAINT.
    /// When DispatcherTimer ticks (animations) call BeginInvoke(RaiseTick),
    /// the tick handler invalidates elements which calls BeginInvokeCritical(ProcessRender).
    /// ProcessQueue drains all items in FIFO order, so ProcessRender runs
    /// immediately after all ticks in the same batch 鈥?no WM_PAINT starvation.
    /// </summary>
    private void ProcessRender()
    {
        _rtPipelineTrace?.Mark(RenderPipelineStage.ProcessRender, detail: Volatile.Read(ref _renderState));
        ClearRenderFlag(RenderFlag_Scheduled);
        if (_isClosing || Handle == nint.Zero) return;
        CancelDeferredRender();
        if (_nativeWindowHidden || IsAndroidRenderingPaused)
        {
            // A scheduled callback can outlive the window's visible state.
            SetRenderFlag(RenderFlag_DirtyBetween);
            return;
        }
        _debugHud.OnProcessRender();
        Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.PR);

        // Skip the whole render pipeline while minimized — DWM is not picking
        // up presents anyway, so layout / dirty-region / present cost is pure
        // waste. Pending dirty rects stay in place and a full invalidation
        // runs on restore.
        if (WindowState == WindowState.Minimized) return;

        RenderFrame();
    }

    private void ScheduleDeferredRender(int delayMs)
    {
        if (_isClosing || Handle == nint.Zero || _dispatcher == null)
        {
            return;
        }

        // Timer-based retry — the proven path. Letting the UI thread return
        // to the dispatcher between BeginDraw attempts is the reason input
        // and animation stay responsive while waiting on a busy GPU. An
        // earlier attempt to route this through a waitable-driven pacer
        // thread (see project memory v5) backfired: the fence wait inside
        // BeginDraw still blocks the UI thread on iGPU for ~120 ms per
        // frame, so removing the retry just shifted that 120 ms from a
        // dispersed wait to a synchronous one — same wall clock, much
        // worse perceived responsiveness. The pacer code below is kept
        // behind an env-var gate for future experimentation.
        //
        // A pending timer does not own the frame clock's Scheduled flag. Normal
        // animation/input frames remain free to run and cancel the obsolete retry.
        // The timer posts at most one operation for this generation; replacement
        // and Close abort it, and its UI callback verifies that it is still current.
        (Timer? Timer, DispatcherOperation? Operation) previous = default;
        try
        {
            lock (_renderLifecycleGate)
            {
                if (_isClosing || _managedTeardownStarted || Handle == nint.Zero) return;
                previous = DetachDeferredRenderLocked();
                long generation = _deferredRenderGeneration;
                // Publish ownership before arming: a short timer must not race its
                // own registration or a replacement/close on the UI thread.
                _renderThrottleTimer = new Timer(
                    _ => OnDeferredRenderTimer(generation), null, Timeout.Infinite, Timeout.Infinite);
                _renderThrottleTimer.Change(Math.Max(1, delayMs), Timeout.Infinite);
            }
        }
        finally { ReleaseDeferredRender(previous); }
    }

    // ── Frame-latency pacer thread ──────────────────────────────────────
    // Blocks on the swap-chain frame-latency waitable HANDLE and pokes the
    // dispatcher to drive ProcessRender exactly when the swap chain can
    // accept another frame. This replaces the previous "fire-and-retry"
    // loop: when ScheduleDeferredRender used a 1 ms timer, every iteration
    // hit BeginDraw → waitable timeout → return INVALID_STATE → retry,
    // wasting ~100 ms per frame on iGPU. With the pacer driving the
    // schedule, BeginDraw runs exactly once per frame, on the right tick.
    //
    // Polling cadence: 16 ms (≈ 1 vsync) keeps the loop alive even when the
    // waitable never signals (window minimised etc.), so Stop() doesn't have
    // to set up a second wait handle.
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObjectEx(nint hHandle, uint dwMilliseconds, [MarshalAs(UnmanagedType.Bool)] bool bAlertable);

    private const uint FRAME_PACER_POLL_MS = 16;
    private volatile int _framePacerStopFlag;

    // Pacer thread is opt-in via JALIUM_ENABLE_FRAME_PACER=1.  The default
    // path uses the timer-based retry in ScheduleDeferredRender, which keeps
    // input responsive on iGPU by letting the dispatcher run between
    // BeginDraw attempts. The pacer experiment is preserved so a future
    // change that also moves the fence wait off the UI thread can re-enable
    // it cleanly — see the v5 retrospective in the project memory.
    private static readonly bool EnableFramePacer = IsEnvironmentSwitchEnabled("JALIUM_ENABLE_FRAME_PACER");

    // Render-thread path (JALIUM_RENDER_THREAD=1), default OFF. Increment 1 (now):
    // record the whole visual tree into a self-contained Drawing on the UI thread,
    // then replay it into the live context on the SAME thread — proves the capture
    // is pixel-identical before Increment 2 moves the replay onto a render thread,
    // which is what finally takes the ~110ms iGPU present off the message pump.
    // D3D12 defaults to a dedicated render worker on Windows. WM_SIZE and layout
    // remain synchronous on the UI thread, while native Resize/Replay/Present run
    // on the worker. Capture requests coalesce until the worker is ready for
    // the latest UI state. An explicit
    // JALIUM_RENDER_THREAD=0 retains the inline path for diagnostics and the
    // device-loss harness; =1 still forces the worker as before.
    private static readonly bool EnableRenderThread = ResolveRenderThreadEnabled();

    private static bool ResolveRenderThreadEnabled()
    {
        string? configured = Environment.GetEnvironmentVariable("JALIUM_RENDER_THREAD");
        return configured == null
            ? PlatformFactory.IsWindows
            : IsEnvironmentSwitchEnabled("JALIUM_RENDER_THREAD");
    }

    /// <summary>
    /// Default path: directly walk the tree into the live context. Render-thread
    /// path (env-gated): record the whole frame into a self-contained Drawing then
    /// replay it into the live context (same thread for Increment 1). Falls back to
    /// direct render if the cache host doesn't support whole-frame capture.
    /// </summary>
    private void RenderTreeOrCapture(Jalium.UI.Interop.RenderTargetDrawingContext ctx)
    {
        if (!EnableRenderThread || !_rtActive)
        {
            Render(ctx);
            return;
        }

        var host = Visual.RenderCacheHost;
        var recorder = host?.CreateFrameRecorder(_isSizing);
        if (host == null || recorder == null)
        {
            Render(ctx);
            return;
        }

        object? drawing = null;
        try
        {
            try
            {
                Render(recorder);                     // walk tree → command list
            }
            finally
            {
                // Always exit the whole-frame recording scope, even if the tree walk throws.
                drawing = host.FinishRecord(recorder);
            }

            // Schema gaps need direct rendering, but the discarded capture still owns buffers.
            if (drawing is Jalium.UI.Media.Rendering.RecordedDrawing dr && !dr.IsFullyRecordable)
            {
                Render(ctx);
                return;
            }

            var savedOffset = ctx.Offset;
            ctx.Offset = Point.Zero;                   // whole-frame Drawing is absolute from 0
            try { host.Replay(drawing, ctx); }
            finally { ctx.Offset = savedOffset; }
        }
        finally { DrawingLifetime.Release(drawing); }
    }

    // ── Render thread (Increment 2) ─────────────────────────────────────
    // When EnableRenderThread is on AND the window is a non-composition HWND, the
    // GPU-blocking work (BeginDraw waitable+fence, Replay, EndDraw/Present) runs on
    // this dedicated thread instead of the UI/message-pump thread. The UI thread
    // records the latest state when the worker is ready, then returns to the
    // message pump immediately — so the ~110ms iGPU present
    // no longer blocks input/animation. FULL render only in this first version
    // (no dirty-rect partial present): on iGPU the present cost is dominated by the
    // DWM flip release regardless of dirty area, so full-frame is the simpler, safe
    // path. DComp/composition windows fall back to the inline same-thread path.
    private sealed class FrameCapture
    {
        public object Drawing = null!;
        public RenderTarget Target = null!;
        public RenderContext? OwnerContext;
        public int ContextGeneration;
        public int LifecycleGeneration;
        public int PhysicalWidth;
        public int PhysicalHeight;
        public long ResizeVersion;
        public bool SimplifyEffects;
        public RenderCaptureScheduler? Scheduler;
        public long SchedulerTicket;
        public bool Requeued;
        public long CaptureTimestampTicks;
        public long UiStartedTimestampTicks;
        public long RecordedTimestampTicks;
        public long ReplayStartedTimestampTicks;
        public bool DeferCaptureCompletion;
        public bool PresentedSuccessfully;
        // Retire-probe marker (see ArmRetireProbeIfIdle): this capture re-presents
        // the identical frame solely so its BeginDraw can legally consume the
        // frame-latency waitable signal that retires the final real present.
        public bool IsRetireProbe;
        // Stopwatch.GetTimestamp() after which the probe gives up (an occluded
        // or throttled window may never retire the frame; the probe's content
        // is already on screen, so dropping it is free).
        public long RetireProbeDeadlineTicks;
        // HUD/FrameHistory split measured on the UI thread while producing this capture.
        // The worker adds its own present time and pushes the completed sample.
        public double HudLayoutMs;
        public double HudRecordMs;
        public int HudDirtyElements;
    }

    private Thread? _renderThread;
    private int _deferredRenderResourceReleaseScheduled;
    private volatile bool _renderThreadStop;
    private readonly object _rtChannelLock = new();
    private FrameCapture? _rtPendingFrame;
    private RenderCaptureScheduler? _rtCaptureScheduler;
    private RenderPipelineTrace? _rtPipelineTrace;
    private Jalium.UI.Core.Platform.IFrameTimer? _rtCaptureTimer;
    private RenderCaptureTiming _rtCaptureTiming;
    private volatile bool _rtPhaseCaptureEnabled;
    private long _rtUiFrameStartTimestamp;
    private long _rtRecordedFrameCount;
    private AutoResetEvent? _rtFrameAvailable;
    private volatile bool _rtPause;
    private ManualResetEventSlim? _rtIdle;
    private volatile bool _rtActive;
    // Latest version whose native viewport transition completed on the worker.
    // UI-owned pending resize fields are cleared only after observing this ack,
    // so a later animation capture cannot overwrite and lose an unconsumed resize.
    private long _rtCommittedResizeVersion;
    private bool _renderThreadDisabledForSchemaGap;  // latched after un-recordable content; do not resurrect the render thread on RT recreate
    // Serializes every direct native draw session that can run outside the UI
    // render lifecycle. In particular, the pre-show background frame and the
    // dedicated render worker must never record into the same command list.
    private readonly object _renderTargetUseGate = new();

    internal void ReclaimIdleBackendResources(long nowMs, int idleTimeoutMs)
    {
        // Backend reclamation clears entire text/path/shadow caches and may
        // wait for GPU fences. A process-wide scan interval does not establish
        // that this window is idle: keep its hot caches throughout scrolling.
        if (!BackendResourcesMayBeReclaimed(nowMs, idleTimeoutMs)) return;
        // A volatile IsDrawing check alone races the dedicated worker opening
        // its next frame. Use the same gate as background/native replay, and
        // skip this scan rather than blocking the UI on a busy renderer.
        if (!Monitor.TryEnter(_renderTargetUseGate)) return;
        try
        {
            if (!BackendResourcesMayBeReclaimed(nowMs, idleTimeoutMs) || RenderTarget is not { IsValid: true, IsDrawing: false } target)
                return;
            target.ReclaimIdleResources();
            _lastBackendReclaimedPresentCount = Interlocked.Read(ref _successfulPresentCount);
        }
        finally { Monitor.Exit(_renderTargetUseGate); }
    }

    private void StartRenderThreadIfSupported()
    {
        if (!ShouldUseRenderThread(
                EnableRenderThread,
                Jalium.UI.Hosting.RenderingModeOptions.Current) ||
            _renderThread != null)
        {
            return;
        }
        if (_nativeWindowHidden) return;
        if (_renderThreadDisabledForSchemaGap) return;  // latched off after un-recordable content — don't flap back on RT recreate
        // The render thread is Windows-only by design (it owns the swap-chain
        // present). On non-Windows _platformWindow drives rendering, so bail
        // before touching any HWND-specific state.
        if (_platformWindow != null) return;
        // Both D3D12 HWND and opt-in DirectComposition swap chains are worker-safe;
        // move their expensive native replay/present off the message pump.
        if (RenderTarget?.Backend != RenderBackend.D3D12) return;
        if (Visual.RenderCacheHost == null) return;                              // no whole-frame capture
        _renderThreadStop = false;
        _rtFrameAvailable ??= new AutoResetEvent(false);
        _rtIdle ??= new ManualResetEventSlim(false);
        _rtCaptureScheduler = new RenderCaptureScheduler();
        _rtPipelineTrace = RenderPipelineTrace.TryCreate();
        var t = new Thread(RenderThreadLoop) { IsBackground = true, Name = "Jalium.Render" };
        _renderThread = t;
        _rtActive = true;
        t.Start();
    }

    /// <summary>
    /// Synchronizes the native target capability with the public rendering-mode
    /// policy. Kept as a small deterministic seam so the mode-to-window wiring is
    /// regression-testable without creating a native swap chain.
    /// </summary>
    internal static void ConfigureRenderingModeForTarget(
        Jalium.UI.Hosting.RenderingModeOptions options,
        bool supportsPartialPresentation)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.DamageScopedAvailable = supportsPartialPresentation;
    }

    /// <summary>
    /// Resolves whether the full-frame render worker may own this window. The
    /// environment/default preference is necessary but not sufficient:
    /// Performance mode is contractually inline because the current worker calls
    /// SetFullInvalidation for every capture and therefore defeats dirty rendering.
    /// </summary>
    internal static bool ShouldUseRenderThread(
        bool renderThreadEnabled,
        Jalium.UI.Hosting.RenderingModeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return renderThreadEnabled && options.AllowRenderThread;
    }

    private bool StopRenderThread()
    {
        _rtCaptureScheduler?.Stop();
        var t = _renderThread;
        if (t == null) return true;
        _rtActive = false;
        _renderThreadStop = true;
        _rtPause = false;
        _rtFrameAvailable?.Set();
        // FIX #2: join generously — a present can run long during a device-removed /
        // TDR stall (well beyond steady state). Cover the ~2s Windows TDR window so a
        // caller doesn't dispose the RenderTarget out from under an in-flight present.
        bool joined = t.Join(2000);
        if (!joined)
        {
            // Retain the Thread reference. Callers must defer every resource
            // owned by it rather than pretending the timed-out join succeeded.
            return false;
        }

        _ = Interlocked.CompareExchange(ref _renderThread, null, t);
        ClearPendingRenderThreadCapture();
        return true;
    }

    private bool TryCompleteRenderThreadSchemaFallback()
    {
        if (!StopRenderThread())
        {
            // The worker has been asked to exit but is still inside native code.
            // Keep the UI out of the inline path and do not arm another wait on
            // this target until a later retry can join the worker conclusively.
            RequestFullInvalidation();
            return false;
        }

        StartExternalPresentPacingIfSupported();
        return true;
    }

    /// <summary>
    /// Detaches the drawing context while its render target/backend are still
    /// alive. The ordering is intentional: pending retained handles are drained,
    /// the static GPU-eviction subscription is removed, and only then are cached
    /// native resources released. Callers may dispose the RenderTarget after this
    /// method returns.
    /// </summary>
    private void ReleaseDrawingContextBeforeRenderTargetDisposal(bool clearAllCaches)
    {
        var drawingContext = _drawingContext;
        _drawingContext = null;
        if (drawingContext == null)
        {
            return;
        }

        try
        {
            drawingContext.DrainPendingRetainedLayers();
        }
        finally
        {
            // Close is the ownership boundary, not a cache operation: it removes
            // ImageSource.GpuCacheEvictionRequested's static delegate, which would
            // otherwise root this context together with its retired RT/Context.
            drawingContext.Close();
            if (clearAllCaches)
            {
                drawingContext.ClearCache();
            }
            else
            {
                drawingContext.ClearBitmapCache();
            }
        }
    }

    private void ReleaseRenderResourcesAfterRenderThreadStopped()
    {
        // The worker has joined, and the target/backend still own their native
        // state. Release every per-window cache at this boundary instead of
        // waiting for finalizers to release native handles and context leases.
        try { ReleaseDrawingContextBeforeRenderTargetDisposal(clearAllCaches: true); }
        catch { /* shutdown cleanup is best effort */ }

        // Both waiters borrow HANDLEs owned by the swap chain and must be gone
        // before RenderTarget.Dispose closes those handles.
        StopFramePacer();
        StopExternalPresentPacing();

        // This is final window teardown after the render worker has exited.
        // These synchronization objects are per-window and are no longer read
        // by the worker; release their handles even if the Window remains held
        // by application code after Closed.
        Interlocked.Exchange(ref _rtFrameAvailable, null)?.Dispose();
        Interlocked.Exchange(ref _rtIdle, null)?.Dispose();

        var renderTarget = RenderTarget;
        RenderTarget = null;
        try { renderTarget?.Dispose(); }
        catch { /* never surface deferred/native teardown failures */ }

        // The lease is released only after every target/drawing-context resource
        // has drained. This path is shared by immediate close and the deferred
        // stalled-render-thread cleanup, so neither can strand the Software pool.
        ReleaseEmptyRenderingAfterRenderResources();
    }

    private void ScheduleDeferredRenderResourceRelease(Thread stalledRenderThread)
    {
        if (Interlocked.Exchange(ref _deferredRenderResourceReleaseScheduled, 1) != 0)
        {
            return;
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                // No timeout here: if the native present never returns, leaking
                // the still-in-use target is safer than freeing it underneath
                // the live render thread.
                stalledRenderThread.Join();
                if (Interlocked.CompareExchange(
                        ref _renderThread, null, stalledRenderThread) == stalledRenderThread)
                {
                    ClearPendingRenderThreadCapture();
                    ReleaseRenderResourcesAfterRenderThreadStopped();
                }
            }
            catch
            {
                // Process shutdown / thread teardown: retain resources rather
                // than risk releasing them while ownership is uncertain.
            }
        });
    }

    // Park the render thread (provably out of BeginDraw..EndDraw) so the UI thread
    // can safely Resize / Dispose / recreate the RenderTarget the render thread owns.
    /// <returns>
    /// True if the render thread actually parked within the timeout (or there is
    /// no render thread). FIX #5: callers that then dispose/resize/recreate the
    /// RenderTarget MUST honor a false result — skip the teardown and reschedule
    /// rather than free the RT out from under an in-flight present.
    /// </returns>
    private bool RequestRenderThreadIdle()
    {
        var t = _renderThread;
        if (t == null || !t.IsAlive) return true;   // nothing to drain
        _rtIdle?.Reset();
        _rtPause = true;
        _rtFrameAvailable?.Set();
        return _rtIdle?.Wait(1000) ?? true;
    }

    private void ResumeRenderThread()
    {
        if (_renderThread == null) return;
        _rtPause = false;
        _rtFrameAvailable?.Set();
    }

    private void RenderThreadLoop()
    {
        try
        {
            _rtCaptureTiming = default;
            string? phaseSetting = Environment.GetEnvironmentVariable("JALIUM_RENDER_THREAD_PHASE_CAPTURE");
            if (!VSyncDisabledByEnv &&
                (string.IsNullOrWhiteSpace(phaseSetting) || IsEnvironmentSwitchEnabled("JALIUM_RENDER_THREAD_PHASE_CAPTURE")))
            {
                try { _rtCaptureTimer = new Jalium.UI.Core.Platform.NativeFrameTimer(); }
                catch { }
            }
            _rtPhaseCaptureEnabled = _rtCaptureTimer != null;
            var wake = _rtFrameAvailable;
            while (!_renderThreadStop)
            {
                wake?.WaitOne(250);   // short poll: keeps the loop alive even with no frames queued
                if (_renderThreadStop) break;
                if (_rtPause) { _rtIdle?.Set(); continue; }   // drain barrier — parked for lifecycle ops
                FrameCapture? cap;
                lock (_rtChannelLock) { cap = _rtPendingFrame; _rtPendingFrame = null; }
                if (cap == null) continue;
                _rtPipelineTrace?.Mark(RenderPipelineStage.WorkerClaim, cap.SchedulerTicket);
                try
                {
                    if (ShouldRefreshRenderThreadCapture(cap))
                    {
                        CompleteRenderThreadCapture(cap);
                        continue;
                    }
                    cap.Requeued = false;
                    cap.PresentedSuccessfully = false;
                    try
                    {
                        PresentCaptureOnRenderThread(cap);
                        WaitForRenderCaptureDeadline(cap);
                    }
                    catch (RenderPipelineException ex) { MarshalRenderRecovery(ex); }
                    catch (Exception ex)
                    {
                        if (IsEnvironmentSwitchEnabled("JALIUM_RENDER_THREAD_DIAGNOSTICS"))
                        {
                            Console.Error.WriteLine($"[Jalium.Render] Frame replay failed: {ex}");
                        }
                        // The capture is lost and dirty was already cleared at publish
                        // time — without re-invalidation a static scene would keep the
                        // stale frame on screen until the next external invalidation.
                        // Marshal a full invalidation back to the UI thread so the
                        // scene re-records and re-publishes.
                        try { _dispatcher?.BeginInvokeCritical(() => { RequestFullInvalidation(); InvalidateWindow(); }); }
                        catch { /* shutting down */ }
                    }
                    finally { CompleteRenderThreadCapture(cap); }
                    ArmRetireProbeIfIdle(cap);
                }
                finally { DrawingLifetime.Release(cap.Drawing); }
            }
        }
        finally
        {
            StopRenderCaptureTimer(reason: 0);
            _rtPipelineTrace?.Export();
            // DrawingContext inherits DispatcherObject and implicitly registers
            // a dispatcher on this dedicated worker. Its global registry holds
            // the Thread strongly, even after Join succeeds. Retire that private
            // dispatcher on its owner thread, before native thread teardown, so
            // repeated GPU/Software transitions cannot accumulate dead threads
            // and message-window resources. Do not create a dispatcher just to
            // dispose one when this worker never received a frame.
            try { DispatcherCore.CurrentDispatcher?.Dispose(); }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Jalium.Render] Dispatcher cleanup failed: {ex.Message}");
            }
        }
    }

    private void PresentCaptureOnRenderThread(FrameCapture cap)
    {
        lock (_renderTargetUseGate)
        {
            PresentCaptureOnRenderThreadCore(cap);
        }
    }

    private void WaitForRenderCaptureDeadline(FrameCapture cap)
    {
        if (!cap.DeferCaptureCompletion || !cap.PresentedSuccessfully || _rtCaptureTimer is not { } timer) return;
        // Keep the recording slot until its phase deadline even when no request
        // is pending yet. Input/frame-clock work arriving during this interval
        // coalesces into the newest capture at that deadline.
        bool traced = false;
        while (!_renderThreadStop && !_rtPause)
        {
            long delay = _rtCaptureTiming.GetCaptureDelayMicroseconds(
                cap.ReplayStartedTimestampTicks, Stopwatch.GetTimestamp(), Stopwatch.Frequency, CurrentWindowFrameRate);
            if (delay <= 0) break;
            if (!traced) { _rtPipelineTrace?.Mark(RenderPipelineStage.CaptureDelayStart, cap.SchedulerTicket); traced = true; }
            uint timeout = (uint)Math.Clamp((delay + 999) / 1000 + 5, 10, 1000);
            bool fired;
            try
            {
                timer.Arm(delay);
                fired = timer.Wait(timeout);
            }
            catch
            {
                StopRenderCaptureTimer(reason: 2);
                break;
            }
            if (!fired)
            {
                StopRenderCaptureTimer(reason: 1);
                break;
            }
            // Recheck QPC after each timer wake before releasing the slot.
        }
        if (traced) _rtPipelineTrace?.Mark(RenderPipelineStage.CaptureDelayEnd, cap.SchedulerTicket);
    }

    private void StopRenderCaptureTimer(int reason)
    {
        _rtPhaseCaptureEnabled = false;
        var timer = _rtCaptureTimer;
        _rtCaptureTimer = null;
        if (timer == null) return;
        _rtPipelineTrace?.Mark(RenderPipelineStage.CaptureTimerStopped, detail: reason);
        try { timer.Dispose(); } catch { }
    }

    private static bool ShouldRefreshRenderThreadCapture(FrameCapture cap)
    {
        if (cap.Scheduler?.HasPendingCapture(cap.SchedulerTicket) != true) return false;
        // A stalled compositor must not leave a superseded capture waiting in
        // front of newer input. Quiet/static captures remain retryable.
        return cap.Requeued || (cap.CaptureTimestampTicks != 0 &&
            Stopwatch.GetElapsedTime(cap.CaptureTimestampTicks).TotalMilliseconds > CompositionTarget.FrameIntervalMs * 2);
    }

    private void RequeueRenderThreadCaptureUnlessSuperseded(FrameCapture cap)
    {
        cap.Requeued = true;
        lock (_rtChannelLock)
        {
            // Keep static scenes retryable. Completion replaces this capture
            // when the UI has requested newer state while the GPU was busy.
            if (_rtPendingFrame is null)
            {
                // The worker still owns its reference until its finally block.
                // A queued retry needs a separate reference to the same drawing.
                DrawingLifetime.Retain(cap.Drawing);
                _rtPendingFrame = cap;
            }
        }
        _rtFrameAvailable?.Set();
    }

    private void CompleteRenderThreadCapture(FrameCapture cap)
    {
        var scheduler = cap.Scheduler;
        if (scheduler is null) return;
        var completion = scheduler.Complete(cap.SchedulerTicket, cap.Requeued);
        _rtPipelineTrace?.Mark(RenderPipelineStage.SlotCompleted, cap.SchedulerTicket, (int)completion);
        if (completion != RenderCaptureCompletion.CaptureRequested) return;
        FrameCapture? dropped = null;
        lock (_rtChannelLock)
        {
            if (ReferenceEquals(_rtPendingFrame, cap))
            {
                dropped = _rtPendingFrame;
                _rtPendingFrame = null;
            }
        }
        DrawingLifetime.Release(dropped?.Drawing);
        ScheduleLatestRenderThreadCapture(scheduler, cap.SchedulerTicket, cap.LifecycleGeneration, cap.Target);
    }

    private void ClearPendingRenderThreadCapture()
    {
        FrameCapture? dropped;
        lock (_rtChannelLock) { dropped = _rtPendingFrame; _rtPendingFrame = null; }
        DrawingLifetime.Release(dropped?.Drawing);
    }

    private void ScheduleLatestRenderThreadCapture(
        RenderCaptureScheduler scheduler, long ticket, int lifecycleGeneration, RenderTarget renderTarget)
    {
        _rtPipelineTrace?.Mark(RenderPipelineStage.RefreshPosted, ticket);
        try
        {
            _dispatcher?.BeginInvokeCritical(() =>
            {
                _rtPipelineTrace?.Mark(RenderPipelineStage.RefreshDispatch, ticket);
                if (!ReferenceEquals(_rtCaptureScheduler, scheduler) || !_rtActive ||
                    !scheduler.IsAwaitingCapture(ticket) ||
                    !IsRenderLifecycleCurrent(lifecycleGeneration, renderTarget)) return;
                if (_rtPhaseCaptureEnabled && (_nativeWindowHidden || base.Visibility != Visibility.Visible ||
                    WindowState == WindowState.Minimized || CompositionTarget.IsRenderingSuspended)) return;

                // 等待期间输入与布局照常更新，此时只录制当前状态，不回放过期快照。
                RequestFullInvalidation();
                ClearRenderFlag(RenderFlag_DirtyBetween);
                if (TrySetRenderFlag(RenderFlag_Scheduled)) ProcessRender();
            });
        }
        catch { /* dispatcher shutting down */ }
    }

    // How long a retire probe keeps retrying its BeginDraw before giving up.
    // 500ms matches the external-pacing heartbeat and covers the documented
    // slow-compositor retire range (~460ms on throttled/remote displays).
    private static readonly long RetireProbeDeadlineIntervalTicks = Stopwatch.Frequency / 2;

    /// <summary>
    /// Called on the render worker after a capture finished presenting and the
    /// loop is about to go idle. In worker mode the frame-latency waitable's
    /// ONLY consumer is the next BeginDraw, so when no further capture is
    /// pending, the retire of the just-presented frame would never be
    /// observed — <see cref="FramePresented"/> would starve until some future
    /// frame, which is exactly the pen-up case the handshake exists for.
    /// Requeue the same capture once as a "retire probe": its BeginDraw blocks
    /// on the waitable exactly like a real frame (the legal single-consumer
    /// point), its NotePresentRetired reports the final frame's serial, and
    /// its own Present spends the consumed grant again, so the signal/credit
    /// accounting stays balanced. The probe replays the identical Drawing, so
    /// the extra frame is pixel-identical; a newer real capture supersedes it
    /// in the mailbox and reports the retire itself.
    /// </summary>
    private void ArmRetireProbeIfIdle(FrameCapture presented)
    {
        if (presented.IsRetireProbe)
        {
            return; // one probe per idle period — never loop probes
        }

        var tracker = Volatile.Read(ref _presentHandshakeTracker);
        if (tracker == null || tracker.PendingCount == 0)
        {
            return; // nothing queued means nothing waiting for a retire
        }

        lock (_rtChannelLock)
        {
            if (_rtPendingFrame != null)
            {
                return; // a real frame is already queued — its BeginDraw observes the retire
            }

            presented.IsRetireProbe = true;
            presented.RetireProbeDeadlineTicks = Stopwatch.GetTimestamp() + RetireProbeDeadlineIntervalTicks;
            // The worker releases its reference when this iteration ends. The
            // queued probe owns a separate reference until it is replayed or dropped.
            DrawingLifetime.Retain(presented.Drawing);
            _rtPendingFrame = presented;
        }
        _rtFrameAvailable?.Set();
    }

    private void PresentCaptureOnRenderThreadCore(FrameCapture cap)
    {
        if (cap.IsRetireProbe)
        {
            // The probe's frame content is already on screen; if the retire it
            // waits for never arrives (occluded/throttled window) or the
            // handshake serials were reset in the meantime, there is nothing
            // left to observe — drop it instead of re-presenting.
            var tracker = Volatile.Read(ref _presentHandshakeTracker);
            if (tracker == null || tracker.PendingCount == 0 ||
                Stopwatch.GetTimestamp() > cap.RetireProbeDeadlineTicks)
            {
                return;
            }
        }

        var rt = cap.Target;
        if (!IsRenderLifecycleCurrent(cap.LifecycleGeneration, rt) ||
            !ReferenceEquals(rt.OwnerContext, cap.OwnerContext) ||
            !rt.IsValid ||
            rt.OwnerContextGeneration != cap.ContextGeneration)
        {
            return;
        }
        var host = Visual.RenderCacheHost;
        if (host == null) return;

        // Native resize is part of the worker-owned frame transaction. Managed
        // Width/Height and layout were already updated synchronously by WM_SIZE;
        // this advances the D3D12 HWND buffers or composition logical viewport
        // immediately before drawing that matching layout. It never blocks the UI thread.
        if (cap.ResizeVersion != 0 &&
            cap.ResizeVersion > Interlocked.Read(ref _rtCommittedResizeVersion))
        {
            bool needsNativeResize = rt.Width != cap.PhysicalWidth ||
                rt.Height != cap.PhysicalHeight;
            if (needsNativeResize)
            {
                // Same contract as ApplyRenderTargetResize: drop handshake
                // serials BEFORE the native call, and only when the resize
                // invalidates pending presents, including an allocation-
                // preserving resize that restarts the present queue.
                if (!rt.ResizePreservesPendingPresents(cap.PhysicalWidth, cap.PhysicalHeight))
                {
                    ResetPresentHandshakeQueue();
                }
                var resizeResult = rt.Resize(cap.PhysicalWidth, cap.PhysicalHeight);
                if (resizeResult == JaliumResult.Busy)
                {
                    RequeueRenderThreadCaptureUnlessSuperseded(cap);
                    return;
                }
            }

            Interlocked.Exchange(ref _rtCommittedResizeVersion, cap.ResizeVersion);
        }

        // The render thread EXCLUSIVELY owns _drawingContext on this path (the UI
        // thread no longer touches it — see RenderFrame). Create + maintain it here
        // so the brush-cache trim and Replay run on a single thread.
        // A global Current lookup is not an ownership proof: another window can
        // replace it while this target remains pinned to its creating backend.
        // Every cache/resource created for replay must use the target's owner.
        var context = rt.OwnerContext;
        if (context == null || !context.IsValid) return;
        var dc = _drawingContext ??= new RenderTargetDrawingContext(rt, context);
        // Live resize uses a flat rendering policy. Backdrop/LiquidGlass sampling
        // would read a lagging resize buffer, while element shadows/glows would
        // serialize every frame through the renderer-wide offscreen scratch.
        dc.SimplifyBackdropEffects = cap.SimplifyEffects;
        dc.SimplifyElementEffects = cap.SimplifyEffects;
        dc.DrainPendingRetainedLayers();

        rt.SetFullInvalidation();
        long presentStartTimestamp = Stopwatch.GetTimestamp();
        _rtPipelineTrace?.Mark(RenderPipelineStage.BeforeBegin, cap.SchedulerTicket, timestampTicks: presentStartTimestamp);
        if (!rt.TryBeginDraw())
        {
            // GPU/swap-chain busy. Do NOT silently drop the capture: dirty was
            // already cleared when this frame was published, so on a static
            // scene nothing would ever re-publish and the last frame would
            // never reach the screen (same "needs a mouse-move to refresh"
            // failure mode the inline path fixed in TryBeginDrawOrScheduleRetry).
            // Put the capture back (UI thread's newer frame wins if one landed
            // meanwhile) and re-wake the loop — BeginDraw's internal 16 ms
            // waitable wait is the retry back-off, and it blocks only this
            // render thread, never the UI thread.
            RequeueRenderThreadCaptureUnlessSuperseded(cap);
            return;
        }

        // The worker's BeginDraw consumed the frame-latency waitable; a
        // previously queued Present is retired before this frame draws.
        NotePresentRetired();

        bool ended = false;
        long replayTimestampTicks = Stopwatch.GetTimestamp();
        cap.ReplayStartedTimestampTicks = replayTimestampTicks;
        cap.DeferCaptureCompletion = _rtPhaseCaptureEnabled && !_rtCaptureTiming.OverlapRecording;
        _rtPipelineTrace?.Mark(RenderPipelineStage.AfterBegin, cap.SchedulerTicket, timestampTicks: replayTimestampTicks);
        try
        {
            ClearBackground(rt);
            dc.Offset = Point.Zero;
            // The worker keeps its immutable drawing alive through replay and
            // present. Release the recording slot now so at most one newer
            // capture can overlap this work. Superseded captures that outlive
            // the refresh budget are refreshed before replay (see the loop).
            if (!cap.DeferCaptureCompletion) CompleteRenderThreadCapture(cap);
            _rtPipelineTrace?.Mark(RenderPipelineStage.ReplayStart, cap.SchedulerTicket);
            host.Replay(cap.Drawing, dc);
            _rtPipelineTrace?.Mark(RenderPipelineStage.ReplayEnd, cap.SchedulerTicket);
            if (!IsRenderLifecycleCurrent(cap.LifecycleGeneration, rt) ||
                !ReferenceEquals(rt.OwnerContext, cap.OwnerContext))
            {
                return;
            }
            OnRender(rt);
            if (!IsRenderLifecycleCurrent(cap.LifecycleGeneration, rt) ||
                !ReferenceEquals(rt.OwnerContext, cap.OwnerContext))
            {
                return;
            }
            _rtPipelineTrace?.Mark(RenderPipelineStage.BeforeEnd, cap.SchedulerTicket);
            JaliumResult endResult = rt.TryEndDraw();   // non-throwing; Ok or failure result
            _rtPipelineTrace?.Mark(RenderPipelineStage.Submitted, cap.SchedulerTicket, (int)endResult);
            ended = endResult == JaliumResult.Ok;
            cap.PresentedSuccessfully = ended;
            if (ended)
            {
                if (_rtPhaseCaptureEnabled)
                    _rtCaptureTiming.Observe(
                        cap.RecordedTimestampTicks - cap.UiStartedTimestampTicks,
                        Stopwatch.GetTimestamp() - replayTimestampTicks,
                        Stopwatch.Frequency, CurrentWindowFrameRate);
                RecordSuccessfulPresent();
                // Interlocked + plain bool store — safe from this worker (see
                // ResetEndDrawInvalidStateTracking for the ordering argument).
                ResetEndDrawInvalidStateTracking();
                // Close the frame clock the UI thread started. FrameHistory.Push is
                // lock-guarded, so the worker may write it directly.
                _debugHud.OnDeferredPresent(
                    cap.HudLayoutMs,
                    cap.HudRecordMs,
                    Stopwatch.GetElapsedTime(presentStartTimestamp).TotalMilliseconds,
                    cap.HudDirtyElements,
                    cap.CaptureTimestampTicks,
                    replayTimestampTicks);
            }
            // Per-frame draw-API counters are accumulated per THREAD, so this worker owns
            // the ones it just produced: publish (or drop, when another window is the
            // DevTools target) here — the UI thread's EndDraw never sees this frame.
            bool apiStatsEnabled = Jalium.UI.Diagnostics.RenderDiagnostics.ApiStatsEnabled;
            if (apiStatsEnabled || (ended && (_rtPipelineTrace is not null || HasGpuTimingRequest)))
            {
                bool publishWorkerDiagnostics =
                    apiStatsEnabled && ended && Jalium.UI.Diagnostics.RenderDiagnostics.ShouldPublishFor(this);
                long beginBlockingWaitNs = 0;
                long presentBlockNs = 0;
                if (ended && (publishWorkerDiagnostics || _rtPipelineTrace is not null) &&
                    rt.TryQueryGpuStats(out var gpuStats))
                {
                    beginBlockingWaitNs = gpuStats.FrameWaitableWaitNs +
                        gpuStats.FrameGpuWaitNs;
                    presentBlockNs = gpuStats.PresentBlockNs;
                    _rtPipelineTrace?.MarkNativeTimings(cap.SchedulerTicket, gpuStats.FrameWaitableWaitNs,
                        gpuStats.FrameGpuWaitNs, presentBlockNs);
                    if (publishWorkerDiagnostics)
                    {
                        Jalium.UI.Diagnostics.RenderDiagnostics.PublishGpuSnapshot(
                            gpuStats.GlyphSlotsUsed, gpuStats.GlyphSlotsTotal,
                            gpuStats.GlyphBytes,
                            gpuStats.PathEntries, gpuStats.PathBytes,
                            gpuStats.TextureCount, gpuStats.TextureBytes,
                            gpuStats.VelloDispatchCount,
                            gpuStats.SoftwareRasterNs,
                            gpuStats.SoftwarePixelsVisited,
                            gpuStats.SoftwarePixelsBlended,
                            gpuStats.SoftwareAaSamples,
                            gpuStats.SoftwareClipRejectedPixels,
                            gpuStats.SoftwareParallelNs,
                            gpuStats.SoftwareCacheBytes,
                            gpuStats.SoftwareEffectCacheHits,
                            gpuStats.SoftwareEffectCacheMisses,
                            gpuStats.SoftwareWorkerCount,
                            gpuStats.SoftwareWorkerUtilizationPermille,
                            gpuStats.SoftwareEffectCacheEntries,
                            gpuStats.SoftwareGradientCacheEntries);
                        Jalium.UI.Diagnostics.RenderDiagnostics.PublishFramePacing(
                            gpuStats.FrameGpuWaitNs,
                            gpuStats.SwapBufferCount,
                            gpuStats.LastFramePresentToReadyNs,
                            gpuStats.FrameWaitableWaitNs);
                    }
                }
                if (apiStatsEnabled)
                    Jalium.UI.Diagnostics.RenderDiagnostics.PublishAndResetApiStats(
                        publishWorkerDiagnostics, beginBlockingWaitNs, presentBlockNs);
                if (publishWorkerDiagnostics)
                {
                    // Worker-owned presents bypass inline EndDraw. Publish the
                    // native path counters here too, so DevTools does not keep
                    // displaying the pre-show frame while the canvas is moving.
                    PublishPathCacheStatsFromNative();
                }
                // The inline EndDraw path publishes the previous completed
                // frame's hardware timestamps, but render-thread frames used
                // to publish only Draw-API counters. Query here while this
                // worker still owns the target so default-thread benchmarks
                // and DevTools receive the same GPU breakdown without racing
                // the UI thread against native renderer state.
                if (ended && QueryWindowGpuTiming(rt, publishWorkerDiagnostics, out var gpuTiming) && publishWorkerDiagnostics)
                {
                    Jalium.UI.Diagnostics.RenderDiagnostics.PublishGpuTiming(
                        gpuTiming.TimingValid,
                        gpuTiming.TotalGpuNs,
                        gpuTiming.SdfRectNs, gpuTiming.TextNs, gpuTiming.BitmapNs, gpuTiming.PathNs,
                        gpuTiming.BackdropNs, gpuTiming.LiquidGlassNs, gpuTiming.OtherNs,
                        gpuTiming.BatchCount);
                }
            }
            if (ended && _consecutiveRecoverableRenderFailures != 0)
            {
                // Mirror the inline path's "successful present resets the
                // backoff" rule (CompleteEndDrawOrHandleFailure) — otherwise
                // failures accumulate across unrelated incidents for the
                // lifetime of the render thread and the SECOND incident, months
                // later, would trip the backend-fallback threshold. Racy read is
                // fine: a missed reset is retried on the next presented frame.
                _dispatcher?.BeginInvokeCritical(ResetRenderRecoveryBackoff);
            }
            if (!ended && endResult == JaliumResult.InvalidState)
            {
                // End/InvalidState is a dropped frame on a healthy device, not a
                // device-loss incident. Requeue a full capture on the SAME target;
                // do not touch the recovery latch/backoff or rebuild the RT.
                // Unless it happens EVERY frame: a full run of consecutive
                // failures escalates on the UI thread (the RT lifecycle owner —
                // TryRecoverFromRenderPipelineFailure parks this worker before
                // touching the target).
                if (NoteEndDrawInvalidStateFrame())
                {
                    _dispatcher?.BeginInvokeCritical(RecoverFromPersistentEndDrawInvalidState);
                }
                else
                {
                    ScheduleDroppedFrameRetry();
                }
            }
            else if (!ended && endResult == JaliumResult.PresentFailed)
            {
                // End/PresentFailed means the frame never reached the screen
                // (native swapchain repair frame, surface hiccup) while this
                // capture's dirty was already cleared at publish time — a
                // static scene would otherwise never re-publish and native's
                // BeginDraw repair would never get another frame to run in.
                // Mirror the inline path: count the run (a full run rebuilds
                // the RT / falls back on the UI thread) and re-invalidate so
                // the scene re-records and re-publishes.
                if (NotePresentFailedFrame())
                {
                    _dispatcher?.BeginInvokeCritical(RecoverFromPersistentPresentFailed);
                }
                else
                {
                    try { _dispatcher?.BeginInvokeCritical(() => { RequestFullInvalidation(); InvalidateWindow(); }); }
                    catch { /* shutting down */ }
                }
            }
            else if (!ended && IsRecoverableRenderPipelineFailure(endResult, "End"))
            {
                // Surface device loss to the UI thread NOW instead of waiting
                // for the next frame's TryBeginDraw to throw — saves a frame of
                // latency and stops this loop from re-submitting against a
                // removed device meanwhile. External present pacing is never
                // active while the render thread runs, so there is no credit
                // to return on this path.
                MarshalRenderRecovery(new RenderPipelineException(
                    stage: "End",
                    result: endResult,
                    resultCode: (int)endResult,
                    hwnd: Handle,
                    width: rt.Width,
                    height: rt.Height,
                    dpiX: (float)(_dpiScale * 96.0),
                    dpiY: (float)(_dpiScale * 96.0),
                    backend: rt.Backend.ToString()));
            }
        }
        finally
        {
            if (!ended && rt.IsDrawing) { try { rt.TryEndDraw(); } catch { } }
            dc.TrimCacheIfNeeded();   // FIX: cache trim now on the owning (render) thread
        }
    }

    // Nonzero while a render-thread-marshalled recovery is queued or running on
    // the UI thread. One GPU switch produces a burst of failures on the render
    // thread (EndDraw DEVICE_LOST, then next frame's BeginDraw throw, ...);
    // without this latch each one queues its own recovery, the second disposes
    // the RT the first just rebuilt, and two MarkRecoverableRenderFailure calls
    // from a single incident trip the backend-fallback threshold — permanently
    // downgrading the window to the software backend.
    private int _recoveryMarshalPending;

    private void MarshalRenderRecovery(RenderPipelineException ex)
    {
        int alreadyPending = Interlocked.CompareExchange(ref _recoveryMarshalPending, 1, 0);
        if (alreadyPending != 0)
        {
            return; // a recovery for this incident is already queued — coalesce
        }

        try
        {
            _dispatcher?.BeginInvokeCritical(() =>
            {
                try
                {
                    // FIX #5 contract: only touch the RT from this thread when the
                    // render thread actually parked. If it is wedged inside a
                    // native present (>1 s), a concurrent EndDraw here would be
                    // two threads in the same swap chain — the recovery path
                    // re-parks and safely defers instead.
                    bool parked = RequestRenderThreadIdle();
                    if (parked && RenderTarget?.IsDrawing == true) { try { RenderTarget.TryEndDraw(); } catch { } }
                    HandleRecoverableRenderPipelineFailure(ex, "RenderThread");
                    ResumeRenderThread();
                }
                finally
                {
                    Volatile.Write(ref _recoveryMarshalPending, 0);
                }
            });
        }
        catch
        {
            // shutting down — release the latch so a later marshal isn't blocked
            Volatile.Write(ref _recoveryMarshalPending, 0);
        }
    }

    // UI thread: coalesce recording requests while the worker owns a capture.
    // Completion asks for the newest UI state without blocking the message pump.
    private void PublishFrameToRenderThread(int lifecycleGeneration, RenderTarget renderTarget)
    {
        _rtPipelineTrace?.Mark(RenderPipelineStage.CaptureRequested);
        var scheduler = _rtCaptureScheduler;
        if (scheduler is null || !IsRenderLifecycleCurrent(lifecycleGeneration, renderTarget)) return;
        if (!scheduler.TryBeginCapture(out long ticket))
        {
            _rtPipelineTrace?.Mark(RenderPipelineStage.CaptureCoalesced);
            return;
        }
        _rtPipelineTrace?.Mark(RenderPipelineStage.CaptureAcquired, ticket);

        bool published = false;
        try
        {
            published = RecordAndPublishFrameToRenderThread(lifecycleGeneration, renderTarget, scheduler, ticket);
        }
        finally
        {
            if (!published && scheduler.Complete(ticket, retryPending: false) == RenderCaptureCompletion.CaptureRequested)
                ScheduleLatestRenderThreadCapture(scheduler, ticket, lifecycleGeneration, renderTarget);
        }
    }

    private bool RecordAndPublishFrameToRenderThread(int lifecycleGeneration, RenderTarget renderTarget, RenderCaptureScheduler scheduler, long ticket)
    {
        if (!IsRenderLifecycleCurrent(lifecycleGeneration, renderTarget)) return false;

        // Snapshot the native viewport belonging to the newest settled layout.
        // Input/layout keep advancing while a previous capture is on the worker;
        // this method runs as soon as it is ready, without a resize quiet period.
        long captureResizeVersion = _pendingResizeVersion;
        bool captureHasPendingResize = _hasPendingResize;
        int capturePhysicalWidth = captureHasPendingResize
            ? _pendingResizeWidth
            : renderTarget.Width;
        int capturePhysicalHeight = captureHasPendingResize
            ? _pendingResizeHeight
            : renderTarget.Height;
        bool captureSimplifiesEffects = _isSizing;

        var host = Visual.RenderCacheHost;
        var recorder = host?.CreateFrameRecorder(captureSimplifiesEffects);
        if (host == null || recorder == null)
        {
            // Host can't whole-frame capture: latch to inline for this window and
            // JOIN the render thread (FIX: don't leave it alive owning the RT while
            // the UI thread resumes ownership).
            _renderThreadDisabledForSchemaGap = true;
            _ = TryCompleteRenderThreadSchemaFallback();
            // The window now lives on the inline path permanently — hand present
            // pacing to the event-driven scheduler it would otherwise have missed
            // (StartRenderThreadIfSupported won't resurrect the thread: the latch
            // blocks it), so a slow compositor can't pin the UI thread here either.
            ScheduleDeferredRender(1);
            return false;
        }

        _rtRecordedFrameCount++;
        long captureTimestampTicks = Stopwatch.GetTimestamp();
        long recordedTimestampTicks = 0;
        _rtPipelineTrace?.Mark(RenderPipelineStage.RecordStart, ticket, timestampTicks: captureTimestampTicks);
        object drawing;
        bool recorded = false;
        try
        {
            Render(recorder);
            try { DevToolsOverlay?.DrawOverlay(recorder); } catch { }
            recorded = true;
        }
        finally
        {
            // Always exit the whole-frame scope even if the tree walk throws.
            drawing = host.FinishRecord(recorder);
            recordedTimestampTicks = _rtPhaseCaptureEnabled ? Stopwatch.GetTimestamp() : 0;
            _rtPipelineTrace?.Mark(RenderPipelineStage.RecordEnd, ticket, timestampTicks: recordedTimestampTicks);
            if (!recorded) DrawingLifetime.Release(drawing);
        }

        bool transferred = false;
        FrameCapture? replaced = null;
        try
        {
            // Render(recorder) walks user-extensible visuals. A callback can close
            // or externally destroy the window; never publish that stale capture to
            // the render thread after its lifecycle token has been invalidated.
            if (!IsRenderLifecycleCurrent(lifecycleGeneration, renderTarget)) return false;
            if (_pendingResizeVersion != captureResizeVersion)
            {
                // A re-entrant WM_SIZE superseded the layout while user rendering was
                // being recorded. Drop only this stale capture and immediately render
                // the already-current managed size on the next frame-clock turn.
                RequestFullInvalidation();
                InvalidateWindow();
                return false;
            }

            // schema-gap (render-thread path): the capture hit content it can't
            // represent (windowless WebView punch, video surface, ink-layer blit, …).
            // Don't publish a lossy frame — permanently fall back to the inline UI
            // path for this window (latch so RT recreation can't resurrect the lossy
            // path) and STOP+JOIN the render thread before the UI resumes RT ownership.
            // Dirty state is preserved so the rescheduled inline frame repaints.
            if (drawing is Jalium.UI.Media.Rendering.RecordedDrawing d && !d.IsFullyRecordable)
            {
                _renderThreadDisabledForSchemaGap = true;
                _ = TryCompleteRenderThreadSchemaFallback();
                // Same as the host-null latch above: the inline path this window
                // falls back to gets event-driven present pacing.
                ScheduleDeferredRender(1);   // repaint inline (dirty intact)
                return false;
            }

            // Close the UI-thread half of the frame clock here: everything after this point
            // (BeginDraw wait, Replay, Present) is the worker's, and it reports that back.
            _debugHud.MarkRender();
            var (hudLayoutMs, hudRecordMs) = _debugHud.CaptureSplitForDeferredPresent();

            var cap = new FrameCapture
            {
                Drawing = drawing,
                CaptureTimestampTicks = captureTimestampTicks,
                UiStartedTimestampTicks = _rtUiFrameStartTimestamp != 0 ? _rtUiFrameStartTimestamp : captureTimestampTicks,
                RecordedTimestampTicks = recordedTimestampTicks,
                Scheduler = scheduler,
                SchedulerTicket = ticket,
                Target = renderTarget,
                OwnerContext = renderTarget.OwnerContext,
                ContextGeneration = renderTarget.OwnerContextGeneration,
                LifecycleGeneration = lifecycleGeneration,
                PhysicalWidth = capturePhysicalWidth,
                PhysicalHeight = capturePhysicalHeight,
                ResizeVersion = captureHasPendingResize ? captureResizeVersion : 0,
                SimplifyEffects = captureSimplifiesEffects,
                HudLayoutMs = hudLayoutMs,
                HudRecordMs = hudRecordMs,
                HudDirtyElements = _dirtyElements.Count,
            };

            // Publish and consume dirty state as one lifecycle transaction. If
            // teardown, recovery, or schema fallback won the race after recording,
            // leave dirty intact and never expose this stale capture to the worker.
            lock (_renderLifecycleGate)
            {
                if (!IsRenderLifecycleCurrent(lifecycleGeneration, renderTarget) ||
                    !_rtActive || _renderThread == null || _renderThreadStop ||
                    !ReferenceEquals(renderTarget.OwnerContext, cap.OwnerContext))
                {
                    return false;
                }

                lock (_rtChannelLock)
                {
                    replaced = _rtPendingFrame;
                    _rtPendingFrame = cap;
                    _rtPipelineTrace?.Mark(RenderPipelineStage.Published, ticket);
                    transferred = true;
                    lock (_dirtyLock)
                    {
                        _dirtyElements.Clear();
                        _dirtyFreeRects.Clear();
                        _fullInvalidation = false;
                    }
                }
            }
            _rtFrameAvailable?.Set();
            return true;
        }
        finally
        {
            DrawingLifetime.Release(replaced?.Drawing);
            if (!transferred) DrawingLifetime.Release(drawing);
        }
    }

    private void StartFramePacerIfSupported()
    {
        if (!EnableFramePacer) return;
        // FIX: the swap-chain frame-latency waitable is auto-reset / single-
        // consumer. The render thread (when enabled) is the consumer that moves
        // the BeginDraw wait off the UI thread; the legacy pacer must NOT also
        // wait on the same handle — that is the v5 two-waiter trap where each
        // signal is won by one thread and the loser stalls to the 16ms timeout.
        // Render thread supersedes the pacer.
        if (_renderThread?.IsAlive == true) return;
        if (_framePacerThread != null) return;  // already started
        var rt = RenderTarget;
        if (rt == null) return;
        nint waitable = rt.GetFrameLatencyWaitable();
        if (waitable == nint.Zero) return;  // backend doesn't expose a waitable — fall back to timer
        _frameLatencyWaitable = waitable;
        _framePacerStopFlag = 0;
        var thread = new Thread(FramePacerLoop)
        {
            IsBackground = true,
            Name = "Jalium.FramePacer",
        };
        _framePacerThread = thread;
        thread.Start();
    }

    private void StopFramePacer()
    {
        var thread = _framePacerThread;
        if (thread == null) return;
        _framePacerStopFlag = 1;
        // Up to one poll period (~16 ms) for the loop to observe the flag.
        // Don't block on Join indefinitely — if the wait API is hung the
        // background thread is harmless once the swap chain handle is gone.
        thread.Join(200);
        _framePacerThread = null;
        _frameLatencyWaitable = nint.Zero;
        Interlocked.Exchange(ref _framePending, 0);
    }

    private void FramePacerLoop()
    {
        nint waitable = _frameLatencyWaitable;
        while (_framePacerStopFlag == 0 && waitable != nint.Zero)
        {
            // Short poll: blocks at most one vsync. WAIT_OBJECT_0 means the
            // swap chain just released a back buffer; the pacer's only job
            // is to translate that into a dispatcher post when a frame is
            // pending. WAIT_TIMEOUT means no signal yet — loop, re-check stop.
            uint waitResult = WaitForSingleObjectEx(waitable, FRAME_PACER_POLL_MS, false);
            if (_framePacerStopFlag != 0) break;
            if (waitResult != 0 /* WAIT_OBJECT_0 */) continue;  // timeout or APC abandon — loop
            if (Interlocked.Exchange(ref _framePending, 0) != 1) continue;  // no pending render
            // Hand off to the UI dispatcher. BeginInvokeCritical schedules
            // ProcessRender in the high-priority queue so it runs before
            // ordinary input/dispatch work piles up.
            try { _dispatcher?.BeginInvokeCritical(ProcessRender); } catch { /* shutdown race */ }
        }
    }

    // ── External present pacing（事件驱动 present 调度）─────────────────────
    // 根治"慢合成环境（核显切换 / 遮挡节流 / 远程虚拟显示器）整窗卡死"：
    // 旧模型里 UI 线程要么阻塞在 Present(1)（vsync 对齐，实测 DWM buffer-retire
    // 130-460ms 全落 UI 线程），要么阻塞在 BeginDraw 的 16ms-waitable 超时 +
    // 1ms timer 重试忙等循环（每帧 ~30 圈，等待只是换了位置——见 D3D12RT
    // CreateSwapChain 内的 4 配置 A/B 注释）。新模型把 swap-chain frame-latency
    // waitable 的消费权上移到这里：线程池 RegisterWaitForSingleObject 把信号转成
    // 一个 present credit，UI 线程只在拿到 credit 时才进 BeginDraw（native 在
    // external-pacing 模式下不再等 waitable，Present 永远 sync-interval 0 不阻塞）。
    // DWM 慢只会降低上屏频率（dirty 自然累积、丢帧合并、动画时钟照常推进），
    // 永远不再阻塞输入 / 布局 / 动画。正常环境下 waitable 以 vblank 节奏 signal，
    // 帧节奏与旧 vsync 模型一致。
    //
    // credit 守恒：waitable 是 auto-reset、计数 = MaxFrameLatency(=1)，消费即
    // 拥有。一个 credit 只在两种情况下回到池里：① present 成功 → DWM retire →
    // waitable signal → 回调转 credit；② 本帧消费了 credit 但最终没 present
    // （BeginDraw fence 失败 / TryEndDraw 失败）→ 显式归还。漏掉任何一条都会
    // 死锁在"credit 永远不来"；多归还则退化为 Present 内 DXGI 自身排队（短暂
    // 阻塞，不丢正确性）。resize / RT 重建后信号计数语义不可依赖，统一重置。
    private volatile bool _swapPacingActive;
    private int _swapCredit;            // 可立即开帧的 present 名额（计数信号量，上限 _swapCreditCap）
    private int _swapCreditCap = 1;     // = swap chain 的 MaxFrameLatency（默认 1；JALIUM_MAX_FRAME_LATENCY 实验旋钮）
    private int _swapWaitRegistered;    // 1 = 线程池等待已挂（CAS 幂等）
    private volatile bool _renderPendingOnSwap;  // miss 时置位：credit 到位后需要调度渲染
    private RegisteredWaitHandle? _swapRegisteredWait;
    private ManualResetEvent? _swapWaitEvent;   // 包装 native HANDLE（不拥有）
    private long _swapWaitTimeoutCount;          // 诊断：500ms 兜底超时次数
    // 串行化 arm/disarm 与线程池超时回调的重注册：CAS 成功到 _swapRegisteredWait
    // 赋值之间若被 Stop 插入，新注册会逃过 Unregister、随后在已被 RT.Dispose 关闭
    // 的 HANDLE 上等待（UB）。低频路径，锁无热路径代价。
    private readonly object _swapPacingLock = new();

    private void StartExternalPresentPacingIfSupported()
    {
        void Trace(string reason)
        {
            if (PacingTraceEnabled) Debug.WriteLine($"[pacing-trace] Start: {reason} (win={Title})");
        }

        StopExternalPresentPacing();   // RT 重建路径：刷新句柄 + 重置状态
        ResetPresentHandshakeQueue();
        if (_nativeWindowHidden) { Trace("skip: nativeWindowHidden"); return; }
        // Cross-platform host (Android 等)：无 DXGI frame-latency waitable。
        if (_platformWindow != null) { Trace("skip: platformWindow"); return; }
        // 渲染线程运行中不启用：present 阻塞落在渲染线程，本就不卡 UI；且
        // waitable 必须单消费者（v5 双等待者陷阱），渲染线程路径里 native
        // BeginDraw 是那个消费者。判定用"线程实际存活"而非 EnableRenderThread
        // 环境变量——schema-gap latch 会永久停掉渲染线程改走 inline 路径，
        // 那之后这个窗口理应获得 inline 路径的全部能力（latch 点会重新调用
        // 本方法接管 pacing）。
        if (_renderThread?.IsAlive == true) { Trace("skip: renderThread alive"); return; }
        // JALIUM_DISABLE_VSYNC 是 benchmark/动画人群的显式选择：非对齐 present、
        // 不限帧。健康合成器上旧 inline 路径的 waitable 等待即到即过，没有本
        // 调度器要解决的 16ms 卡顿；接管反而给每帧加一圈线程池+dispatcher 跳。
        if (VSyncDisabledByEnv) { Trace("skip: JALIUM_DISABLE_VSYNC"); return; }
        var rt = RenderTarget;
        if (rt == null || !rt.IsValid) { Trace("skip: invalid render target"); return; }
        nint waitable = rt.GetFrameLatencyWaitable();
        if (waitable == nint.Zero) { Trace("skip: no waitable"); return; }   // 非 D3D12 / 降级阶梯 Flags=0 → 旧路径
        // legacy frame-pacer 实验（JALIUM_ENABLE_FRAME_PACER）也常驻等待同一个
        // auto-reset waitable——本调度器接管前必须停掉它，否则两个消费者抢信号，
        // pacer 抢到的每个信号都被无声丢弃（其 _framePending 无人置位），credit
        // 永远不来。external pacing 是 pacer 思路的功能超集。
        StopFramePacer();
        lock (_swapPacingLock)
        {
            var ev = new ManualResetEvent(false);
            ev.SafeWaitHandle.Dispose();
            // ownsHandle:false——HANDLE 归 swap chain 所有，RenderTarget.Dispose 关闭它；
            // StopExternalPresentPacing 必须先于 RT Dispose 执行（见窗口关闭路径）。
            ev.SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(waitable, ownsHandle: false);
            _swapWaitEvent = ev;
            rt.SetExternalPresentPacing(true);
            // credit 播 0：swap chain 创建时 DXGI 已预置 MaxFrameLatency 个信号，
            // 由首次 miss 挂上的回调立即转换成 credit（信号 pending 时注册即刻满足）。
            // 播种非零会与预置信号叠加，让稳态管线静默加深。桶深 = native 的
            // 真实 MaxFrameLatency（默认 1，JALIUM_MAX_FRAME_LATENCY 可覆盖）——
            // 唯一真源是 native，经 GetPresentInfo 回读，绝不双轨配置。
            int cap = 1;
            var presentInfo = rt.GetPresentInfo();
            if (presentInfo is { MaxFrameLatency: > 0 } pi)
            {
                cap = Math.Min(pi.MaxFrameLatency, 8);
            }
            _swapCreditCap = cap;
            Interlocked.Exchange(ref _swapCredit, 0);
            Interlocked.Exchange(ref _swapWaitRegistered, 0);
            _renderPendingOnSwap = false;
            _swapPacingActive = true;
        }
        Trace($"ACTIVE cap={_swapCreditCap}");
    }

    private void StopExternalPresentPacing()
    {
        RegisteredWaitHandle? rw;
        ManualResetEvent? ev;
        lock (_swapPacingLock)
        {
            _swapPacingActive = false;
            _renderPendingOnSwap = false;
            rw = _swapRegisteredWait;
            _swapRegisteredWait = null;
            Interlocked.Exchange(ref _swapWaitRegistered, 0);
            ev = _swapWaitEvent;
            _swapWaitEvent = null;
        }
        if (rw != null)
        {
            // 阻塞式注销：调用方紧接着就会 RenderTarget.Dispose 关闭 waitable
            // HANDLE——必须确保在途回调与底层等待已完全离开该句柄（对注册等待中
            // 的句柄 CloseHandle 是未定义行为）。100ms 上限防线程池饥饿恶化成卡死。
            var done = new ManualResetEvent(false);
            try { if (rw.Unregister(done)) done.WaitOne(100); }
            catch { /* already gone */ }
            finally { done.Dispose(); }
        }
        try { ev?.Dispose(); } catch { /* non-owning wrapper */ }
        try
        {
            var rt = RenderTarget;
            if (rt != null && rt.IsValid) rt.SetExternalPresentPacing(false);
        }
        catch { /* RT mid-teardown */ }
    }

    private void EnsureSwapWaitRegistered()
    {
        if (!_swapPacingActive) return;
        if (Interlocked.CompareExchange(ref _swapWaitRegistered, 1, 0) != 0) return;
        lock (_swapPacingLock)
        {
            // 复查：CAS 与进锁之间 Stop 可能已经 disarm（并清掉了 registered 标志，
            // 但本线程的 CAS 又把它置回了 1）——这里必须回滚并放弃注册。
            if (!_swapPacingActive || _swapWaitEvent == null)
            {
                Interlocked.Exchange(ref _swapWaitRegistered, 0);
                return;
            }
            try
            {
                // 500ms 超时只是防"信号丢失"的心跳兜底：超时回调不伪造 credit（伪造
                // 会让 Present 落回 DXGI 排队阻塞），只在 credit 仍未到时继续追等。
                _swapRegisteredWait = ThreadPool.RegisterWaitForSingleObject(
                    _swapWaitEvent, OnSwapWaitableSignaled, null, 500, executeOnlyOnce: true);
            }
            catch
            {
                Interlocked.Exchange(ref _swapWaitRegistered, 0);
                ScheduleDeferredRender(GpuBusyRetryDelayMs);   // 兜底退回 timer 重试
            }
        }
    }

    private void OnSwapWaitableSignaled(object? state, bool timedOut)
    {
        Interlocked.Exchange(ref _swapWaitRegistered, 0);
        if (timedOut)
        {
            Interlocked.Increment(ref _swapWaitTimeoutCount);
            // 不伪造 credit；present 仍在 DWM 手里（慢合成下 retire 可达 460ms+，
            // 多个 500ms 周期是预期内的），credit 没回来就继续追下一个信号。
            if (_swapPacingActive && Volatile.Read(ref _swapCredit) < _swapCreditCap)
            {
                EnsureSwapWaitRegistered();
            }
            return;
        }
        // The same signal that grants the next present credit is the only
        // public evidence that a queued Present retired.
        if (_swapPacingActive)
        {
            NotePresentRetired();
        }
        // credit 的唯一节拍源就是 waitable 信号本身——它是"上一帧已 retire、
        // back buffer 可写、下一次 Present 不会阻塞"的权威信号。
        //
        // 【撤回记录 2026-06-10】曾在此叠加 DwmFlush"合成节拍门"（密集期等一拍
        // 全局合成再发 credit，防连续动画 40fps 白渲染占线）。两个致命缺陷：
        // ① DWM 合成按需——静止桌面不合成，无条件门让低频应用陷入
        //   渲染等credit→credit等合成→合成等屏幕变化 的循环依赖（帧间隔 1.8s+）；
        // ② 改成"密集期才过门"后仍错：DwmFlush 是【全局】合成节拍，而 retire 是
        //   【per-window】的——大窗口（如 1344x852 Gallery）在远程 IDD 上 retire
        //   ~164ms 慢于全局节拍 ~110ms，门过早放行 credit → 下一帧 Present 撞
        //   MFL=1 的未-retire 墙 → presentBlock 164ms 落回 UI 线程（恰是本调度器
        //   要消灭的形态）。小窗探针（retire 25ms）测不出此失配。
        // 防占线的正确手段是"只在有渲染意图时调度"（下方 pending 检查），而重帧
        // 应用的 retire 本来就慢，渲染节奏天然被 waitable 配平。
        AddSwapCredit();
        if (!_swapPacingActive) return;
        // MFL>1 时一次只消费得到一个信号；若还差名额（credit 未满且仍有
        // pending in-flight），立刻续挂等待去收下一个。
        if (Volatile.Read(ref _swapCredit) < _swapCreditCap)
        {
            EnsureSwapWaitRegistered();
        }
        // 只在确有挂起的渲染意图时调度——无条件调度会在连续动画下叠加每秒
        // 几十次 dispatcher 空转，进一步挤压输入处理。丢失唤醒由
        // TryBeginDrawOrScheduleRetry 的 double-check 兜底（pending 置位后
        // 它会再取一次 credit）。
        if (_renderPendingOnSwap)
        {
            _renderPendingOnSwap = false;
            // Consume the frame-clock handoff bit together with this waitable
            // handoff. Scheduled is claimed atomically so a simultaneous frame
            // tick cannot enqueue a duplicate ProcessRender.
            ClearRenderFlag(RenderFlag_DirtyBetween);
            if (TrySetRenderFlag(RenderFlag_Scheduled))
            {
                try { _dispatcher?.BeginInvokeCritical(ProcessRender); } catch { /* shutting down */ }
            }
        }
    }

    /// <summary>
    /// 本帧消费了 present credit 但最终没有 present 成功（BeginDraw 的 fence /
    /// 设备失败、TryEndDraw 失败）——归还 credit，否则 DWM 永远不会 retire 出
    /// 新信号，调度死锁在"credit 永远不来"。
    /// </summary>
    private void ReturnSwapCreditAfterFailedPresent()
    {
        if (_swapPacingActive) AddSwapCredit();
    }

    /// <summary>计数信号量入账，clamp 到 MaxFrameLatency 上限（多还塌缩，无害）。</summary>
    private void AddSwapCredit()
    {
        if (Interlocked.Increment(ref _swapCredit) > _swapCreditCap)
        {
            Interlocked.Decrement(ref _swapCredit);
        }
    }

    /// <summary>尝试消费一个 present 名额；失败时余额不变。</summary>
    private bool TryTakeSwapCredit()
    {
        if (Interlocked.Decrement(ref _swapCredit) >= 0) return true;
        Interlocked.Increment(ref _swapCredit);
        return false;
    }

    private bool TryBeginDrawOrScheduleRetry()
    {
        if (PacingTraceEnabled && _pacingTraceCount < 200)
        {
            _pacingTraceCount++;
            Debug.WriteLine($"[pacing-trace] TryBegin: active={_swapPacingActive} sizing={_isSizing} credit={Volatile.Read(ref _swapCredit)} cap={_swapCreditCap} pending={_renderPendingOnSwap}");
        }
        Jalium.UI.Diagnostics.HoverTrace.Gauge(Jalium.UI.Diagnostics.HoverTrace.G_CREDIT, Volatile.Read(ref _swapCredit));
        Jalium.UI.Diagnostics.HoverTrace.Gauge(Jalium.UI.Diagnostics.HoverTrace.G_PENDING, _renderPendingOnSwap ? 1 : 0);
        Jalium.UI.Diagnostics.HoverTrace.Gauge(Jalium.UI.Diagnostics.HoverTrace.G_WAITREG, Volatile.Read(ref _swapWaitRegistered));
        if (_swapPacingActive)
        {
            // Live resize keeps applying every WM_SIZE to layout immediately,
            // but only opens a GPU frame after DXGI reports a writable buffer.
            // If several sizes arrive while the previous frame is in flight,
            // their dirty/layout state stays pending and the signal callback
            // renders the newest state. No timer debounce and no stale frame is
            // presented; this only removes UI-thread waiting and obsolete GPU work.
            if (!TryTakeSwapCredit())
            {
                // 先声明渲染意图再挂等待：回调只在 pending 置位时才调度
                // ProcessRender（防连续动画下每信号一次的 dispatcher 空转）。
                _renderPendingOnSwap = true;
                EnsureSwapWaitRegistered();
                // double-check：信号可能在上面消费尝试与 Register 之间被一个
                // 在途回调转成 credit——丢失唤醒会让本次渲染请求等满一整个
                // DWM 周期（慢合成下 460ms+），这里补救性再取一次。
                if (!TryTakeSwapCredit())
                {
                    Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.CREDIT_MISS);
                    // Not a "begin fail" for the HUD: a credit miss is the
                    // event-driven scheduler's normal deferral, not a GPU stall.
                    if (DebugRender) System.Diagnostics.Debug.WriteLine("[TryBeginDraw] SKIP: no present credit (event-driven wait armed)");
                    // dirty 保留；OnSwapWaitableSignaled 到点调度 ProcessRender。
                    // 不再走 1ms timer 重试——那个循环每圈都在 native waitable 上
                    // 阻塞 16ms，慢合成下 UI 线程 94% 时间被钉死，正是本次重构
                    // 要根治的形态。
                    return false;
                }
                // double-check 拿到了 credit——渲染意图已兑现，撤销 pending
                // 防止下一个回调多调度一轮（无害但白占 dispatcher）。
                _renderPendingOnSwap = false;
            }
            if (RenderTarget?.TryBeginDraw() == true)
            {
                Volatile.Write(ref _beginDrawFailureStreak, 0);
                return true;
            }
            // external pacing 下 BeginDraw 不等 waitable，失败=fence/设备问题。
            // 本帧没花掉 present 名额 → 归还 credit，沿用 timer 重试兜底。
            ReturnSwapCreditAfterFailedPresent();
            _debugHud.OnBeginFail();
            Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.BEGIN_FAIL);
            if (DebugRender) System.Diagnostics.Debug.WriteLine("[TryBeginDraw] FAIL: fence/device busy (credit returned)");
            ScheduleDeferredRender(NextBeginDrawRetryDelayMs());
            return false;
        }

        if (RenderTarget?.TryBeginDraw() == true)
        {
            Volatile.Write(ref _beginDrawFailureStreak, 0);
            // Non-pacing path: native BeginDraw consumed the frame-latency
            // waitable, so at least one previously queued Present retired.
            NotePresentRetired();
            return true;
        }

        _debugHud.OnBeginFail();
        if (DebugRender) System.Diagnostics.Debug.WriteLine("[TryBeginDraw] FAIL: GPU busy");

        if (PlatformFactory.IsAndroid && RenderTarget?.Backend == RenderBackend.Vulkan)
        {
            // Bank the damage until the next display tick. The Android driver
            // can still be consuming this slot for several refresh intervals.
            // Keep input responsive without starting a 1 ms timer per retry.
            SetRenderFlag(RenderFlag_DirtyBetween);
            CompositionTarget.RequestFrame();
            return false;
        }

        // 总是显式调度一次重试——绝不能依赖 CompositionTarget.IsActive 下"下一个动画 tick 会
        // 顺带重绘"。IsActive 只表示存在长寿命订阅者（状态栏时钟、未结束的滚动惯性等），并不
        // 保证 tick 真的会及时到来；漏掉调度时，BeginDraw 失败的那一帧（典型：resize 刚结束、
        // 内容仍处 backdrop 降级 + 尺寸过渡态）会一直停在屏幕上，直到鼠标移动经
        // InvalidateWindow 才被调度——正是"resize 后所有特效失效 / 内容向右下偏移 / 需鼠标
        // 经过才刷新"的根因。InvalidateWindow 早先已对同一个 IsActive 陷阱做过同款修复（不再
        // 依赖 RenderFlag_DirtyBetween，总是调度 ProcessRender），这里与之对齐。
        // ScheduleDeferredRender 经 TrySetRenderFlag(Scheduled) 幂等：动画进行中与动画 tick
        // 并存也不会重复渲染（先到者渲染并清 dirty，后到者 RenderFlag_Rendering 早退）。
        ScheduleDeferredRender(NextBeginDrawRetryDelayMs());

        return false;
    }

    /// <summary>
    /// Retry delay for a failed TryBeginDraw: <see cref="GpuBusyRetryDelayMs"/> for the
    /// first <see cref="GpuBusyRetryFastAttempts"/> consecutive failures, then doubling
    /// per failure up to one refresh interval. See <see cref="_beginDrawFailureStreak"/>.
    /// </summary>
    private int NextBeginDrawRetryDelayMs()
    {
        int streak = Interlocked.Increment(ref _beginDrawFailureStreak);
        if (streak <= GpuBusyRetryFastAttempts)
        {
            return GpuBusyRetryDelayMs;
        }

        int shift = Math.Min(streak - GpuBusyRetryFastAttempts, 6);
        int capMs = Math.Max(GpuBusyRetryDelayMs, 1000 / CurrentWindowFrameRate);
        return Math.Min(capMs, GpuBusyRetryDelayMs << shift);
    }

    /// <summary>
    /// Core rendering logic shared by both Dispatcher-based and WM_PAINT paths.
    /// Performs layout, submits dirty rects, and renders the visual tree.
    ///
    /// Retained mode rendering:
    /// - When nothing is dirty, skip the frame entirely (GPU idle).
    /// - When dirty elements exist, push an ALIASED D2D clip to the dirty region
    ///   and render only that area. ALIASED mode creates hard pixel boundaries
    ///   with no semi-transparent edge artifacts (unlike PER_PRIMITIVE mode).
    /// - Present1 dirty rects tell DWM which areas changed; FLIP_SEQUENTIAL
    ///   copies non-dirty areas from the previously presented buffer automatically.
    /// - Falls back to full render on first frame, resize, theme change, etc.
    /// - ProcessRender rate-limits to display refresh rate when no animation is active,
    ///   preventing GPU saturation from rapid input events (scrolling, mouse drag).
    /// </summary>
    private int _renderFrameLogCount;
    // ── Off-thread animation probe (Increment 1 — architecture hard gate) ──
    // Env-gated (JALIUM_DCOMP_ANIM_PROBE). On the first frame of a COMPOSITION
    // window (AllowsTransparency=true → WS_EX_NOREDIRECTIONBITMAP), creates ONE
    // self-driving DComp visual, then lets the app go idle. The whole off-thread
    // architecture rests on one unverified assumption: that DWM drives an
    // IDCompositionAnimation autonomously at vblank with NO app present. This probe
    // measures exactly that, cheaply. Put it on a composition window with NO other
    // animation (so the app genuinely idles), then confirm with PresentMon that the
    // app present rate is ≈0 while the amber block keeps sliding. If the block
    // freezes when the app idles, the direction is void — abandon for the cost of
    // one native function.
    private static readonly bool AnimProbeEnabled = IsEnvironmentSwitchEnabled("JALIUM_DCOMP_ANIM_PROBE");
    private bool _animProbeDone;
    private nint _animProbeVisual;

    private void MaybeFireAnimProbe()
    {
        if (!AnimProbeEnabled || _animProbeDone) return;
        var rt = RenderTarget;
        if (rt == null || !rt.IsValid) return;   // not ready yet — retry next frame
        if (!ShouldUseCompositionRenderTarget())
        {
            _animProbeDone = true;
            Debug.WriteLine("[AnimProbe] SKIP: window is NOT a composition window. Set AllowsTransparency=true on the test window to evaluate the gate.");
            return;
        }
        _animProbeDone = true;

        int w = Math.Clamp(rt.Width / 3, 80, 320);
        int h = Math.Max(12, (int)(16 * _dpiScale));
        int x = 40;
        int y = Math.Max(0, rt.Height / 2 - h / 2);
        float travel = Math.Max(1, rt.Width - w - 80);
        const float periodSec = 1.0f / 1.2f;     // mirror ProgressBar IndeterminateSpeedPerSecond (1.2 track/sec)
        const uint amber = 0xFFFFC107u;           // accent color (matches the screenshot)

        if (rt.TryCreateAnimProbe(x, y, w, h, travel, periodSec, amber, vertical: false, out _animProbeVisual))
            Debug.WriteLine($"[AnimProbe] OK — self-driving DComp visual created (bounds=({x},{y},{w},{h}), travel={travel}px). The app may now idle; the amber block MUST keep sliding. Measure app present rate with PresentMon (expect ≈0).");
        else
            Debug.WriteLine("[AnimProbe] FAILED — CreateAnimProbe returned NOT_SUPPORTED/error. Gate cannot be evaluated on this backend/window.");
    }

    private void RenderFrame()
    { _debugHud.OnRenderFrame();
        _rtPipelineTrace?.Mark(RenderPipelineStage.RenderFrame, detail: Volatile.Read(ref _renderState));
        Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.RF);
        int frameLifecycleGeneration;
        lock (_renderLifecycleGate)
        {
            // A zero HWND does not by itself mean the managed render lifecycle
            // has ended. ForceRenderFrame supports an explicitly supplied render
            // target for offline/test rendering before a native window is shown.
            // Close/WM_DESTROY both invalidate the lifecycle through
            // _managedTeardownStarted, so that is the authoritative teardown gate.
            if (_managedTeardownStarted || _isClosing) return;
            if (_linuxRenderingSuspended) return;
            if (IsAndroidRenderingPaused) return;
            if (HasRenderFlag(RenderFlag_Rendering)) return;
            // A swap-chain resize is mid-flight (native ResizeBuffers can pump a
            // reentrant WM_PAINT through the kernel callback). Beginning a frame now
            // would draw into buffers that are being recreated → AccessViolation.
            if (_resizeInProgress) return;
            if (WindowState == WindowState.Minimized) return;
            SetRenderFlag(RenderFlag_Rendering);
            ClearRenderFlag(RenderRequestsDuringFrame);
            frameLifecycleGeneration = _renderLifecycleGeneration;
        }
        bool traceStartupFrame = _startupFramesTraced < 3 && StartupDiagnostics.IsEnabled;
        if (traceStartupFrame) _startupFramesTraced++;
        using var startupFrame = traceStartupFrame
            ? StartupDiagnostics.Begin("Window.StartupFrame", blocksUiThread: true)
            : default;
        _lastRenderFrameStart = Stopwatch.GetTimestamp();
        _rtUiFrameStartTimestamp = _rtPhaseCaptureEnabled ? _lastRenderFrameStart : 0;

        // RC4-a 帧事务状态：swapped=true 表示本帧已把活动脏集捕获为帧独占集且尚未
        // 收尾（Discard/RetainOrDrop 会把它翻回 false）；finally 兜底对仍未收尾的
        // 捕获集 MergeBack——单一出口审计，任何 return/throw 都不可能弄丢失效。
        bool frameDirtySwapped = false;
        bool deferredConvergenceFlush = false;
        long frameFullSeq = 0;
        RenderTarget? frameRenderTarget = null;
        // This token records ownership acquired by THIS UI-thread RenderFrame.
        // RenderTarget.IsDrawing is shared with the dedicated render worker and
        // therefore cannot prove who opened the native command list: after the
        // publish branch returns, the worker may BeginDraw before this method's
        // finally runs. Ending merely because IsDrawing became true would close
        // the worker's command list while it is still replaying.
        bool ownsNativeDrawSession = false;

        bool TryBeginOwnedNativeDrawSession()
        {
            using var beginDraw = traceStartupFrame
                ? StartupDiagnostics.Begin("Window.StartupFrame.BeginDraw", blocksUiThread: true)
                : default;
            if (!TryBeginDrawOrScheduleRetry())
            {
                return false;
            }

            ownsNativeDrawSession = true;
            return true;
        }

        bool CompleteOwnedNativeDrawSession()
        {
            if (!ownsNativeDrawSession)
            {
                return false;
            }

            try
            {
                using var endDraw = traceStartupFrame
                    ? StartupDiagnostics.Begin("Window.StartupFrame.EndDraw", blocksUiThread: true)
                    : default;
                return CompleteEndDrawOrHandleFailure();
            }
            finally
            {
                // RenderTarget.TryEndDraw clears its drawing state on every
                // result, including recoverable failures.
                ownsNativeDrawSession = false;
            }
        }

        void EndOwnedNativeDrawSessionBestEffort()
        {
            if (!ownsNativeDrawSession)
            {
                return;
            }

            // Clear first so re-entrant recovery/teardown cannot end twice.
            ownsNativeDrawSession = false;
            try { _ = frameRenderTarget?.TryEndDraw(); }
            catch { }
        }

        try
        {
            if (RenderTarget == null || !RenderTarget.IsValid)
            {
                EnsureRenderTarget();
            }

            if (RenderTarget == null || !RenderTarget.IsValid)
            {
                if (_renderFrameLogCount++ < 3)
                    Debug.WriteLine($"[RenderFrame] SKIP: RT still null/invalid after ensure");
                // Without a reschedule this bail is the end of the retry chain:
                // the banked dirty state never re-runs RenderFrame on its own,
                // so a target that stays unavailable would leave the window
                // black until some unrelated invalidation arrives. Keep the
                // recovery timer armed until EnsureRenderTarget succeeds (no
                // backoff escalation — creation failures must not advance the
                // DeviceLost backend-fallback counter).
                ScheduleRenderRecoveryRetry(escalateBackoff: false);
                return;
            }

            // A schema-gap fallback may have timed out while joining a worker
            // stuck in native Present. StopRenderThread already lowered
            // _rtActive, so without this explicit pending-owner gate the code
            // below would immediately enter inline rendering on the same target.
            if (_renderThreadDisabledForSchemaGap && _renderThread != null &&
                !TryCompleteRenderThreadSchemaFallback())
            {
                ScheduleDeferredRender(1);
                return;
            }

            frameRenderTarget = RenderTarget;
            if (frameRenderTarget == null ||
                !IsRenderLifecycleCurrent(frameLifecycleGeneration, frameRenderTarget))
                return;

            // The worker acknowledges a native viewport transition by version.
            // Clear UI-owned pending state only after that acknowledgement; until
            // then every newer capture carries the resize so latest-frame mailbox
            // replacement can never lose it.
            AcknowledgeCommittedRenderThreadResize();

            // The thumb already follows the pointer. Apply its content offset
            // before layout so both are painted in this frame.
            bool scrollDragFrame = false;
            if (_scrollDragCommits is { Count: > 0 } scrollDragCommits)
            {
                scrollDragFrame = true;
                ApplyScrollDragCommits(scrollDragCommits);
                if (!IsRenderLifecycleCurrent(frameLifecycleGeneration, frameRenderTarget))
                    return;
            }

            // Settle layout and the native logical viewport as one latest-size-wins
            // transaction. A native resize/DComp call can re-enter WM_SIZE after
            // UpdateLayout has finished, which leaves a newly-invalid tree paired
            // with the newer render-target size. Rendering that superseded layout
            // is the source of transient missing/reflowed columns during a fast
            // drag. One bounded retry catches the normal re-entrant case; if the
            // size changes yet again, skip this stale frame and let the already
            // scheduled next tick render the newest size.
            const int maxResizeLayoutSettlePasses = 2;
            bool resizeLayoutSettled = false;
            for (int settlePass = 0; settlePass < maxResizeLayoutSettlePasses; settlePass++)
            {
                long resizeVersionBeforeLayout = _pendingResizeVersion;

                using (var layout = traceStartupFrame
                    ? StartupDiagnostics.Begin("Window.StartupFrame.Layout", blocksUiThread: true)
                    : default)
                {
                    UpdateLayoutForRender();
                }
                if (!IsRenderLifecycleCurrent(frameLifecycleGeneration, frameRenderTarget))
                    return;

                // Inline targets commit their native resize here. A live render
                // worker owns its target continuously, so the matching resize is
                // embedded in FrameCapture and performed immediately before that
                // layout is replayed — never by parking the worker from the UI.
                if (!_rtActive)
                {
                    using var resize = traceStartupFrame
                        ? StartupDiagnostics.Begin("Window.StartupFrame.Resize", blocksUiThread: true)
                        : default;
                    FlushPendingRenderTargetResize();
                }
                if (RenderTarget == null || !RenderTarget.IsValid)
                    return;

                frameRenderTarget = RenderTarget;
                if (frameRenderTarget == null ||
                    !IsRenderLifecycleCurrent(frameLifecycleGeneration, frameRenderTarget))
                    return;

                if (_pendingResizeVersion == resizeVersionBeforeLayout &&
                    (_rtActive || !_hasPendingResize))
                {
                    resizeLayoutSettled = true;
                    break;
                }
            }

            if (!resizeLayoutSettled)
            {
                RequestFullInvalidation();
                InvalidateWindow();
                return;
            }

            _debugHud.MarkLayout();

            // Increment-1 architecture gate (env-gated, one-shot). Safe here: no
            // frame command list is open yet, so the probe's one-shot clear queues
            // cleanly on the shared command queue before this frame's BeginDraw.
            MaybeFireAnimProbe();
            if (!IsRenderLifecycleCurrent(frameLifecycleGeneration, frameRenderTarget))
                return;

            // ── Compute dirty region from accumulated dirty elements ──
            // Check dirty AFTER UpdateLayout so layout-triggered invalidations are included.
            // A settled highlight only changes the window-wide dimming when its
            // geometry moves, including when the inspected element is detached.
            if (DevToolsOverlay?.NeedsFullHighlightRedraw == true)
                RequestFullInvalidation();

            bool fullInvalidation;
            bool isFlushFrame = false;
            bool explicitFullInvalidation = false;
            DirtyRegionAggregator? aggregator = null;
            // D3D12 now uses retained-mode dirty rects by default.
            // If a specific driver shows stale-buffer artifacts, the old behavior can be
            // restored with JALIUM_D3D12_FORCE_FULL_REPLAY=1.
            bool supportsPartialPresentation = frameRenderTarget.SupportsPartialPresentation;
            bool requiresBackBufferConvergence = RequiresBackBufferConvergence(
                frameRenderTarget.Backend,
                supportsPartialPresentation);
            bool requiresFullReplay = !supportsPartialPresentation ||
                (frameRenderTarget.Backend == RenderBackend.D3D12 && ForceFullReplayForD3D12) ||
                (frameRenderTarget.Backend == RenderBackend.Vulkan && ForceFullReplayForVulkan) ||
                RequiresFullReplayForBackdrop(frameRenderTarget.Backend, this);
            if (!requiresBackBufferConvergence)
            {
                // Vulkan seeds every acquired image from its canonical retained
                // frame, so rotating through swap images needs no convergence
                // replay. Clear any counter left by a previous D3D12 target.
                _partialPresentsToFlush = 0;
            }
            // _rtActive 只在 UI 线程翻转（Start/StopRenderThread），帧首读入局部对本帧
            // 稳定；swap 条件与后面的分支必须用同一个值，防止中途翻转把捕获集晾在
            // render-thread 路径上。
            bool rtActive = _rtActive;
            int dirtyCountForHud = 0;
            lock (_dirtyLock)
            {
                // Idle frame skip: if nothing is dirty and no explicit full invalidation,
                // skip the frame entirely regardless of backend.  requiresFullReplay means
                // "when we DO render, repaint everything" — it must NOT prevent skipping
                // frames where there is genuinely nothing to render.
                if (!_fullInvalidation && _dirtyElements.Count == 0 && _dirtyFreeRects.Count == 0)
                {
                    // FLIP_SEQUENTIAL follow-up flush: nothing changed this frame, but a
                    // prior present painted the just-changed region onto the CURRENT back
                    // buffer only. Nothing else schedules a frame, so the alternate
                    // buffer(s) keep stale/blank pixels until a resize. Instead of
                    // skipping, re-present the dirty-history union onto the next buffer.
                    // _partialPresentsToFlush is armed after a real present (below) and a
                    // flush frame NEVER re-arms it, so it strictly decreases to 0.
                    if (_partialPresentsToFlush <= 0)
                    {
                        _debugHud.OnSkipped();
                        Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.SKIP_NODIRTY);
                        if (DebugRender) System.Diagnostics.Debug.WriteLine("[RenderFrame] SKIP: no dirty, no fullInvalidation");
                        return;
                    }
                    isFlushFrame = true;
                }

                if (isFlushFrame)
                {
                    // A flush is always a partial-style present rebuilt from the history
                    // ring (see BuildFlushAggregator below) — never a full replay, which
                    // would reseed history mid-drain.
                    fullInvalidation = false;
                }
                else
                {
                    explicitFullInvalidation = _fullInvalidation;
                    fullInvalidation = _fullInvalidation || requiresFullReplay;
                    dirtyCountForHud = _dirtyElements.Count;
                    if (!rtActive)
                    {
                        // RC4-a 事务化消费：把累计脏状态换进帧捕获容器。此后帧内新到的
                        // AddDirtyElement（渲染回调、后台 timer）落入换上来的空活动集，
                        // 不再被旧代码"BeginDraw 成功即 Clear"吞掉；捕获集在 present
                        // 成功时 Discard、空 aggregator 时 RetainOrDrop、其余未 present
                        // 的退出经 finally MergeBack 归还。
                        SwapDirtyForFrame();
                        frameDirtySwapped = true;
                        frameFullSeq = _fullInvalidationSeq;
                    }
                    // render-thread 路径不 swap：PublishFrameToRenderThread 是全帧捕获，
                    // 自己在发布成功后清活动集（语义保持现状）。
                }
            }

            // Recycled controls can invalidate themselves throughout layout. The
            // snapshot already owns that damage once all layout work is settled.
            // Requests during drawing can still set the flag for the next frame.
            if (frameDirtySwapped && HasRenderFlag(RenderFlag_ElementRequested) &&
                !_layoutManager.HasPendingLayout &&
                _scrollCacheRefills is not { Count: > 0 } &&
                !Jalium.UI.Styling.CssEvaluationScheduler.HasPending(Dispatcher))
            {
                ClearRenderFlag(RenderFlag_ElementRequested);
            }

            // Frame-clock and native paint callbacks can run before the idle
            // timer. Apply the deadline to every convergence-only frame.
            if (isFlushFrame && !_isSizing)
            {
                long remaining = _backBufferConvergenceDeadline - Stopwatch.GetTimestamp();
                if (remaining > 0)
                {
                    int delay = (int)Math.Ceiling(remaining * 1000.0 / Stopwatch.Frequency);
                    ScheduleDeferredRender(delay);
                    deferredConvergenceFlush = true;
                    return;
                }
            }

            if (!isFlushFrame)
            {
                if (fullInvalidation) Jalium.UI.Diagnostics.HoverTrace.Bump(Jalium.UI.Diagnostics.HoverTrace.FULL_FRAME);
                if (DebugRender)
                {
                    var reason = explicitFullInvalidation ? "_fullInvalidation" : requiresFullReplay ? "forceFullReplay" : "dirty";
                    System.Diagnostics.Debug.WriteLine($"[RenderFrame] path={( fullInvalidation ? "FULL" : "PARTIAL")} reason={reason} dirtyCount={dirtyCountForHud} fullInv={explicitFullInvalidation}");
                    if (frameDirtySwapped && _frameDirtyElements.Count > 0 && _frameDirtyElements.Count <= 10)
                    {
                        foreach (var (el, entry) in _frameDirtyElements)
                            System.Diagnostics.Debug.WriteLine($"  dirty: {el.GetType().Name} bounds={entry.PreLayoutBounds}");
                    }
                }

                if (!fullInvalidation && frameDirtySwapped)
                {
                    // 捕获集自 swap 起由 UI 线程独占——无锁读。render-thread 路径
                    // （未 swap）根本不需要 aggregator（全帧发布），直接跳过计算。
                    aggregator = ComputeDirtyRegions(_frameDirtyElements, _frameDirtyFreeRects);
                }
                _debugHud.SetDirtyInfo(dirtyCountForHud, aggregator?.GetBoundingBox() ?? Rect.Empty);
            }

            _debugHud.SetBackend(frameRenderTarget.Backend.ToString());
            _debugHud.SetEngine(frameRenderTarget.RenderingEngine.ToString());
            _debugHud.SetWindowSize(frameRenderTarget.Width, frameRenderTarget.Height);
            _debugHud.SetDpiScale((float)_dpiScale);

            // VSync 状态由 EnsureRenderTarget（JALIUM_DISABLE_VSYNC-gated，默认 ON）与
            // WM_ENTERSIZEMOVE/EXITSIZEMOVE 的 resize 开关统一拥有——不再每帧重设。
            // 历史教训：之前这里无条件 SetVSyncEnabled(false) 强制每帧 Present(0)，在核显
            // + 窗口 DWM 合成下让 swap-chain frame-latency waitable 错过 16ms 预算，
            // BeginDraw 的 16ms-超时重试循环每帧累积 ~100ms 卡顿（见 project memory frame-pacing）。

            var windowBounds = new Rect(0, 0, ActualWidth, ActualHeight);

            // Render-thread path (Increment 2): record the whole frame on this (UI)
            // thread and hand it to the render thread, which does BeginDraw/Replay/
            // EndDraw — so the ~110ms iGPU present never blocks the message pump.
            // Full-render only; DComp windows keep _rtActive=false (inline path).
            // FIX (CRASH): on the render-thread path the render thread EXCLUSIVELY
            // owns _drawingContext — creation,
            // DrainPendingRetainedLayers, draw, and TrimCacheIfNeeded all happen in
            // PresentCaptureOnRenderThread. The UI thread must NOT touch it; it
            // previously created / mutated / trimmed _drawingContext while the
            // render thread was mid-Replay into the same context → native brush
            // use-after-free + Dictionary corruption. So publish and return BEFORE
            // creating _drawingContext below.
            if (rtActive)
            {
                // The render-thread path is full-present-every-frame (it calls
                // SetFullInvalidation before each BeginDraw), so it has no partial
                // stale-buffer tail and never arms the flush counter. A flush frame
                // must not be published there — drop it defensively.
                if (isFlushFrame) { _partialPresentsToFlush = 0; return; }
                PublishFrameToRenderThread(frameLifecycleGeneration, frameRenderTarget);
                return;
            }

            // Inline (default) path: only reached when the render thread is off, so
            // the UI thread solely owns _drawingContext from here on.
            var context = ResolveRenderTargetContext(frameRenderTarget);
            _drawingContext ??= new RenderTargetDrawingContext(frameRenderTarget, context);
            // Live resize uses the same flat policy on the normal render path:
            // no stale backdrop sampling and no per-element offscreen serialization.
            _drawingContext.SimplifyBackdropEffects = _isSizing;
            _drawingContext.SimplifyElementEffects = _isSizing;
            // Destroy retained GPU layers orphaned by idle-eviction / detach since
            // the last frame (fence-gated native release) before drawing.
            _drawingContext.DrainPendingRetainedLayers();

            if (isFlushFrame)
            {
                // Rebuild the dirty region from the history ring (read-only — a flush
                // must NOT advance/overwrite history). This is the set of recently
                // presented regions the alternate FLIP buffer has not received yet.
                aggregator = BuildFlushAggregator(windowBounds);
                if (aggregator == null || aggregator.IsEmpty)
                {
                    _partialPresentsToFlush = 0;   // nothing to propagate — stop the chain
                    return;
                }
            }

            if (fullInvalidation)
            {
                // ── Full render path (structural: first frame, resize, theme change,
                //    device recovery, explicit RequestFullInvalidation, force-replay) ──
                // Full render refreshes the CURRENT buffer only. The other N-1
                // swap chain buffers still have stale content. Seed the dirty
                // history with the full window rect so the next N-1 partial frames
                // repaint everything on those buffers. 结构性帧是唯一的 seed 点
                // （全槽 + 重置写指针）：这类帧之后其余 back buffer 内容不可信
                // （ResizeBuffers 后 undefined）。present 前 seed 属过量声明、安全——
                // 失败时脏集经 finally 归还且 _fullInvalidation 未被 Discard 清掉，
                // 重试帧仍走 full。
                if (requiresBackBufferConvergence)
                {
                    SeedDirtyHistoryFullWindow(windowBounds);
                }
                frameRenderTarget.SetFullInvalidation();

                // TryBeginDraw: non-blocking.  If the GPU hasn't finished the
                // previous frame for this swap chain buffer, skip this frame
                // and let the UI thread process input messages instead.
                // Dirty state stays in the frame capture and is merged back by the
                // finally net, so the next attempt renders it.
                if (!TryBeginOwnedNativeDrawSession())
                {
                    return;
                }

                var fullFrameStartTick = Environment.TickCount64;
                try
                {
                    _debugHud.OnFull();
                    ClearBackground(frameRenderTarget);
                    _drawingContext.Offset = Point.Zero;
                    using (var tree = traceStartupFrame
                        ? StartupDiagnostics.Begin("Window.StartupFrame.RenderTree", blocksUiThread: true)
                        : default)
                    {
                        RenderTreeOrCapture(_drawingContext);
                    }
                    if (AbortRenderFrameIfLifecycleChanged(frameLifecycleGeneration, frameRenderTarget)) return;
                    _debugHud.MarkRender();
                    DevToolsOverlay?.DrawOverlay(_drawingContext);
                    if (AbortRenderFrameIfLifecycleChanged(frameLifecycleGeneration, frameRenderTarget)) return;
                    OnRender(frameRenderTarget);
                    if (AbortRenderFrameIfLifecycleChanged(frameLifecycleGeneration, frameRenderTarget)) return;
                    // EndDraw/present 失败不再丢脏：直接 return，捕获集由 finally 归还。
                    if (!CompleteOwnedNativeDrawSession()) { return; }
                    using var postPresent = traceStartupFrame
                        ? StartupDiagnostics.Begin("Window.StartupFrame.PostPresent", blocksUiThread: true)
                        : default;
                    MarkFullFramePainted(fullFrameStartTick);
                    // Present 成功——捕获的脏状态已经上屏，此刻才真正消费掉。
                    // RC4-c：结构性 full 跳过了 ComputeDirtyRegions（LastDirtyBounds 的
                    // 唯一常规写点），Discard 前必须补回写，否则首帧后缓存恒为陈旧值，
                    // 一次性 RenderTransform/RenderOffset 跳变的旧位置永无通道提交。
                    if (frameDirtySwapped)
                    {
                        UpdateLastDirtyBoundsAfterFullPresent();
                        DiscardFrameDirty(frameFullSeq);
                        frameDirtySwapped = false;
                    }
                    ValidateSoftwareResizePaint(frameRenderTarget, frameFullSeq);
                    // A full present refreshes only the CURRENT back buffer; arm the
                    // follow-up flush so the alternate FLIP buffer(s) converge before the
                    // idle-skip stops further frames. (isFlushFrame is always false on the
                    // full path — flush frames force a partial present.)
                    HandlePresentedFrameFlush(isFlushFrame, scrollDragFrame);
                    _debugHud.UpdateOverlay(_debugHudOverlay);
                }
                catch (RenderPipelineException ex)
                {
                    EndOwnedNativeDrawSessionBestEffort();
                    if (HandleRecoverableRenderPipelineFailure(ex, "RenderFrame"))
                    {
                        return;
                    }

                    throw;
                }
                catch
                {
                    EndOwnedNativeDrawSessionBestEffort();
                    throw;
                }
            }
            else if (aggregator == null || aggregator.IsEmpty)
            {
                // Dirty elements exist but their visible bounds are outside the window
                // (e.g., ProgressBar animating off-screen). Nothing to render — GPU idle.
                // RC4-a：不再整锅倒掉——layout 仍无效且仍挂本窗口的条目（新实化子树的
                // 首次失效常在 bounds 就绪前注册；MaxLayoutIterations 截断同型）保留到
                // 下帧限次重试，其余（layout 有效但真越界/零尺寸/脱树）照旧丢弃。
                if (frameDirtySwapped) { RetainOrDropFrameDirty(); frameDirtySwapped = false; }
                // This real frame presented nothing, but an earlier present may have armed a
                // follow-up flush whose alternate buffer still needs converging — keep it alive.
                RescheduleFlushIfArmed();
                return;
            }
            else
            {
                // ── Retained mode partial render ──
                Rect[]? rawSnapshot = null;
                int rawRectCount = 0;
                double rawArea = 0;
                if (!isFlushFrame)
                {
                    // Capture this frame's raw rects BEFORE folding in history — we
                    // store the raw snapshot (what actually changed this frame) in
                    // the ring buffer; history folding is applied to the working
                    // aggregator only, so we don't compound history indefinitely.
                    rawRectCount = aggregator.Count;
                    if (requiresBackBufferConvergence)
                        rawSnapshot = aggregator.Rects.ToArray();
                    // RC2：promote 判定面积在 fold 之前取（本帧真实变更量）。旧代码在
                    // fold 之后测量——首帧 full 把 ring 种成 [W,W] 后，任何脏帧 fold
                    // 进全窗矩形 → 面积恒 >50% → promote → 再 seed 全 ring：吸收态
                    // 回路，partial 路径事实不可达，动画期间每帧整窗重绘。
                    rawArea = aggregator.ComputeRealArea();

                    // Fold in dirty regions from the last N-1 frames so that every
                    // FLIP_SEQUENTIAL buffer has its stale pixels repainted. Because
                    // aggregator absorbs redundant rects the fold is idempotent for
                    // regions that haven't changed.
                    if (requiresBackBufferConvergence)
                    {
                        for (int h = 0; h < DirtyHistoryCount; h++)
                        {
                            var history = _dirtyHistory[h];
                            if (history == null) continue;
                            foreach (var r in history) aggregator.Add(r);
                        }
                    }
                    if (requiresBackBufferConvergence && LegacyPromoteBehavior)
                    {
                        // 逃生门：旧管线在 fold 时（present 前）推进 ring。BeginDraw 连败
                        // 两次会把仍被 N=3 收敛需要的 raw(K-1) 驱逐——正是新管线把提交挪
                        // 到 present 成功后（CommitDirtyHistory）要修的缺陷。
                        _dirtyHistory[_dirtyHistoryIndex] = rawSnapshot;
                        _dirtyHistoryIndex = (_dirtyHistoryIndex + 1) % DirtyHistoryCount;
                    }

                    // DPI-aware margin. Anti-aliased edges on high-density displays
                    // can exceed 2 device pixels; scale the DIP margin accordingly
                    // to avoid subpixel leaks outside the clip.
                    double margin = Math.Max(2.0, 2.0 * Math.Max(1.0, _dpiScale));
                    aggregator.Inflate(margin, windowBounds);

                    if (aggregator.IsEmpty)
                    {
                        // RC4-a：同上方空 aggregator 分支——选择性保留而非清空。
                        if (frameDirtySwapped) { RetainOrDropFrameDirty(); frameDirtySwapped = false; }
                        RescheduleFlushIfArmed();
                        return;
                    }
                }
                // NOTE: a flush frame arrives with an already-built, already-inflated
                // aggregator from BuildFlushAggregator and must NOT touch the history ring.

                // Use the true covered area before folding in back-buffer history.
                // A single rectangle needs one clip and one present region, so a
                // large scrollport can leave the surrounding window untouched.
                double windowArea = ActualWidth * ActualHeight;
                // flush 帧不判 promote，其面积仅进 HUD（保持旧读数口径）；legacy 门
                // 恢复 fold 后判定。
                double judgedArea = (isFlushFrame || LegacyPromoteBehavior)
                    ? aggregator.ComputeRealArea()
                    : rawArea;
                // A flush frame must never promote to full: it is a targeted re-present
                // of already-known history regions and must not call
                // SeedDirtyHistoryFullWindow (which would reseed the ring mid-drain).
                double promotionThreshold = !LegacyPromoteBehavior && rawRectCount == 1 ? 0.90 : 0.5;
                bool promoteToFull = !isFlushFrame && windowArea > 0 && judgedArea > windowArea * promotionThreshold;
                // 口径见 SetDirtyRegionStats 注释：rect 数 = fold 后、面积比 = 判定口径。
                _debugHud.SetDirtyRegionStats(
                    aggregator.Count,
                    windowArea > 0 ? judgedArea / windowArea : 0);

                if (promoteToFull)
                {
                    if (DebugRender)
                        System.Diagnostics.Debug.WriteLine(
                            $"[RenderFrame] PROMOTE raw={judgedArea:F0}px² win={windowArea:F0}px² ratio={judgedArea / windowArea:P0} rawRects={rawRectCount}");
                    if (requiresBackBufferConvergence && LegacyPromoteBehavior)
                    {
                        // 逃生门：旧管线 promote 前整 ring 重播为全窗（并重置写指针）——
                        // 第 K-1 帧刚写入的 raw 随即被覆盖，回路的第二半。
                        SeedDirtyHistoryFullWindow(windowBounds);
                    }
                    // RC2：新管线 promote 不再 seed ring（判定已不看 fold 后面积，ring
                    // 也不再被整体污染）；present 成功后 CommitDirtyHistory 提交单槽全窗
                    // 条目，在 DirtyHistoryCount 帧内让每个备用 FLIP buffer 各收到一次
                    // 全量重涂后自然老化。
                    frameRenderTarget.SetFullInvalidation();
                    if (!TryBeginOwnedNativeDrawSession()) { return; }
                    var promotedFrameStartTick = Environment.TickCount64;
                    try
                    {
                        _debugHud.OnPromoted();
                        ClearBackground(frameRenderTarget);
                        _drawingContext.Offset = Point.Zero;
                        RenderTreeOrCapture(_drawingContext);
                        if (AbortRenderFrameIfLifecycleChanged(frameLifecycleGeneration, frameRenderTarget)) return;
                        _debugHud.MarkRender();
                        DevToolsOverlay?.DrawOverlay(_drawingContext);
                        if (AbortRenderFrameIfLifecycleChanged(frameLifecycleGeneration, frameRenderTarget)) return;
                        _debugHud.UpdateOverlay(_debugHudOverlay);
                        OnRender(frameRenderTarget);
                        if (AbortRenderFrameIfLifecycleChanged(frameLifecycleGeneration, frameRenderTarget)) return;
                        if (!CompleteOwnedNativeDrawSession()) { return; }
                        MarkFullFramePainted(promotedFrameStartTick);
                        if (requiresBackBufferConvergence && !LegacyPromoteBehavior)
                        {
                            // painted(=全窗) ⊇ changed：以上界入 ring，不依赖"全树重放
                            // 逐像素确定"的假设（backdrop/LiquidGlass 采样实况屏幕）。
                            CommitDirtyHistory(new[] { windowBounds });
                        }
                        if (frameDirtySwapped) { DiscardFrameDirty(frameFullSeq); frameDirtySwapped = false; }
                        // Promoted full present refreshes only the current buffer; arm the
                        // follow-up flush (isFlushFrame is always false — flush never promotes).
                        HandlePresentedFrameFlush(isFlushFrame, scrollDragFrame);
                    }
                    catch (RenderPipelineException ex)
                    {
                        EndOwnedNativeDrawSessionBestEffort();
                        if (HandleRecoverableRenderPipelineFailure(ex, "RenderFrame"))
                        {
                            return;
                        }

                        throw;
                    }
                    catch
                    {
                        EndOwnedNativeDrawSessionBestEffort();
                        throw;
                    }
                }
                else
                {
                    // Submit every rect to the native RT — D3D12 uses them for
                    // Present1 DirtyRects (DWM copies the rest from the previous
                    // buffer), and the bounding box is still used as the D2D
                    // scissor clip because D2D clip stack takes a single rect.
                    foreach (var r in aggregator.EnumerateRects())
                    {
                        frameRenderTarget.AddDirtyRect(
                            (float)r.X, (float)r.Y,
                            (float)r.Width, (float)r.Height);
                    }

                    var clipRegion = Rect.Intersect(aggregator.GetBoundingBox(), windowBounds);
                    if (clipRegion.IsEmpty)
                    {
                        // RC4-a：同空 aggregator 分支——选择性保留（flush 帧未 swap，此处为 no-op）。
                        if (frameDirtySwapped) { RetainOrDropFrameDirty(); frameDirtySwapped = false; }
                        // Don't strand an armed follow-up flush on a degenerate clip — keep the
                        // FLIP convergence chain alive so the alternate buffer still converges.
                        RescheduleFlushIfArmed();
                        return;
                    }

                    if (!TryBeginOwnedNativeDrawSession()) { return; }
                    try
                    {
                        _debugHud.OnPartial();
                        _drawingContext.Offset = Point.Zero;
                        _drawingContext.PushDirtyRegionClip(clipRegion);

                        ClearBackgroundInDirtyRegion(frameRenderTarget, _drawingContext, clipRegion);
                        RenderTreeOrCapture(_drawingContext);
                        if (AbortRenderFrameIfLifecycleChanged(frameLifecycleGeneration, frameRenderTarget))
                        {
                            try { _drawingContext.PopDirtyRegionClip(); } catch { }
                            return;
                        }
                        _debugHud.MarkRender();

                        _drawingContext.PopDirtyRegionClip();
                        DevToolsOverlay?.DrawOverlay(_drawingContext);
                        if (AbortRenderFrameIfLifecycleChanged(frameLifecycleGeneration, frameRenderTarget)) return;
                        _debugHud.UpdateOverlay(_debugHudOverlay);
                        OnRender(frameRenderTarget);
                        if (AbortRenderFrameIfLifecycleChanged(frameLifecycleGeneration, frameRenderTarget)) return;
                        // EndDraw/present 失败不再丢脏（旧代码 BeginDraw 后即清，EndDraw
                        // 失败只能靠 recovery 的整窗兜底）——return 交 finally 归还。
                        if (!CompleteOwnedNativeDrawSession()) { return; }
                        if (requiresBackBufferConvergence && !isFlushFrame && !LegacyPromoteBehavior)
                        {
                            // RC2：ring 语义 = "最近 DirtyHistoryCount 个已成功 present 帧
                            // 的变更集上界"。提交移到 present 成功之后，BeginDraw/EndDraw
                            // 失败不再推进 ring——修掉连续两次 BeginDraw 失败驱逐仍被
                            // FLIP 收敛需要的 raw(K-1) 的现存漏洞。flush 帧只读 ring。
                            CommitDirtyHistory(rawSnapshot!);
                        }
                        if (frameDirtySwapped) { DiscardFrameDirty(frameFullSeq); frameDirtySwapped = false; }
                        // Real partial present painted only the current FLIP buffer → arm
                        // the follow-up flush. On a flush frame this instead drains one and
                        // chains the next (never re-arms → terminates).
                        HandlePresentedFrameFlush(isFlushFrame, scrollDragFrame);
                    }
                    catch (RenderPipelineException ex)
                    {
                        EndOwnedNativeDrawSessionBestEffort();
                        if (HandleRecoverableRenderPipelineFailure(ex, "RenderFrame"))
                        {
                            return;
                        }

                        throw;
                    }
                    catch
                    {
                        EndOwnedNativeDrawSessionBestEffort();
                        throw;
                    }
                }
            }

            _drawingContext?.TrimCacheIfNeeded();

        }
        catch (RenderPipelineException ex)
        {
            // The frame may have consumed a present credit at BeginDraw without
            // reaching a successful Present — return it or the event-driven
            // scheduler deadlocks on a DWM retire that never comes. Over-return
            // is harmless (recovery's StartExternalPresentPacingIfSupported
            // resets to one credit anyway; a spurious extra degrades to a brief
            // DXGI queue wait inside Present).
            ReturnSwapCreditAfterFailedPresent();
            if (HandleRecoverableRenderPipelineFailure(ex, "RenderFrame"))
            {
                return;
            }

            LogRenderFailure(ex, "RenderFrame");
            throw;
        }
        catch (Exception ex)
        {
            // Same credit-conservation rule as the pipeline-exception path above:
            // a mid-frame failure after BeginDraw must not strand the credit.
            ReturnSwapCreditAfterFailedPresent();
            // Restore full invalidation so dirty elements aren't permanently lost.
            // Without this, the stale error frame stays on screen because the dirty
            // tracking was already cleared before rendering began.
            // （捕获集本身由下方 finally 归还——这里只需保证下一帧走 full。）
            lock (_dirtyLock)
            {
                MarkFullInvalidationLocked();
            }
            ScheduleRenderAfterRecovery();
            LogRenderFailure(ex, "RenderFrame");
            throw;
        }
        finally
        {
            EndOwnedNativeDrawSessionBestEffort();

            // RC4-a 单一出口兜底：任何未走到"present 成功 → Discard"或"空 aggregator
            // → RetainOrDrop"的退出（BeginDraw credit/fence 失败、EndDraw/present 失败、
            // 可恢复异常、rethrow）都在这里把帧捕获的脏状态并回活动集——失效不可能
            // 因失败而丢失，帧间"捕获容器恒空"不变量恒成立。
            if (frameDirtySwapped) MergeBackFrameDirty();
            lock (_renderLifecycleGate)
            {
                ClearRenderFlag(RenderFlag_Rendering);
            }
            CompletePendingManagedTeardown();

            // A pending resize must survive every intentional early return
            // (target replacement, empty frame, render-thread publish). Hand its
            // reentrant WM_SIZE request to the frame clock after releasing
            // RenderFlag_Rendering. Also hand off damage that arrived while
            // deferring a convergence-only frame. GPU-busy retries keep their
            // existing back-off timer.
            if ((_hasPendingResize || deferredConvergenceFlush) && HasRenderFlag(RenderRequestsDuringFrame))
            {
                ClearRenderFlag(RenderRequestsDuringFrame);
                InvalidateWindow();
            }
        }

        // Normal fall-through: preserve the general render-request hand-off for
        // layout, animation and input invalidations that arrived during the frame.
        if (HasRenderFlag(RenderRequestsDuringFrame))
        {
            ClearRenderFlag(RenderRequestsDuringFrame);
            InvalidateWindow();
        }
    }

    /// <summary>
    /// Builds a <see cref="DirtyRegionAggregator"/> containing every dirty region for
    /// this frame. Combines per-element pre-layout and post-layout bounds (so
    /// elements that moved during UpdateLayout repaint both old and new positions),
    /// the element's last actually-presented bounds (RC4-c erasure channel),
    /// precise sub-rects from <see cref="AddDirtyElement(UIElement, Rect)"/>,
    /// and free-floating rects from <see cref="AddDirtyRect"/>. Clamped to the
    /// window client area.
    /// 读的是 RC4-a 的帧捕获集——自 SwapDirtyForFrame 起到帧收尾为止由 UI 线程
    /// 独占，无需持 <see cref="_dirtyLock"/>。
    /// </summary>
    private DirtyRegionAggregator ComputeDirtyRegions(
        Dictionary<UIElement, DirtyElementEntry> elements, List<Rect> freeRects)
    {
        var agg = _frameDirtyRegions ??= new DirtyRegionAggregator();
        agg.Clear();
        var windowBounds = new Rect(0, 0, ActualWidth, ActualHeight);

        foreach (var (element, entry) in elements)
        {
            if (entry.PreciseLocalRects is { Count: > 0 } preciseLocal)
            {
                // Map each local sub-rect into screen space through the element's FULL
                // local→screen matrix (ancestor + own RenderTransform), NOT a plain translate
                // by the screen origin: under scale/rotate the origin is the AABB corner, so a
                // translate would mis-place and un-scale the rect → under-coverage smear. With
                // no transform on the chain MapLocalRectToScreen is a pure translation, so this
                // is byte-identical to the old path in the common case. The pre-layout bounds
                // are still submitted below so vacated pixels get repainted.
                foreach (var local in preciseLocal)
                {
                    var bounds = element.ClipVirtualizedRowDamage(element.MapLocalRectToScreen(local), this);
                    var screenRect = Rect.Intersect(bounds, windowBounds);
                    if (!screenRect.IsEmpty) agg.Add(screenRect);
                }
                // A blinking caret does not vacate the rest of a stationary text host.
                // Keep the last full bounds for the next move or layout change.
                if (PlatformFactory.IsAndroid && element is TextBoxContentHost host &&
                    host.CanLimitCaretDamage(entry.PreLayoutBounds, entry.PrevPaintedBounds))
                {
                    continue;
                }

                // 内容级失效不动 bounds——LastDirtyBounds 缓存保持上次全框（恒为
                // 超集，过擦除无害），不在 precise 分支更新。
            }
            else
            {
                // Post-layout bounds: where the element IS now — transform- AND effect-aware
                // (RC4-c) so the dirty region follows an animating RenderTransform and covers
                // DropShadow/OuterGlow ink outside RenderSize instead of the static layout box.
                var newBounds = element.ClipVirtualizedRowDamage(element.GetDirtyRenderBounds(), this);
                var postLayoutBounds = Rect.Intersect(newBounds, windowBounds);
                if (!postLayoutBounds.IsEmpty) agg.Add(postLayoutBounds);
                // RC4-c：保存本次绘制位置及其视口约束。present
                // 失败时 merge-back 保留条目侧 PrevPaintedBounds 快照，重试帧仍会提交
                // 旧位置——链条闭合，缓存的一帧偏差自愈。
                element.RecordPaintedBounds(newBounds);
            }

            // Pre-layout bounds: where the element WAS before UpdateLayout.
            // Include it for precise requests too when pixels may have moved.
            if (!entry.PreLayoutBounds.IsEmpty)
            {
                var clipped = Rect.Intersect(entry.PreLayoutBounds, windowBounds);
                if (!clipped.IsEmpty) agg.Add(clipped);
            }

            // RC4-c：上次真实 present 覆盖过的位置。关闭"先改 RenderTransform/
            // RenderOffset 再失效 + 长空闲后不连续跳变 + 新 AABB 不含旧 AABB"的
            // 残影缺口（连续动画的上一帧位置本由 dirty-history fold 覆盖，此通道
            // 只兜不连续跳变）。
            if (!entry.PrevPaintedBounds.IsEmpty)
            {
                var clipped = Rect.Intersect(entry.PrevPaintedBounds, windowBounds);
                if (!clipped.IsEmpty) agg.Add(clipped);
            }
        }

        foreach (var free in freeRects)
        {
            var clipped = Rect.Intersect(free, windowBounds);
            if (!clipped.IsEmpty) agg.Add(clipped);
        }

        return agg;
    }

    /// <summary>
    /// Seeds every dirty-history slot with the full window rect, then resets
    /// the write index. RC2 之后只保留给结构性全量帧（首帧/resize/theme/设备恢复/
    /// 显式 RequestFullInvalidation/强制全重放）——这类帧之后其余 back buffer 内容
    /// 不可信，必须让接下来 N-1 个 FLIP_SEQUENTIAL buffer 全量重涂。promote 帧不再
    /// 调用（改为 present 成功后 CommitDirtyHistory 单槽全窗条目）。
    /// </summary>
    private void SeedDirtyHistoryFullWindow(Rect windowBounds)
    {
        var seed = new[] { windowBounds };
        for (int h = 0; h < DirtyHistoryCount; h++) _dirtyHistory[h] = seed;
        _dirtyHistoryIndex = 0;
    }

    /// <summary>
    /// RC2：向 dirty-history ring 提交一帧"已成功 present 的变更集上界"并推进写
    /// 指针。只在 present 成功之后调用（partial 帧提交 fold 前的 raw 快照；promote
    /// 帧提交单槽全窗条目），失败帧绝不推进——ring 语义由"最近种下的东西"修正为
    /// "最近 DirtyHistoryCount 个已成功 present 帧各自的变更集上界"。UI 线程独占。
    /// </summary>
    private void CommitDirtyHistory(Rect[] snapshot)
    {
        _dirtyHistory[_dirtyHistoryIndex] = snapshot;
        _dirtyHistoryIndex = (_dirtyHistoryIndex + 1) % DirtyHistoryCount;
    }

    /// <summary>
    /// RC4-a：把活动脏容器与帧捕获容器引用互换（O(1)，无拷贝）。必须在
    /// <see cref="_dirtyLock"/> 内调用；调用前捕获容器必须为空（帧间不变量，
    /// 由 Discard/RetainOrDrop/MergeBack 三个收尾路径共同维护）。
    /// </summary>
    private void SwapDirtyForFrame()
    {
        System.Diagnostics.Debug.Assert(
            _frameDirtyElements.Count == 0 && _frameDirtyFreeRects.Count == 0,
            "Frame-captured dirty state leaked from a previous frame — a RenderFrame exit path missed its resolve step.");
        (_dirtyElements, _frameDirtyElements) = (_frameDirtyElements, _dirtyElements);
        (_dirtyFreeRects, _frameDirtyFreeRects) = (_frameDirtyFreeRects, _dirtyFreeRects);
    }

    /// <summary>
    /// RC4-c：结构性 full present 不经过 ComputeDirtyRegions（那里是 LastDirtyBounds
    /// 的唯一常规写点），但捕获集里的元素同样被这次全帧 present 画上了屏。不回写会让
    /// "上次真实上屏位置"停留在陈旧值——首帧（必 full、全树入捕获集）后恒为 Empty，
    /// 此后对从未再动过的元素做一次性 RenderTransform/RenderOffset 跳变时，旧位置矩形
    /// 没有任何通道提交（ring 中的全窗条目两个 partial 后即老化），残影永不自愈。
    /// 与 ComputeDirtyRegions 的写点语义一致：precise 条目刻意不写（缓存保持上次全框
    /// 超集）；promote 路径已经跑过 ComputeDirtyRegions，无需调用本方法。
    /// </summary>
    private void UpdateLastDirtyBoundsAfterFullPresent()
    {
        foreach (var (element, entry) in _frameDirtyElements)
        {
            if (entry.PreciseLocalRects == null)
                element.RecordPaintedBounds(element.ClipVirtualizedRowDamage(element.GetDirtyRenderBounds(), this));
        }
    }

    /// <summary>
    /// RC4-a：present 成功后的事务提交——清空捕获容器（保容量，稳态零分配），并在
    /// 帧中没有新的 full-invalidation 请求（序列号未变）时才清 _fullInvalidation。
    /// </summary>
    private void DiscardFrameDirty(long capturedFullSeq)
    {
        lock (_dirtyLock)
        {
            _frameDirtyElements.Clear();
            _frameDirtyFreeRects.Clear();
            if (_fullInvalidationSeq == capturedFullSeq)
                _fullInvalidation = false;
        }
    }

    private void ValidateSoftwareResizePaint(RenderTarget target, long capturedFullSeq)
    {
        // Software presents through GetDC/StretchDIBits, outside WM_PAINT. A
        // frame-clock resize can therefore paint the entire client while its
        // native update region is still pending. Leaving that region invalid
        // schedules a second full frame when WM_PAINT finally reaches the pump.
        // Only acknowledge a successful, current, full Software resize frame;
        // a new invalidation/size or a failed present must retain its own work.
        if (!_isSizing || !OperatingSystem.IsWindows() || Handle == nint.Zero ||
            _isClosing || _managedTeardownStarted || _hasPendingResize ||
            !target.IsValid || target.Backend != RenderBackend.Software ||
            !ReferenceEquals(RenderTarget, target))
        {
            return;
        }

        if (!GetClientRect(Handle, out RECT client) ||
            client.right - client.left != target.Width ||
            client.bottom - client.top != target.Height)
        {
            return;
        }

        lock (_dirtyLock)
        {
            if (capturedFullSeq == _fullInvalidationSeq && !_fullInvalidation &&
                _dirtyElements.Count == 0 && _dirtyFreeRects.Count == 0)
            {
                _ = ValidatePaintedClient(Handle, nint.Zero);
            }
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "ValidateRect")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ValidatePaintedClient(nint window, nint rect);

    /// <summary>
    /// RC4-a：未成功 present 的事务回滚——把捕获集并回活动集，与帧中新到的注册合并
    /// 后等下一次尝试。_fullInvalidation 不动（swap 不曾清它；失败路径若需要整窗兜底
    /// 由各自的 MarkFullInvalidationLocked 处理）。
    /// </summary>
    private void MergeBackFrameDirty()
    {
        lock (_dirtyLock)
        {
            if (_frameDirtyElements.Count > 0)
            {
                foreach (var (element, captured) in _frameDirtyElements)
                    MergeFrameEntryIntoActiveLocked(element, captured);
                _frameDirtyElements.Clear();
            }
            if (_frameDirtyFreeRects.Count > 0)
            {
                _dirtyFreeRects.AddRange(_frameDirtyFreeRects);
                _frameDirtyFreeRects.Clear();
            }
        }
    }

    /// <summary>
    /// 把一个帧捕获条目并回活动集。键冲突（帧中同一元素又注册了一次）时：
    /// PreLayoutBounds/PrevPaintedBounds 保留捕获侧——它更旧，是上次真实绘制的位置，
    /// 丢了会留残影；PreciseLocalRects 任一侧为 null（全元素脏）则 null，否则合并；
    /// RetryCount 取 max。必须在 <see cref="_dirtyLock"/> 内调用。
    /// </summary>
    private void MergeFrameEntryIntoActiveLocked(UIElement element, in DirtyElementEntry captured)
    {
        ref var live = ref CollectionsMarshal.GetValueRefOrAddDefault(_dirtyElements, element, out bool exists);
        if (!exists)
        {
            live = captured;
            return;
        }

        live.PreLayoutBounds = captured.PreLayoutBounds;
        live.PrevPaintedBounds = captured.PrevPaintedBounds;
        if (live.PreciseLocalRects == null || captured.PreciseLocalRects == null)
            live.PreciseLocalRects = null;
        else
            live.PreciseLocalRects.AddRange(captured.PreciseLocalRects);
        if (captured.RetryCount > live.RetryCount)
            live.RetryCount = captured.RetryCount;
    }

    // RC4-a：空 bounds 保留重试的上限。保留只发生在 layout-invalid（LayoutManager
    // 队列必含其祖先链，下帧 UpdateLayout 有实质推进），RetryCount 单调递增、
    // 超限即弃——不可能死循环。
    private const int DirtyRetryLimit = 3;

    /// <summary>
    /// RC4-a：替代旧"aggregator 为空即整锅清脏"的三个吞失效点。谓词 = 元素 layout
    /// 仍无效 且 仍挂在本窗口 且 重试次数未超限 → 并回活动集并调度一次延迟渲染
    /// （幂等，RenderFlag_Scheduled 门）；其余条目（layout 有效但真越界/零尺寸/
    /// collapsed、已脱树、超限）直接丢弃——脱屏动画元素每帧注册-丢弃与旧行为一致，
    /// 不产生自发帧（perf 评审指名排除）。free rects 无 layout 状态可等，照旧丢弃。
    /// </summary>
    private void RetainOrDropFrameDirty()
    {
        bool retainedAny = false;
        lock (_dirtyLock)
        {
            if (_frameDirtyElements.Count > 0)
            {
                foreach (var element in _frameDirtyElements.Keys)
                {
                    ref var entry = ref CollectionsMarshal.GetValueRefOrNullRef(_frameDirtyElements, element);
                    bool keep = (!element.IsMeasureValid || !element.IsArrangeValid)
                        && ReferenceEquals(element.GetWindowHostOrNull(), this)
                        && ++entry.RetryCount <= DirtyRetryLimit;
                    if (keep)
                    {
                        MergeFrameEntryIntoActiveLocked(element, entry);
                        retainedAny = true;
                    }
                    else if (DebugRender && entry.RetryCount > DirtyRetryLimit)
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"[RenderFrame] dirty element dropped after {DirtyRetryLimit} empty-bounds retries: {element.GetType().Name}");
                    }
                }
                _frameDirtyElements.Clear();
            }
            _frameDirtyFreeRects.Clear();
        }
        if (retainedAny) ScheduleDeferredRender(1);
    }

    // ── 测试访问器（DirtyPromotePipelineTests / DirtyRetentionTests /
    //    ArrangeDirtyRegistrationTests 的 headless 断言钩子）──
    internal Rect[]?[] DirtyHistoryForTests => _dirtyHistory;
    internal int DirtyHistoryIndexForTests => _dirtyHistoryIndex;
    internal (int full, int partial, int promoted, int skipped) RenderPathCountersForTests => _debugHud.CurrentCounters;
    internal Rect[] DirtyFreeRectsForTests
    {
        get { lock (_dirtyLock) { return _dirtyFreeRects.ToArray(); } }
    }

    /// <summary>
    /// Builds the dirty region for a FLIP_SEQUENTIAL "flush" frame: the union of
    /// every snapshot still in the dirty-history ring, inflated and clamped to the
    /// window. This is the set of regions recently presented to the current back
    /// buffer that the alternate buffer(s) have not yet received. Read-only over the
    /// ring — a flush must NOT advance or overwrite history. Returns <c>null</c> when
    /// the ring holds nothing to propagate.
    /// </summary>
    private DirtyRegionAggregator? BuildFlushAggregator(Rect windowBounds)
    {
        var agg = _frameDirtyRegions ??= new DirtyRegionAggregator();
        agg.Clear();
        for (int h = 0; h < DirtyHistoryCount; h++)
        {
            var history = _dirtyHistory[h];
            if (history == null) continue;
            foreach (var r in history)
            {
                var clipped = Rect.Intersect(r, windowBounds);
                if (clipped.IsEmpty) continue;
                agg.Add(clipped);
            }
        }
        if (agg.IsEmpty) return null;
        // Same DPI-aware margin as the normal partial path so the flush covers the
        // same anti-aliased fringe the original present did.
        double margin = Math.Max(2.0, 2.0 * Math.Max(1.0, _dpiScale));
        agg.Inflate(margin, windowBounds);
        return agg;
    }

    /// <summary>
    /// Follow-up-flush bookkeeping, called after a SUCCESSFUL present. On a REAL
    /// frame (<paramref name="isFlushFrame"/> = false) it arms (swapBufferCount - 1)
    /// flush frames so every other FLIP_SEQUENTIAL back buffer receives the
    /// just-presented content before the idle-skip halts rendering. On a FLUSH frame
    /// it consumes one and schedules the next if buffers remain. A flush frame NEVER
    /// re-arms, so the counter strictly decreases to 0 — no render loop. UI-thread
    /// only (called from RenderFrame).
    /// </summary>
    internal static bool RequiresBackBufferConvergence(
        RenderBackend backend,
        bool supportsPartialPresentation)
        => supportsPartialPresentation && backend == RenderBackend.D3D12;

    internal static int ComputeBackBufferConvergenceDelayMs(int frameIntervalMs, bool isSizing, bool scrollFrame = false)
    {
        if (isSizing)
        {
            return 1;
        }

        // Wheel and pointer updates can arrive at a lower rate than a high
        // refresh display. Leave time for the next update before spending a
        // present on unchanged scroll content.
        return Math.Clamp(frameIntervalMs * (scrollFrame ? 3 : 2), scrollFrame ? 32 : 8, 50);
    }

    internal void NoteScrollOffsetChanged()
    {
        // A physical scroll can register viewport damage without invalidating
        // the window. Request the frame even if the scrollbar has no work.
        if (!HasRenderFlag(RenderFlag_Rendering | RenderFlag_Scheduled | RenderFlag_DirtyBetween))
            InvalidateWindow();

        if (RenderTarget is { } target && RequiresBackBufferConvergence(target.Backend, target.SupportsPartialPresentation))
        {
            _lastScrollOffsetChange = Stopwatch.GetTimestamp();
            TryScheduleScrollFrame();
        }
    }

    private void HandlePresentedFrameFlush(bool isFlushFrame, bool scrollDragFrame)
    {
        var renderTarget = RenderTarget;
        if (renderTarget == null ||
            !RequiresBackBufferConvergence(renderTarget.Backend, renderTarget.SupportsPartialPresentation))
        {
            _partialPresentsToFlush = 0;
            return;
        }

        if (isFlushFrame)
        {
            if (_partialPresentsToFlush > 0) _partialPresentsToFlush--;
            if (_partialPresentsToFlush > 0)
            {
                ScheduleDeferredRender(1);
            }
            else
            {
                // Every back buffer has now received the union represented by the
                // history ring. Keeping those snapshots would be both redundant and
                // expensive: the next isolated hover/caret update would fold stale
                // regions (including a startup full-window seed) back into its clip,
                // turning a tiny interaction into a near-full-window replay.
                //
                // Continuous activity never reaches this branch: a real frame
                // re-arms the flush chain and keeps the ring until all buffers
                // eventually converge.
                ClearConvergedDirtyHistory();
            }
            return;
        }
        // Cover every OTHER back buffer. With kDefaultSwapBufferCount=2 this is a
        // single follow-up flush; a JALIUM_SWAPCHAIN_BUFFERS=3 override yields 2.
        // INVARIANT: the dirty-history ring must be deep enough to rebuild the
        // regions for every alternate buffer, i.e. DirtyHistoryCount >= swapBufferCount-1.
        // Native clamps swapBufferCount to [2, FrameCount=3] (d3d12_render_target.h),
        // so DirtyHistoryCount(=2) covers the deepest reachable config. Assert it so
        // raising the native buffer cap without growing the ring fails loudly in Debug
        // instead of silently re-introducing the stale-buffer bug on the deepest buffer.
        int swapBufferCount = Math.Max(DefaultSwapBufferCount, Volatile.Read(ref _lastSwapBufferCount));
        System.Diagnostics.Debug.Assert(
            DirtyHistoryCount >= swapBufferCount - 1,
            $"Dirty-history ring too shallow (DirtyHistoryCount={DirtyHistoryCount}) for " +
            $"swapBufferCount={swapBufferCount}: the deepest FLIP buffer would stay stale.");
        // Arm one flush per OTHER back buffer, but NEVER more than the dirty-history ring can
        // rebuild (BuildFlushAggregator unions exactly DirtyHistoryCount frames). In the
        // reachable config (native clamps N to [2, FrameCount=3]) N-1 ∈ {1,2} == DirtyHistoryCount,
        // so this clamp is a no-op today; it future-proofs a native FrameCount bump (the assert
        // above only fires in Debug) against re-introducing the stale-deepest-buffer bug in Release.
        _partialPresentsToFlush = Math.Clamp(swapBufferCount - 1, 1, DirtyHistoryCount);
        long now = Stopwatch.GetTimestamp();
        int frameIntervalMs = CompositionTarget.FrameIntervalMs;
        int scrollDelayMs = ComputeBackBufferConvergenceDelayMs(frameIntervalMs, _isSizing, scrollFrame: true);
        bool scrollFrame = scrollDragFrame || (_lastScrollOffsetChange != 0 &&
            Stopwatch.GetElapsedTime(_lastScrollOffsetChange, now).TotalMilliseconds <= scrollDelayMs);
        int delayMs = scrollFrame ? scrollDelayMs : ComputeBackBufferConvergenceDelayMs(frameIntervalMs, _isSizing);
        _backBufferConvergenceDeadline = _isSizing ? 0 : now +
            (Stopwatch.Frequency * delayMs + 999) / 1000;
        ScheduleDeferredRender(delayMs);
    }

    /// <summary>
    /// Drops dirty snapshots after the final follow-up present has made every
    /// FLIP_SEQUENTIAL back buffer identical.
    /// </summary>
    private void ClearConvergedDirtyHistory()
    {
        Array.Clear(_dirtyHistory);
        _dirtyHistoryIndex = 0;
    }

    /// <summary>
    /// Called from a RenderFrame early-return that did NOT present (empty aggregator / empty
    /// clip). If a FLIP_SEQUENTIAL follow-up flush is still armed, the alternate back buffer
    /// has not converged — post a deferred render so the armed counter is drained on a later
    /// frame. Without this, an armed flush whose drain frame hits an empty-region guard is
    /// stranded (nothing else schedules a frame in the default swap-pacing-off inline path) and
    /// the alternate buffer keeps stale pixels. Idempotent via the RenderFlag_Scheduled gate in
    /// ScheduleDeferredRender; a flush frame never re-arms, so the chain strictly terminates.
    /// UI-thread only.
    /// </summary>
    private void RescheduleFlushIfArmed()
    {
        if (_partialPresentsToFlush > 0)
            ScheduleDeferredRender(1);
    }

    /// <summary>
    /// Clears the render target with the window background color.
    /// When a D2D clip is active (retained mode), only the clipped area is cleared.
    /// </summary>
    /// <summary>
    /// Paints the HWND's own redirection surface with the opaque window background.
    /// The composited backends draw exclusively into the DirectComposition layer, so
    /// this surface is otherwise never written and keeps its undefined allocation
    /// content. Any area the composition layer leaves at alpha 0 blends straight
    /// through to it, which is what turns a not-yet-rendered strip into a white block.
    /// Skipped for windows that genuinely want a transparent background — there the
    /// alpha-0 area is the intended result.
    /// </summary>
    private void EraseBackgroundToWindowColor(nint hdc)
    {
        if (hdc == nint.Zero || Handle == nint.Zero || !PlatformFactory.IsWindows)
            return;
        if (AllowsTransparency || SystemBackdrop != WindowBackdropType.None)
            return;
        // Match ClearBackground: an unspecified/non-solid opaque background
        // starts black. Leaving this bitmap unwritten retains the system caption
        // that was painted before our HWND was registered for custom NC layout.
        uint backgroundColor = 0;
        if (Background is SolidColorBrush solid)
        {
            if (solid.Color.A != 255) return;
            var color = solid.Color;
            backgroundColor = (uint)(color.R | (color.G << 8) | (color.B << 16));
        }
        if (!GetClientRect(Handle, out RECT clientRect))
            return;
        if (clientRect.right <= clientRect.left || clientRect.bottom <= clientRect.top)
            return;

        nint brush = CreateSolidBrush(backgroundColor);
        if (brush == nint.Zero)
            return;
        try
        {
            _ = FillRect(hdc, ref clientRect, brush);
        }
        finally
        {
            _ = DeleteObject(brush);
        }
    }

    private void ClearBackground(RenderTarget renderTarget)
    {
        if (Background is SolidColorBrush solid)
        {
            var color = solid.Color;
            var alpha = color.A / 255f;
            // Metal premultiplies the straight RGBA values supplied to Clear.
            var rgbScale = renderTarget.Backend == RenderBackend.Metal ? 1f : alpha;
            renderTarget.Clear(color.R / 255f * rgbScale, color.G / 255f * rgbScale,
                color.B / 255f * rgbScale, alpha);
        }
        else
        {
            float alpha = SystemBackdrop != WindowBackdropType.None || AllowsTransparency ? 0f : 1f;
            renderTarget.Clear(0f, 0f, 0f, alpha);
        }
    }

    /// <summary>
    /// Resolves the context that owns resources created for a render target.
    /// Production targets retain their creating context; the global-current
    /// fallback exists only for legacy/synthetic targets that predate explicit
    /// owner pinning.
    /// </summary>
    private RenderContext ResolveRenderTargetContext(RenderTarget renderTarget)
    {
        return renderTarget.OwnerContext ??
            RenderContext.GetOrCreateCurrent(RenderBackend.Auto);
    }

    private void ClearBackgroundInDirtyRegion(RenderTarget renderTarget, RenderTargetDrawingContext drawingContext, Rect rect)
    {
        // Metal clears only the registered damage on a partial frame. Its
        // replace pass can retire old color samples before replaying the scene.
        if (renderTarget.Backend == RenderBackend.Metal)
        {
            ClearBackground(renderTarget);
            return;
        }

        // Clear can ignore the current clip. Fill only the damage bounds so pixels
        // outside it, including transparent native child surfaces, survive.
        if (Background is SolidColorBrush solid)
        {
            var color = solid.Color;
            if (color.A == 255)
            {
                // Antialiasing the clear itself blends the old edge back into a
                // fractional damage boundary. Cover that edge completely. The active
                // clip and integer software damage bounds still limit actual writes.
                if (PlatformFactory.IsAndroid && renderTarget.Backend == RenderBackend.Software)
                    rect.Inflate(1, 1);

                drawingContext.FillOpaqueBackground(rect, color);
                return;
            }

            // Replace the old alpha before drawing a translucent background.
            renderTarget.PunchTransparentRect((float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height);
            if (color.A == 0) return;

            var alpha = color.A / 255f;
            var rgbScale = renderTarget.Backend == RenderBackend.Metal ? 1f : alpha;
            var context = ResolveRenderTargetContext(renderTarget);
            using var brush = context.CreateSolidBrush(color.R / 255f * rgbScale,
                color.G / 255f * rgbScale, color.B / 255f * rgbScale, alpha);
            renderTarget.FillRectangle((float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height, brush);
        }
        else if (SystemBackdrop != WindowBackdropType.None || AllowsTransparency)
        {
            renderTarget.PunchTransparentRect((float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height);
        }
        else
        {
            drawingContext.FillOpaqueBackground(rect, Colors.Black);
        }
    }

    private sealed class PointerManipulationSession
    {
        public PointerManipulationSession(UIElement target, Point origin, int timestamp)
        {
            Target = target;
            Origin = origin;
            LastPoint = origin;
            LastTimestamp = timestamp;
            CumulativeTranslation = Vector.Zero;
            LastVelocity = Vector.Zero;
        }

        public UIElement Target { get; }
        public Point Origin { get; }
        public Point LastPoint { get; set; }
        public int LastTimestamp { get; set; }
        public Vector CumulativeTranslation { get; set; }
        public Vector LastVelocity { get; set; }
    }

    private void LogRenderFailure(Exception exception, string fallbackStage)
    {
        _ = exception;
        _ = fallbackStage;
    }

    /// <summary>
    /// Updates the layout of all elements in this window.
    /// Uses LayoutManager for queue-based processing: only dirty elements are re-measured/re-arranged.
    /// </summary>
    private new void UpdateLayout()
    {
        UpdatePlatformSizeToContent();
        Size availableSize = new(Width, Height);

        if (_isFirstLayout)
        {
            _isFirstLayout = false;
            // First-layout fast path bypasses the LayoutManager queue and times
            // measure / arrange directly so DevTools sees the same breakdown
            // shape on the first frame as on every subsequent one.
            long fStart = System.Diagnostics.Stopwatch.GetTimestamp();
            long fMeasureStart = fStart;
            using (StartupDiagnostics.Begin("Window.FirstLayout.Measure", blocksUiThread: true))
            {
                Measure(availableSize);
            }
            long fMeasureEnd = System.Diagnostics.Stopwatch.GetTimestamp();
            using (StartupDiagnostics.Begin("Window.FirstLayout.Arrange", blocksUiThread: true))
            {
                Arrange(new Rect(0, 0, availableSize.Width, availableSize.Height));
            }
            long fEnd = System.Diagnostics.Stopwatch.GetTimestamp();
            PublishLayoutPassStatsFromTicks(
                totalTicks:   fEnd - fStart,
                measureTicks: fMeasureEnd - fMeasureStart,
                arrangeTicks: fEnd - fMeasureEnd,
                measureCount: 1, arrangeCount: 1, iterations: 1);
            UpdateCustomTitleBarFrameMargins();
            return;
        }

        var result = _layoutManager.UpdateLayout(this, availableSize);
        PublishLayoutPassStatsFromTicks(
            result.TotalTicks, result.MeasureTicks, result.ArrangeTicks,
            result.MeasureCount, result.ArrangeCount, result.Iterations);
        // A queued layout can arrange just a template subtree, skipping Window.ArrangeOverride.
        UpdateCustomTitleBarFrameMargins();
    }

    internal void QueueScrollDragCommit(WeakReference<ScrollViewer> viewer)
    {
        var requests = _scrollDragCommits ??= new();
        if (requests.Contains(viewer))
            return;

        requests.Enqueue(viewer);
        InvalidateWindow();
        TryScheduleScrollFrame();
    }

    private void TryScheduleScrollFrame()
    {
        // A scroll update can use the dispatcher once a display interval has
        // elapsed. The next frame-clock tick handles updates arriving sooner.
        if (_dispatcher is not { } dispatcher || !CheckAccess() || _isClosing || _isSizing || Handle == nint.Zero ||
            _nativeWindowHidden || WindowState == WindowState.Minimized ||
            _rtActive || RenderTarget is not { IsValid: true } ||
            CompositionTarget.IsRenderingSuspended ||
            HasRenderFlag(RenderFlag_Rendering | RenderFlag_Scheduled) ||
            !HasRenderFlag(RenderFlag_DirtyBetween) ||
            Stopwatch.GetElapsedTime(_lastRenderFrameStart).Ticks < CompositionTarget.FrameIntervalTicks ||
            ShouldWaitForSwapCreditBeforeSchedulingFrame() ||
            !TrySetRenderFlag(RenderFlag_Scheduled))
            return;

        ClearRenderFlag(RenderFlag_DirtyBetween);
        if (dispatcher.BeginInvokeCritical(ProcessRender).Status == DispatcherOperationStatus.Aborted)
        {
            ClearRenderFlag(RenderFlag_Scheduled);
            SetRenderFlag(RenderFlag_DirtyBetween);
        }
    }

    private void ApplyScrollDragCommits(Queue<WeakReference<ScrollViewer>> requests)
    {
        // Leave any input queued by a callback for the following frame.
        for (int count = requests.Count; count > 0; count--)
        {
            if (requests.Dequeue().TryGetTarget(out var viewer))
                viewer.CommitScrollDragBeforeRender(this);
        }
    }

    internal void QueueScrollCacheRefill(WeakReference<VirtualizingStackPanel> panel)
    {
        var requests = _scrollCacheRefills ??= new();
        if (!requests.Contains(panel))
            requests.Enqueue(panel);
    }

    private void ApplyScrollCacheRefills()
    {
        if (_scrollCacheRefills is not { } requests)
            return;

        for (int count = requests.Count; count > 0; count--)
        {
            if (requests.Dequeue().TryGetTarget(out var panel))
                panel.RefillScrollCacheBeforeRender(this);
        }
    }

    private bool RestoreFocusedElementVisibilityAfterLayout()
    {
        if (!_focusVisibilityPending) return false;
        _focusVisibilityPending = false;
        if (_isClosing || _managedTeardownStarted ||
            Keyboard.FocusedElement is not FrameworkElement focused ||
            !focused.IsVisible || !IsDescendantOf(focused, this)) return false;
        focused.BringIntoView();
        return !_isClosing && !_managedTeardownStarted && (!IsMeasureValid || !IsArrangeValid);
    }

    private void UpdateLayoutForRender()
    {
        bool elideDirtyRects;
        lock (_dirtyLock)
        {
            elideDirtyRects = _fullInvalidation;
        }

        _elideUiThreadDirtyRectsDuringFullLayout = elideDirtyRects;
        try
        {
            ApplyScrollCacheRefills();
            UpdateLayout();
            if (RestoreFocusedElementVisibilityAfterLayout()) UpdateLayout();
        }
        finally
        {
            _elideUiThreadDirtyRectsDuringFullLayout = false;
        }
        if (OperatingSystem.IsMacOS()) MacOSInputLayoutUpdated?.Invoke(this, EventArgs.Empty);
    }

    private static void PublishLayoutPassStatsFromTicks(
        long totalTicks, long measureTicks, long arrangeTicks,
        int measureCount, int arrangeCount, int iterations)
    {
        if (!Jalium.UI.Diagnostics.RenderDiagnostics.ApiStatsEnabled) return;
        // Stopwatch ticks → ns: tick_ns = 1e9 / Frequency. Multiplying first
        // keeps a 1 ns floor without overflow at Frequency = 10 MHz (typical
        // Windows QPC) for sub-second deltas.
        long freq = System.Diagnostics.Stopwatch.Frequency;
        long totalNs   = totalTicks   * 1_000_000_000L / freq;
        long measureNs = measureTicks * 1_000_000_000L / freq;
        long arrangeNs = arrangeTicks * 1_000_000_000L / freq;
        Jalium.UI.Diagnostics.RenderDiagnostics.PublishLayoutPassStats(
            new Jalium.UI.Diagnostics.RenderDiagnostics.LayoutPassFrameStats
            {
                Timestamp     = DateTime.Now,
                TotalNs       = totalNs,
                MeasureNs     = measureNs,
                ArrangeNs     = arrangeNs,
                MeasureCount  = measureCount,
                ArrangeCount  = arrangeCount,
                Iterations    = iterations,
            });
    }

    /// <summary>
    /// Detects the refresh rate of the monitor displaying this window.
    /// </summary>
    /// <returns>The refresh rate in Hz (e.g., 60, 120, 144), or 60 as fallback.</returns>
    private void UpdateRefreshRateForCurrentMonitor(bool force)
    {
        if (Handle == nint.Zero || !_registeredAsRenderable)
            return;

        // Cross-platform window backends own monitor discovery. They do not
        // expose a stable native monitor identity here, so retain their existing
        // event-driven refresh behavior and still benefit from global validation.
        if (_platformWindow != null)
        {
            bool isMacOS = OperatingSystem.IsMacOS();
            if (isMacOS)
            {
                // AppKit sends MonitorsChanged when a window crosses screens.
                // Every visible screen contributes to the shared frame clock.
                if (!force)
                    return;
            }

            int rate = _platformWindow.GetMonitorRefreshRate();
            if (CompositionTarget.UpdateWindowRefreshRate(this, rate))
                _monitorRefreshRate = rate;
            if (isMacOS)
                CompositionTarget.NotifyMacOSFrameTimerDisplayChanged();
            return;
        }

        // An unbacked/headless window can participate in managed lifecycle
        // checks without owning a Win32 monitor on this platform.
        if (!PlatformFactory.IsWindows)
            return;

        var monitor = MonitorFromWindow(Handle, MONITOR_DEFAULTTONEAREST);
        if (monitor == nint.Zero ||
            (!force && monitor == _refreshRateMonitor))
        {
            return;
        }

        // Cache the monitor only after a plausible rate is accepted. If a
        // hybrid-GPU transition reports the 0/1 sentinel, the next WM_MOVE will
        // retry instead of permanently associating the new monitor with bad data.
        int monitorRate = DetectMonitorRefreshRate(monitor);
        if (CompositionTarget.UpdateWindowRefreshRate(this, monitorRate))
        {
            _refreshRateMonitor = monitor;
            _monitorRefreshRate = monitorRate;
        }
    }

    private int DetectMonitorRefreshRate(nint hMonitor = default)
    {
        if (Handle == nint.Zero) return 60;

        // Cross-platform path
        if (_platformWindow != null)
            return _platformWindow.GetMonitorRefreshRate();

        // Win32 path
        if (hMonitor == nint.Zero)
            hMonitor = MonitorFromWindow(Handle, MONITOR_DEFAULTTONEAREST);
        MONITORINFOEX monitorInfoEx = new() { cbSize = (uint)Marshal.SizeOf<MONITORINFOEX>() };

        if (GetMonitorInfoEx(hMonitor, ref monitorInfoEx))
        {
            DEVMODE devMode = new() { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettings(monitorInfoEx.szDevice, ENUM_CURRENT_SETTINGS, ref devMode))
            {
                return (int)devMode.dmDisplayFrequency;
            }
        }

        return 60;
    }

    /// <summary>
    /// Retires pending input and checks render-target recovery before animations advance.
    /// </summary>
    private void OnFrameStarting()
    {
        _rtPipelineTrace?.Mark(RenderPipelineStage.FrameClock, detail: Volatile.Read(ref _renderState));
        if (_isClosing || Handle == nint.Zero) return;

        ProcessPendingInputDetachesForFrame();
        // Leave/capture callbacks can close the window while retiring a subtree.
        if (_isClosing || Handle == nint.Zero) return;

        // While the window is minimized there is no surface to present to —
        // any dirty work just has to be replayed when the window is restored
        // (RequestFullInvalidation runs on resize anyway). Holding the dirty
        // flag avoids dropping invalidations that arrived during minimize.
        if (_nativeWindowHidden || IsAndroidRenderingPaused || WindowState == WindowState.Minimized) return;
        if (_rtPhaseCaptureEnabled && _rtActive && base.Visibility != Visibility.Visible) return;

        // A window whose render-target creation failed otherwise depends on the
        // DispatcherTimer retry chain, which bottoms out in the thread pool and
        // never fires while the pool is starved. This event is driven by the
        // dedicated frame-clock thread and cannot starve, so also retry here,
        // throttled to once per FrameClockRenderTargetRetryIntervalMs.
        if (RenderTarget == null)
        {
            long now = Environment.TickCount64;
            if (now - _lastFrameClockRenderTargetAttemptTicks >= FrameClockRenderTargetRetryIntervalMs)
            {
                _lastFrameClockRenderTargetAttemptTicks = now;
                try
                {
                    EnsureRenderTarget();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[OnFrameStarting] frame-clock render-target retry failed: {ex.Message}");
                }

                if (RenderTarget != null)
                {
                    Debug.WriteLine("[OnFrameStarting] render target recovered by frame-clock retry");
                    RequestFullInvalidation();
                    InvalidateMeasure();
                    // FrameReady draws the recovered target with the current animation state.
                    InvalidateWindow();
                }
            }

            if (RenderTarget == null)
            {
                // A missing Android swapchain should not keep an otherwise idle
                // display clock active between recovery attempts.
                if (PlatformFactory.IsAndroid)
                {
                    ScheduleRenderRecoveryRetry(escalateBackoff: false);
                    return;
                }

                // Keep the frame clock alive while the target is still missing:
                // its keep-alive window (CompositionTarget.KeepAliveMs, 250 ms)
                // is shorter than the retry throttle above, so on a static UI
                // with no animation subscribers the clock would otherwise park
                // after this tick and no further FrameStarting — and therefore
                // no further EnsureRenderTarget retry — would ever run.
                Jalium.UI.Media.CompositionTarget.RequestFrame();
            }
        }
    }

    private void OnFrameReady()
    {
        // Animation callbacks can invalidate, hide, or close the window.
        if (_isClosing || Handle == nint.Zero || _nativeWindowHidden || IsAndroidRenderingPaused || WindowState == WindowState.Minimized) return;
        if (_rtPhaseCaptureEnabled && _rtActive && base.Visibility != Visibility.Visible) return;
        if (HasRenderFlag(RenderFlag_DirtyBetween))
        {
            // Once the D3D12 waitable owns pacing, keep a dirty frame banked
            // until a present credit exists. Scheduling on every frame-clock
            // tick only makes RenderFrame rediscover the same missing credit;
            // high-rate pointer input then becomes a 60+ Hz credit-miss storm.
            if (ShouldWaitForSwapCreditBeforeSchedulingFrame())
            {
                return;
            }

            ClearRenderFlag(RenderFlag_DirtyBetween);
            if (TrySetRenderFlag(RenderFlag_Scheduled) && _dispatcher is { } dispatcher)
            {
                CompositionTarget.ScheduleRenderForFrame(dispatcher, ProcessRender);
            }
        }
    }

    private bool ShouldWaitForSwapCreditBeforeSchedulingFrame()
    {
        if (!_swapPacingActive)
        {
            return false;
        }

        if (Volatile.Read(ref _swapCredit) > 0)
        {
            _renderPendingOnSwap = false;
            return false;
        }

        // Publish intent before arming the wait. The second read closes the
        // signal-between-check-and-register race: either proceed now, or let
        // OnSwapWaitableSignaled schedule the latest banked frame.
        _renderPendingOnSwap = true;
        EnsureSwapWaitRegistered();
        if (Volatile.Read(ref _swapCredit) > 0)
        {
            _renderPendingOnSwap = false;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Schedules a render via Dispatcher.BeginInvokeCritical (WPF-style).
    /// Implements IWindowHost.InvalidateWindow.
    ///
    /// Unlike InvalidateRect 鈫?WM_PAINT (which is low-priority and gets starved
    /// by posted messages from DispatcherTimer), this enqueues a render directly
    /// in the Dispatcher queue. ProcessQueue drains all items, so the render
    /// runs right after animation ticks in the same batch.
    ///
    /// iGPU optimization: when CompositionTarget is active (animations running),
    /// only allow renders triggered during the Rendering event phase.
    /// Mouse/interaction-triggered renders between frames are suppressed 鈥?
    /// dirty elements are batched into the next CompositionTarget frame.
    /// This prevents render storms on slow GPUs (200ms render + immediate
    /// mouse render + immediate timer render = frozen UI).
    /// </summary>
    public void InvalidateWindow()
    {
        if (Handle == nint.Zero) return;

        // During rendering, don't schedule — just flag for re-render after current frame
        if (HasRenderFlag(RenderFlag_Rendering))
        {
            SetRenderFlag(RenderFlag_Requested);
            return;
        }

        // Self-driven render loop (rewrite): bank the dirty for the next frame and ask
        // the central CompositionTarget loop to run. That loop ticks at the display
        // refresh rate whether or not the mouse moves; OnFrameReady turns
        // RenderFlag_DirtyBetween into a RenderFrame on each tick, and the loop parks
        // (~0 CPU) once everything is clean and no animation remains.
        //
        // This replaces the old input-coupled path — a refresh-rate cap timer plus
        // BeginInvokeCritical(ProcessRender) — under which a static state change
        // (hover Background / IsSelected, a popup fade sample, a property update) with
        // no active animation sat unpainted until the next mouse move happened to pump
        // the dispatcher ("UI only renders while the mouse moves"). The refresh-rate
        // cap is now implicit: RenderFrame runs at most once per self-clocked tick, so
        // a 125 Hz hover burst still coalesces to one render per refresh interval.
        SetRenderFlag(RenderFlag_DirtyBetween);
        // Keep damage while hidden without driving the shared clock. A visible
        // window on the same dispatcher may still be producing its own frames.
        if (_nativeWindowHidden || IsAndroidRenderingPaused) return;
        Jalium.UI.Media.CompositionTarget.RequestFrame();
        if (_rtPhaseCaptureEnabled && _rtActive && CheckAccess() && !_nativeWindowHidden && base.Visibility == Visibility.Visible && WindowState != WindowState.Minimized &&
            !CompositionTarget.IsRenderingSuspended && _rtCaptureScheduler is { } scheduler &&
            scheduler.RequestCapture() && TrySetRenderFlag(RenderFlag_Scheduled))
        {
            _dispatcher?.BeginInvokeCritical(ProcessPhaseInvalidation);
        }
    }

    private void ProcessPhaseInvalidation()
    {
        if (_nativeWindowHidden || base.Visibility != Visibility.Visible || WindowState == WindowState.Minimized ||
            CompositionTarget.IsRenderingSuspended)
        {
            ClearRenderFlag(RenderFlag_Scheduled);
            return;
        }
        if (_rtActive && _rtPhaseCaptureEnabled) ClearRenderFlag(RenderFlag_DirtyBetween);
        ProcessRender();
    }

    void IWindowHost.RequestElementRender()
    {
        if (HasRenderFlag(RenderFlag_Rendering) && CheckAccess())
        {
            SetRenderFlag(RenderFlag_ElementRequested);
            return;
        }

        InvalidateWindow();
    }

    /// <summary>
    /// Adds a dirty element for partial rendering via native dirty rects.
    /// The element's full screen bounds are used.
    /// </summary>
    public void AddDirtyElement(UIElement element)
    {
        // A full invalidation already redraws every pixel in this frame. Layout runs
        // on the dispatcher thread and can call this method thousands of times while
        // arranging a large tree; computing effect-aware bounds and taking the shared
        // dirty lock for those redundant entries only serializes the UI thread with
        // animation/timer invalidations. Background callers must still be recorded so
        // changes that arrive during layout survive into the next frame.
        bool onDispatcher = CheckAccess();
        if (onDispatcher && _elideUiThreadDirtyRectsDuringFullLayout) return;

        // Viewport geometry is dispatcher-owned. Resolve it outside the
        // shared lock before capturing the dirty entry.
        var viewportClip = onDispatcher ? element.GetVirtualizedRowDamageClip(this) : null;
        // Thread-safe: background threads (System.Threading.Timer callbacks from
        // ProgressBar, Storyboard, caret timers) call InvalidateVisual → AddDirtyElement.
        lock (_dirtyLock)
            RegisterDirtyElementLocked(element, viewportClip: viewportClip);
    }

    void IWindowHost.AddLayoutDisplacement(UIElement element, Rect oldBounds, Rect newBounds)
    {
        // Layout already computed the effect-aware new bounds. Record the old
        // position and the dirty element in one visit to the same lock.
        lock (_dirtyLock)
        {
            if (!oldBounds.IsEmpty && oldBounds.Width > 0 && oldBounds.Height > 0)
                RegisterFreeDirtyRectLocked(oldBounds);
            RegisterDirtyElementLocked(element, newBounds);
        }
    }

    private void RegisterDirtyElementLocked(UIElement element, Rect? bounds = null, Rect? viewportClip = null)
    {
        // Capture bounds only on the first registration. A full-element dirty
        // request supersedes any precise rectangles supplied earlier in this frame.
        ref var entry = ref CollectionsMarshal.GetValueRefOrNullRef(_dirtyElements, element);
        if (!Unsafe.IsNullRef(ref entry))
        {
            entry.PreciseLocalRects = null;
            return;
        }

        _dirtyElements[element] = new DirtyElementEntry
        {
            PreLayoutBounds = bounds ?? CaptureDirtyBounds(element, viewportClip),
            PrevPaintedBounds = element.GetPreviousPaintedBounds(),
        };
    }

    private static Rect CaptureDirtyBounds(UIElement element, Rect? viewportClip)
    {
        var bounds = element.GetDirtyRenderBounds();
        return viewportClip is { } clip ? Rect.Intersect(bounds, clip) : bounds;
    }

    /// <summary>
    /// Adds a dirty element with a precise sub-rectangle in the element's local
    /// coordinate space. Multiple calls accumulate (each rect is stored), so
    /// several independent local regions can be marked dirty without promoting
    /// to the full element bounds.
    /// </summary>
    public void AddDirtyElement(UIElement element, Rect localDirtyRect)
    {
        if (localDirtyRect.IsEmpty || localDirtyRect.Width <= 0 || localDirtyRect.Height <= 0 ||
            (_nativeWindowHidden && Handle != nint.Zero))
        {
            AddDirtyElement(element);
            return;
        }

        bool onDispatcher = CheckAccess();
        if (onDispatcher && _elideUiThreadDirtyRectsDuringFullLayout) return;

        var viewportClip = onDispatcher ? element.GetVirtualizedRowDamageClip(this) : null;
        lock (_dirtyLock)
        {
            if (!_dirtyElements.TryGetValue(element, out var entry))
            {
                entry = new DirtyElementEntry
                {
                    // Transform- and effect-aware (see AddDirtyElement(element) overload).
                    PreLayoutBounds = CaptureDirtyBounds(element, viewportClip),
                    PreciseLocalRects = new List<Rect>(2),
                    PrevPaintedBounds = element.GetPreviousPaintedBounds(),
                };
                _dirtyElements[element] = entry;
            }

            // If AddDirtyElement(element) was previously called in this frame we
            // are already tracking the full element — no point adding a sub-rect.
            if (entry.PreciseLocalRects == null) return;

            entry.PreciseLocalRects.Add(localDirtyRect);
        }
    }

    /// <summary>
    /// Adds a free-floating dirty rectangle in window (screen) coordinates.
    /// Used by animation / compositor systems that know what pixels changed
    /// but don't own a single <see cref="UIElement"/>.
    /// </summary>
    public void AddDirtyRect(Rect screenRect)
    {
        if (screenRect.IsEmpty || screenRect.Width <= 0 || screenRect.Height <= 0) return;
        if (CheckAccess() && _elideUiThreadDirtyRectsDuringFullLayout) return;
        lock (_dirtyLock) { RegisterFreeDirtyRectLocked(screenRect); }
    }

    private void RegisterFreeDirtyRectLocked(Rect screenRect)
    {
        // A hidden surface can accumulate animation damage for many frame
        // intervals. Repaint it once rather than storing every old rectangle.
        if (_nativeWindowHidden && Handle != nint.Zero)
            MarkFullInvalidationLocked();
        else
            _dirtyFreeRects.Add(screenRect);
    }

    /// <summary>
    /// Requests a full invalidation of the window (e.g., after layout changes).
    /// </summary>
    public void RequestFullInvalidation()
    {
        // 与帧事务串行化：序列号自增让帧中到达的请求在 DiscardFrameDirty 的
        // 成功提交里存活（提交只在快照序列未变时清标志）。公开行为不变。
        lock (_dirtyLock)
        {
            MarkFullInvalidationLocked();
        }
    }

    /// <summary>
    /// 置 full-invalidation 标志并自增序列号。必须在 <see cref="_dirtyLock"/> 内
    /// 调用——所有直接置位点统一走这里，防止帧中置位被本帧 present 成功后的
    /// DiscardFrameDirty 顺手清掉（见 _fullInvalidationSeq）。
    /// </summary>
    private void MarkFullInvalidationLocked()
    {
        _fullInvalidation = true;
        _fullInvalidationSeq++;
    }

    /// <summary>
    /// Calls Win32 SetCapture so the window receives mouse messages even when the cursor is outside.
    /// </summary>
    public void SetNativeCapture()
    {
        if (Handle == nint.Zero || !PlatformFactory.IsWindows)
            return;

        SetCapture(Handle);
    }

    /// <summary>
    /// Calls Win32 ReleaseCapture to stop capturing mouse messages outside the window.
    /// </summary>
    /// <summary>
    /// 兜底释放：仅当 Win32 捕获**确实**握在本窗口手里时才调 ReleaseCapture。
    ///
    /// <para>
    /// 托管捕获与原生捕获是两笔账：<see cref="UIElement.OnNativeCaptureChanged"/>（WM_CAPTURECHANGED）
    /// 按契约只清托管那笔、不碰原生，而 <see cref="UIElement.ReleaseMouseCapture"/> 只在
    /// <c>_mouseCaptured == this</c> 时才释放原生。两者交错时（典型：按下按钮拿到捕获后，
    /// tooltip / popup 中途 SetCapture 触发 WM_CAPTURECHANGED 把托管那笔清成 null）原生捕获就没人还了。
    /// 而窗口一旦长期扣着 Win32 捕获，系统**不再发送 WM_SETCURSOR、也不再做标题栏命中** ——
    /// 表现就是「光标卡在上一个形状不变」和「窗口拖不动」。
    /// </para>
    /// </summary>
    internal void ReleaseNativeCaptureIfOwned()
    {
        if (!PlatformFactory.IsWindows) return;
        if (Handle == nint.Zero) return;
        if (GetCapture() != Handle) return;   // 捕获在别的窗口（例如 popup）手里，不能替它做主
        _ = ReleaseCapture();
    }

    public void ReleaseNativeCapture()
    {
        // Capture is framework-managed on the native platform backends. Test
        // windows and re-entrant teardown can observe _platformWindow == null,
        // so platform identity (not object initialization state) must guard the
        // user32 call.
        if (!PlatformFactory.IsWindows)
            return;

        _ = ReleaseCapture();
    }

    /// <summary>
    /// Forces an immediate synchronous render of the window.
    /// Used for offline frame-by-frame rendering (e.g., video production).
    /// </summary>
    public void ForceRenderFrame()
    {
        RequestFullInvalidation();
        RenderFrame();
    }

    /// <summary>
    /// Called to render the window content.
    /// </summary>
    /// <param name="renderTarget">The render target to draw on.</param>
    protected virtual void OnRender(RenderTarget renderTarget)
    {
        // Base implementation renders nothing
        // Derived classes can override to add custom rendering
    }



    private static bool IsShellReservedVirtualKey(nint wParam)
    {
        int virtualKey = (int)wParam;
        return virtualKey is VK_LWIN or VK_RWIN;
    }

    private bool OnNativeKeyDown(nint wParam, nint lParam)
    {
        Key key = KeyInterop.KeyFromVirtualKey((int)wParam);
        var modifiers = GetModifierKeys();
        bool isRepeat = ((lParam.ToInt64() >> 30) & 1) != 0;
        return _inputDispatcher.HandleKeyDown(key, modifiers, isRepeat, Environment.TickCount);
    }

    private UIElement GetKeyboardEventTarget()
    {
        if (OperatingSystem.IsMacOS() && IsMacOSPopupHost) return MacOSInputOwner.GetKeyboardEventTarget();
        if (OperatingSystem.IsMacOS() && TryGetMacOSOwnedPopupInputTarget(out var popupTarget)) return popupTarget!;
        var focusedElement = Keyboard.FocusedElement as UIElement;
        if (focusedElement != null &&
            (OperatingSystem.IsMacOS() && !IsMacOSInputTargetValid(focusedElement) ||
             OperatingSystem.IsLinux() && !IsLinuxInputTargetValid(focusedElement)))
            focusedElement = null;
        var dialogRoot = ActiveContentDialog;

        // Keep keyboard routing inside the active modal dialog whenever focus escaped it.
        return dialogRoot != null && (focusedElement == null ||
            !IsDescendantOf(focusedElement, dialogRoot) &&
            !(OperatingSystem.IsLinux() && IsOwnedLinuxPopupInputTarget(focusedElement, dialogRoot)))
            ? dialogRoot
            : focusedElement ?? this;
    }

    private void RestorePlatformKeyboardFocus()
    {
        if (IsMacOSPopupHost) { MacOSInputOwner.RestorePlatformKeyboardFocus(); return; }
        if (_macOSAccessibilityFocusActivationDepth != 0 || _macOSKeyboardFocusAcquisitionDepth != 0) return;
        if (_isClosing || _managedTeardownStarted) return;
        if (Keyboard.FocusedElement is UIElement current && current.Focusable && current.IsEnabled
            && current.IsVisible && !Jalium.UI.Styling.CssDisplayProperties.IsExitInert(current)
            && IsMacOSInputTargetValid(current)) return;
        if (FocusManager.GetFocusedElement(this) is UIElement previous && previous.Focusable
            && previous.IsEnabled && previous.IsVisible && !Jalium.UI.Styling.CssDisplayProperties.IsExitInert(previous))
        {
            for (Visual? ancestor = previous; ancestor != null; ancestor = ancestor.VisualParent)
            {
                if (ancestor is UIElement element && (!element.IsEnabled || element.Visibility != Visibility.Visible))
                    break;
                if (ReferenceEquals(ancestor, this))
                {
                    // A canceled or rejected focus request must not leave the
                    // newly activated Window routing to another window's focus.
                    if (previous.Focus()) return;
                    break;
                }
            }
        }
        Keyboard.ClearFocus();
    }

    private ContentDialog? FindContainingInPlaceDialog()
    {
        if (OperatingSystem.IsMacOS() && IsMacOSPopupHost) return MacOSInputOwner.FindContainingInPlaceDialog();
        var focused = Keyboard.FocusedElement as Visual;
        int depth = 0;
        for (var current = focused; current != null && depth++ < 4096;
            current = OperatingSystem.IsMacOS() ? InputRoute.GetParent(current) : current.VisualParent)
        {
            if (current is ContentDialog dialog && ActiveInPlaceDialogs.Contains(dialog))
            {
                return dialog;
            }
        }

        return null;
    }

    private UIElement? GetTextInputTarget()
    {
        if (OperatingSystem.IsMacOS() && IsMacOSPopupHost) return MacOSInputOwner.GetTextInputTarget();
        if (OperatingSystem.IsMacOS() && TryGetMacOSOwnedPopupInputTarget(out var popupTarget)) return popupTarget;
        var focusedElement = Keyboard.FocusedElement as UIElement;
        if (focusedElement != null &&
            (OperatingSystem.IsMacOS() && !IsMacOSInputTargetValid(focusedElement) ||
             OperatingSystem.IsLinux() && !IsLinuxInputTargetValid(focusedElement)))
            focusedElement = null;
        var dialogRoot = ActiveContentDialog;

        if (dialogRoot != null)
        {
            return focusedElement != null && (IsDescendantOf(focusedElement, dialogRoot) ||
                OperatingSystem.IsLinux() && IsOwnedLinuxPopupInputTarget(focusedElement, dialogRoot))
                ? focusedElement
                : dialogRoot;
        }

        return focusedElement;
    }

    private bool IsMacOSInputTargetValid(UIElement element)
    {
        if (!element.IsEnabled || !element.IsVisible || Jalium.UI.Styling.CssDisplayProperties.IsExitInert(element) ||
            !IsMacOSKeyboardInputTargetEligible(element)) return false;
        var owner = MacOSInputOwner;
        var physical = GetMacOSPhysicalWindow(element);
        return physical != null && (ReferenceEquals(physical, owner) ||
            physical.IsMacOSPopupHost && ReferenceEquals(physical.MacOSInputOwner, owner) && physical.IsMacOSPopupHostCurrent) &&
            InputRoute.IsWithin(element, owner);
    }

    private static bool IsDescendantOf(UIElement descendant, UIElement ancestor)
    {
        int depthGuard = 0;
        for (Visual? current = descendant; current != null && depthGuard++ < 4096; current = current.VisualParent)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private static Button? FindButton(UIElement root, Func<Button, bool> predicate)
    {
        if (root.Visibility != Visibility.Visible || Jalium.UI.Styling.CssDisplayProperties.IsExitInert(root)) return null;
        // CSS hidden applies to the box, while a descendant can explicitly
        // opt back into visibility. Traverse the hidden box but select only
        // effectively visible buttons; native hidden/display:none branches
        // remain excluded above.
        if (root is Button btn && btn.IsVisible && predicate(btn))
            return btn;

        for (int i = 0; i < root.InternalVisualChildrenCount; i++)
        {
            if (root.InternalGetVisualChild(i) is UIElement child)
            {
                var found = FindButton(child, predicate);
                if (found != null)
                    return found;
            }
        }
        return null;
    }

    /// <summary>
    /// Toggles the DevTools window for this window.
    /// Press F12 to open/close DevTools in DEBUG builds.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("DevToolsWindow includes a REPL and inspector that reflect on user types.")]
    public void ToggleDevTools()
    {
        if (_devToolsWindow != null)
        {
            // Close existing DevTools
            _devToolsWindow.CloseDevTools();
            _devToolsWindow = null;
            DevToolsOverlay = null;
        }
        else
        {
            // Open new DevTools
            _devToolsWindow = new DevToolsWindow(this);
            _devToolsWindow.Closed += (_, _) =>
            {
                _devToolsWindow = null;
                DevToolsOverlay = null;
            };
            _devToolsWindow.Show();
        }
    }

    /// <summary>
    /// Opens the DevTools window for this window.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "DevTools is an opt-in developer surface. Production AOT applications do not call OpenDevTools; consumers that do must keep DevTools reflection roots alive themselves.")]
    public void OpenDevTools()
    {
        if (_devToolsWindow == null)
        {
            ToggleDevTools();
        }
    }

    /// <summary>
    /// Closes the DevTools window for this window.
    /// </summary>
    public void CloseDevTools()
    {
        if (_devToolsWindow != null)
        {
            _devToolsWindow.CloseDevTools();
            _devToolsWindow = null;
            DevToolsOverlay = null;
        }
    }

    private bool OnNativeKeyUp(nint wParam, nint lParam)
    {
        Key key = KeyInterop.KeyFromVirtualKey((int)wParam);
        var modifiers = GetModifierKeys();
        return _inputDispatcher.HandleKeyUp(key, modifiers, Environment.TickCount);
    }

    private void OnActivateChanged(int activateState, nint newForegroundWindow)
    {
        if (activateState == WA_INACTIVE)
        {
            _nonClientMouseLeaveWindow = nint.Zero;
            UpdateNativeCaptionForSnapHover(false);
            if (IsActive)
            {
                SetIsActive(false);
                OnDeactivated(EventArgs.Empty);
            }
            // Match WPF semantics: a window losing activation must NOT drop the logical
            // keyboard focus. The focused element stays focused so that re-activation
            // restores input naturally, and so that transient activation flickers
            // (briefly-shown tooltips, IME windows, system popups stealing focus for a
            // single message pump cycle) don't visibly tear down the focus visual or
            // strand the user mid-Tab. Clearing focus here was the root cause of focus
            // rings disappearing one frame after each Tab landed on a NavigationViewItem.
            _inputDispatcher.HandleWindowDeactivated(newForegroundWindow, clearKeyboardFocus: false);
            return;
        }

        if (!IsActive)
        {
            SetIsActive(true);
            OnActivated(EventArgs.Empty);
        }
        _inputDispatcher.ArmEscapeSuppressionIfNeeded();
        WakeRenderPipeline();
    }

    private void OnCancelMode()
    {
        _nonClientMouseLeaveWindow = nint.Zero;
        EndLiveResizeCaptionSuppression();
        _inputDispatcher.HandleCancelMode();
    }

    private void OnKillFocus(nint newFocusWindow)
    {
        // Same rationale as OnActivateChanged: WM_KILLFOCUS arrives on activation
        // transitions and on transient focus thefts (popup windows, IME). Preserve
        // the logical keyboard focus so the next WM_SETFOCUS resumes seamlessly.
        _inputDispatcher.HandleWindowDeactivated(newFocusWindow, clearKeyboardFocus: true);
    }

    private void OnSetFocus()
    {
        _inputDispatcher.HandleSetFocus();
    }

    private void HandleWindowDeactivated(nint newForegroundWindow, bool clearKeyboardFocus)
    {
        CloseLightDismissPopupsOnDeactivate(newForegroundWindow);
        ResetTransientInputStateOnDeactivate();

        if (clearKeyboardFocus)
        {
            Keyboard.ClearFocus();
        }

        UpdateInputMethodAssociation();
        WakeRenderPipeline();
    }

    private void CloseLightDismissPopupsOnDeactivate(nint newForegroundWindow)
    {
        if (PopupWindow.IsPopupWindow(newForegroundWindow))
        {
            return;
        }

        _ = CloseAllLightDismissPopups();
    }

    /// <summary>
    /// Closes every light-dismiss popup this window owns, in both hosting forms:
    /// roots living in the OverlayLayer and popups promoted to their own top-level
    /// window. Returns true when at least one popup was dismissed.
    /// </summary>
    internal bool CloseAllLightDismissPopups()
    {
        int closed = OverlayLayer.CloseLightDismissPopups();

        if (ActiveExternalPopups.Count > 0)
        {
            var popupsToClose = ActiveExternalPopups
                .Where(p => !p.StaysOpen)
                .ToList();
            foreach (var popup in popupsToClose)
            {
                popup.IsOpen = false;
            }

            closed += popupsToClose.Count;
        }

        return closed > 0;
    }

    /// <summary>
    /// Returns true when a light-dismiss popup is open in either hosting form.
    /// While one is, the window's own content must not react to the pointer: WPF
    /// gives the popup a subtree mouse capture, so everything underneath stops
    /// receiving moves. A popup promoted to its own HWND cannot capture the parent's
    /// input that way, and the parent keeps getting its own WM_MOUSEMOVE.
    /// </summary>
    internal bool HasOpenLightDismissPopup()
    {
        if (OverlayLayer.HasLightDismissPopups)
        {
            return true;
        }

        for (int i = 0; i < ActiveExternalPopups.Count; i++)
        {
            if (!ActiveExternalPopups[i].StaysOpen)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A non-client press — caption drag, border resize, system menu — is carried out
    /// by DefWindowProc's own modal loop and never reaches the client-area input
    /// dispatcher, so the light-dismiss pass that WM_LBUTTONDOWN performs has to be
    /// repeated here. The dismissing press is consumed rather than also starting the
    /// drag: closing the popup is the entire gesture, matching how a click outside a
    /// popup in the client area does not additionally act on what sits underneath.
    /// </summary>
    private bool TryDismissLightDismissPopupsForNonClientPress()
    {
        if (!CloseAllLightDismissPopups())
        {
            return false;
        }

        _inputDispatcher.ClearTitleBarInteractionState();
        return true;
    }

    private void ResetTransientInputStateOnDeactivate()
    {
        UIElement.ForceReleaseMouseCapture();
        ClearPressedChains();

        if (UsesManagedTitleBar)
        {
            ClearTitleBarInteractionState();
        }
    }

    private void ArmEscapeSuppressionIfNeeded()
    {
        _suppressEscapeUntilTick = IsVirtualKeyDown(VK_ESCAPE)
            ? Environment.TickCount64 + EscapeReactivateSuppressionMs
            : 0;
    }

    private void WakeRenderPipeline()
    {
        RequestFullInvalidation();

        if (Handle == nint.Zero || _dispatcher == null || _isClosing)
        {
            return;
        }

        if (HasRenderFlag(RenderFlag_Rendering))
        {
            SetRenderFlag(RenderFlag_Requested);
            return;
        }

        if (TrySetRenderFlag(RenderFlag_Scheduled))
        {
            _dispatcher.BeginInvokeCritical(ProcessRender);
        }
    }

    private bool ShouldSuppressReactivatedEscape(Key key, bool isKeyDown)
    {
        if (key != Key.Escape)
        {
            return false;
        }

        long suppressUntilTick = _suppressEscapeUntilTick;
        if (suppressUntilTick == 0)
        {
            return false;
        }

        if (Environment.TickCount64 > suppressUntilTick)
        {
            _suppressEscapeUntilTick = 0;
            return false;
        }

        if (!isKeyDown)
        {
            _suppressEscapeUntilTick = 0;
        }

        return true;
    }

    private void OnChar(nint wParam, nint lParam)
    {
        char c = (char)(int)wParam;
        if (char.IsControl(c) && c != '\r' && c != '\t')
            return;

        _inputDispatcher.HandleCharInput(c.ToString(), Environment.TickCount);
    }


    private void OnImeStartComposition()
    {
        if (!TryGetImeTarget(out _, out _))
        {
            return;
        }

        InputMethod.StartComposition();

        // Position the IME composition window near the caret
        UpdateImeCompositionWindow();
    }

    private void OnImeEndComposition()
    {
        InputMethod.EndComposition();
        UpdateInputMethodAssociation();
    }

    private bool OnImeComposition(nint lParam)
    {
        var hImc = ImmNativeMethods.ImmGetContext(Handle);
        if (hImc == nint.Zero)
        {
            return false;
        }

        try
        {
            int flags = (int)lParam;

            // Check for result string (final committed text)
            if ((flags & ImmNativeMethods.GCS_RESULTSTR) != 0)
            {
                string resultStr = GetCompositionString(hImc, ImmNativeMethods.GCS_RESULTSTR);
                if (!string.IsNullOrEmpty(resultStr))
                {
                    var target = GetTextInputTarget();
                    if (target != null)
                    {
                        TextCompositionEventArgs args = new(TextInputEvent, resultStr, Environment.TickCount);
                        target.RaiseEvent(args);
                    }
                    InputMethod.EndComposition(resultStr);
                }
            }

            // Check for composition string (in-progress text)
            if ((flags & ImmNativeMethods.GCS_COMPSTR) != 0)
            {
                string compStr = GetCompositionString(hImc, ImmNativeMethods.GCS_COMPSTR);
                int cursor = 0;

                if ((flags & ImmNativeMethods.GCS_CURSORPOS) != 0)
                {
                    cursor = ImmNativeMethods.ImmGetCompositionString(hImc, ImmNativeMethods.GCS_CURSORPOS, null, 0);
                }

                InputMethod.UpdateComposition(compStr, cursor);
            }

            return true;
        }
        finally
        {
            _ = ImmNativeMethods.ImmReleaseContext(Handle, hImc);
        }
    }

    private static string GetCompositionString(nint hImc, int dwIndex)
    {
        int len = ImmNativeMethods.ImmGetCompositionString(hImc, dwIndex, null, 0);
        if (len <= 0)
        {
            return string.Empty;
        }

        byte[] buffer = new byte[len];
        _ = ImmNativeMethods.ImmGetCompositionString(hImc, dwIndex, buffer, len);

        // IME returns UTF-16LE encoded string
        return System.Text.Encoding.Unicode.GetString(buffer);
    }

    private void OnWindowKeyboardFocusChanged(object? sender, KeyboardFocusChangedEventArgs e)
    {
        if (OperatingSystem.IsMacOS() && e.NewFocus is UIElement macFocus && IsDescendantOf(macFocus, this))
            FocusManager.SetFocusedElement(this, macFocus);
        UpdateInputMethodAssociation();

        // Forward focus through the active platform accessibility sink. On Windows the
        // sink is armed lazily by WM_GETOBJECT; on Linux it is armed only after the
        // application has joined the AT-SPI2 bus. Keep the callback deferred because
        // Windows UIA cannot call out during an input-synchronous focus message.
        if ((OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) &&
            e.NewFocus is UIElement focused)
        {
            Dispatcher.BeginInvoke(() =>
            {
                var peer = focused.GetAutomationPeer();
                if (peer != null)
                    Jalium.UI.Automation.Peers.AutomationPeer.EventSink?.OnFocusChanged(peer);
            });
        }
    }

    private bool CanHandleImeMessages()
        => TryGetImeTarget(out _, out _);

    private bool TryGetImeTarget(out UIElement? target, out IImeSupport? imeSupport)
    {
        target = OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() ? GetTextInputTarget() : Keyboard.FocusedElement as UIElement;
        if (target is not IImeSupport support)
        {
            imeSupport = null;
            return false;
        }

        if (!InputMethod.GetIsInputMethodEnabled(target))
        {
            imeSupport = null;
            return false;
        }

        // Honour IsImeAllowed=false (e.g. IsReadOnly text controls) — the
        // IME context is detached below in UpdateInputMethodAssociation so
        // the candidate window never opens for input that will be ignored.
        if (!support.IsImeAllowed)
        {
            imeSupport = null;
            return false;
        }

        imeSupport = support;
        return true;
    }

    /// <summary>
    /// Re-evaluates whether the focused element wants IME input and attaches
    /// or detaches the window's IMM context accordingly. Call this after
    /// changing properties that influence <see cref="IImeSupport.IsImeAllowed"/>
    /// (most commonly <c>IsReadOnly</c>) so the IME candidate window appears
    /// or disappears immediately rather than only on the next focus change.
    /// </summary>
    public void RefreshInputMethodAssociation()
    {
        UpdateInputMethodAssociation();
    }

    private void UpdateInputMethodAssociation()
    {
        if (PlatformFactory.IsAndroid)
        {
            // Android routes IME through the managed Activity (system soft
            // keyboard), not the native platform library's IMM/text-input path.
            UpdateAndroidImeContext();
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            UpdateLinuxImeContext();
            if (!IsMacOSPopupHost)
                foreach (var host in _macOSPopupHosts.ToArray())
                    if (host.IsMacOSPopupHostCurrent && !host._isClosing) host.UpdateLinuxImeContext();
            return;
        }
        if (OperatingSystem.IsLinux())
        {
            UpdateLinuxImeContext();
            return;
        }

        // IMM32 is the Windows IME transport. Linux input-method association is
        // handled by its platform backend and must never enter these P/Invokes.
        if (!OperatingSystem.IsWindows() || Handle == nint.Zero)
        {
            return;
        }

        bool shouldEnableIme = CanHandleImeMessages();
        if (!shouldEnableIme && InputMethod.IsComposing)
        {
            InputMethod.CancelComposition();
        }

        if (shouldEnableIme)
        {
            if (!_imeContextDetached)
            {
                return;
            }

            if (_detachedImeContext != nint.Zero)
            {
                _ = ImmNativeMethods.ImmAssociateContext(Handle, _detachedImeContext);
            }
            else
            {
                _ = ImmNativeMethods.ImmAssociateContextEx(Handle, nint.Zero, IACE_DEFAULT);
            }

            _detachedImeContext = nint.Zero;
            _imeContextDetached = false;
            return;
        }

        if (_imeContextDetached)
        {
            return;
        }

        _detachedImeContext = ImmNativeMethods.ImmAssociateContext(Handle, nint.Zero);
        _imeContextDetached = true;
    }

    /// <summary>
    /// Updates the IME composition window position to be near the caret.
    /// </summary>
    public void UpdateImeCompositionWindow()
    {
        if (OperatingSystem.IsMacOS())
        {
            UpdateLinuxImeContext();
            if (!IsMacOSPopupHost)
                foreach (var host in _macOSPopupHosts.ToArray())
                    if (host.IsMacOSPopupHostCurrent && !host._isClosing) host.UpdateLinuxImeContext();
            return;
        }
        if (OperatingSystem.IsLinux())
        {
            UpdateLinuxImeContext();
            return;
        }

        // imm32 exists only on Windows. Linux composition (XIM / text-input-v3)
        // raises the same managed composition events, and EditControl calls this
        // on every caret move while composing — an unguarded ImmGetContext threw
        // DllNotFoundException from inside the native event callback.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var target = Keyboard.FocusedElement as UIElement;
        if (target == null || target is not IImeSupport imeSupport)
        {
            return;
        }

        var hImc = ImmNativeMethods.ImmGetContext(Handle);
        if (hImc == nint.Zero)
        {
            return;
        }

        try
        {
            // Convert focused element local caret position (DIPs) to client-area physical pixels.
            Point caretPosDip = imeSupport.GetImeCaretPosition();
            if (target is FrameworkElement frameworkElement)
            {
                var targetOriginDip = frameworkElement.TransformToAncestor(null);
                caretPosDip = new Point(targetOriginDip.X + caretPosDip.X, targetOriginDip.Y + caretPosDip.Y);
            }

            int caretX = (int)Math.Round(caretPosDip.X * _dpiScale);
            int caretY = (int)Math.Round(caretPosDip.Y * _dpiScale);

            ImmNativeMethods.COMPOSITIONFORM form = new()
            {
                dwStyle = ImmNativeMethods.CFS_POINT,
                ptCurrentPos = new ImmNativeMethods.POINT { x = caretX, y = caretY }
            };

            _ = ImmNativeMethods.ImmSetCompositionWindow(hImc, ref form);

            // Also set candidate window position
            ImmNativeMethods.CANDIDATEFORM candidate = new()
            {
                dwIndex = 0,
                dwStyle = ImmNativeMethods.CFS_CANDIDATEPOS,
                ptCurrentPos = new ImmNativeMethods.POINT { x = caretX, y = caretY }
            };

            _ = ImmNativeMethods.ImmSetCandidateWindow(hImc, ref candidate);
        }
        finally
        {
            _ = ImmNativeMethods.ImmReleaseContext(Handle, hImc);
        }
    }


    /// <summary>
    /// Refreshes the native text-input state after a focused editor's
    /// text, selection, caret, or caret geometry changes. It is intentionally a
    /// no-op on Windows so the existing IMM32 behavior remains unchanged.
    /// </summary>
    internal void RefreshLinuxImeContext()
    {
        if (OperatingSystem.IsMacOS()) UpdateInputMethodAssociation();
        else if (OperatingSystem.IsLinux()) UpdateLinuxImeContext();
        else if (PlatformFactory.IsAndroid)
            UpdateAndroidImeContext();
    }

    private int _macOSImeRefreshGeneration;

    private void UpdateLinuxImeContext()
    {
        if (_platformWindow is not { } platform)
            return;
        if (OperatingSystem.IsMacOS())
        {
            if (UpdateMacOSTextServicesTarget() || _macOSTextServicesTarget is { } servicesTarget &&
                MacOSWritingToolsPresentation.IsPresenting(servicesTarget)) _hasLastPlatformImeContext = false;
        }
        int refresh = OperatingSystem.IsMacOS() ? unchecked(++_macOSImeRefreshGeneration) : unchecked(++_linuxImeRefreshGeneration);
        var refreshTarget = GetTextInputTarget();
        var refreshLifetime = refreshTarget == null ? null : OperatingSystem.IsMacOS()
            ? CaptureMacOSInputLifetime(refreshTarget, textInput: true) : CaptureLinuxImeInputLifetime(refreshTarget);
        bool IsCurrent() => ReferenceEquals(platform, _platformWindow) &&
            (OperatingSystem.IsMacOS() ? refresh == _macOSImeRefreshGeneration : refresh == _linuxImeRefreshGeneration) &&
            refreshLifetime?.Invoke() != false;

        if (OperatingSystem.IsLinux())
        {
            UIElement? currentTarget = TryGetImeTarget(out UIElement? target, out _) ? target : null;
            if (!ReferenceEquals(currentTarget, _lastLinuxImeTarget))
            {
                bool hadTarget = _lastLinuxImeTarget != null;
                _lastLinuxImeTarget = currentTarget;
                _hasLastPlatformImeContext = false;
                // Retire the previous editor even if both editors expose the
                // same surrounding text/caret snapshot to this native surface.
                if (hadTarget) platform.UpdateImeContext(PlatformImeContext.Disabled);
                if (!IsCurrent()) return;
            }
        }

        if (OperatingSystem.IsMacOS())
        {
            UIElement? currentTarget = TryGetImeTarget(out UIElement? target, out _) ? target : null;
            if (!ReferenceEquals(currentTarget, _lastMacOSImeTarget))
            {
                bool hadTarget = _lastMacOSImeTarget != null;
                _lastMacOSImeTarget = currentTarget;
                _hasLastPlatformImeContext = false;
                // All editors share this NSView. Discard the old editor's native
                // marked text before exposing a new editor's document snapshot.
                if (hadTarget) _platformWindow.UpdateImeContext(PlatformImeContext.Disabled);
                if (_platformWindow == null) return;
            }
        }
        PlatformImeContext context = CreatePlatformImeContext();
        if (!IsCurrent()) return;
        if (OperatingSystem.IsMacOS() && !context.Enabled && InputMethod.IsComposing &&
            InputMethod.CurrentTarget is UIElement composingTarget && IsDescendantOf(composingTarget, this))
            InputMethod.CancelComposition();
        if (!IsCurrent()) return;
        if (_hasLastPlatformImeContext && context == _lastPlatformImeContext)
            return;

        _lastPlatformImeContext = context;
        _hasLastPlatformImeContext = true;
        _platformWindow.UpdateImeContext(context);
    }

    private void DisableLinuxImeContext(bool force = false)
    {
        if (PlatformFactory.IsAndroid)
        {
            DisableAndroidImeContext(force);
            return;
        }

        if ((!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) || _platformWindow == null)
            return;

        _lastMacOSImeTarget = null;
        _lastLinuxImeTarget = null;
        PlatformImeContext context = PlatformImeContext.Disabled;
        if (!force && _hasLastPlatformImeContext && context == _lastPlatformImeContext)
            return;

        _lastPlatformImeContext = context;
        _hasLastPlatformImeContext = true;
        _platformWindow.UpdateImeContext(context);
    }

    private PlatformImeContext CreatePlatformImeContext()
    {
        if (!IsActive || _isClosing ||
            OperatingSystem.IsMacOS() && (_macOSPopupHosts.Count != 0 || IsMacOSPopupHost) && !_macOSNativeIsKey ||
            !TryGetImeTarget(out UIElement? target, out IImeSupport? support) ||
            target == null || support == null)
        {
            return PlatformImeContext.Disabled;
        }

        var inputLifetime = OperatingSystem.IsMacOS() ? CaptureMacOSInputLifetime(target, textInput: true) : null;
        ImeSurroundingTextSnapshot? surroundingText = null;
        if (support.TryGetImeSurroundingText(out ImeSurroundingTextSnapshot snapshot))
            surroundingText = snapshot;

        if (inputLifetime?.Invoke() == false) return PlatformImeContext.Disabled;
        Rect caretRectangle = support.GetImeCaretRectangle();
        if (inputLifetime?.Invoke() == false) return PlatformImeContext.Disabled;
        Point targetOrigin = default;
        if (OperatingSystem.IsMacOS())
            caretRectangle = TransformImeRectangle(caretRectangle, GetMacOSInputTransform(target));
        else if (target is FrameworkElement frameworkElement)
            targetOrigin = frameworkElement.TransformToAncestor(null);

        return PlatformImeContext.Create(
            enabled: true,
            surroundingText,
            caretRectangle,
            targetOrigin,
            _dpiScale,
            preserveDocumentOffsets: OperatingSystem.IsMacOS());
    }

    private void HandleMacOSImeGeometryRequest(PlatformImeGeometryRequest request)
    {
        if (!OperatingSystem.IsMacOS() || !IsActive || _isClosing || request.Kind is < 0 or > 3 ||
            !TryGetImeTarget(out UIElement? target, out IImeSupport? support) || target == null || support == null)
            return;
        var inputLifetime = CaptureMacOSInputLifetime(target, textInput: true);
        Matrix transform = GetMacOSInputTransform(target);
        bool composition = request.Kind >= 2;
        if (request.Kind is 1 or 3)
        {
            if (!double.IsFinite(request.Point.X) || !double.IsFinite(request.Point.Y) ||
                !transform.TryInvert(out Matrix inverse)) return;
            Point point = inverse.Transform(new Point(request.Point.X / _dpiScale, request.Point.Y / _dpiScale));
            if (!support.TryGetImeCharacterIndex(point, composition, out int index) || index < 0) return;
            request.CharacterIndex = index;
        }
        else
        {
            if (!support.TryGetImeTextRangeGeometry(request.Start, request.Length, composition, out var geometry) ||
                geometry.Start < 0 || geometry.Length < 0 || !IsFiniteImeRectangle(geometry.Rectangle)) return;
            Rect rectangle = TransformImeRectangle(geometry.Rectangle, transform);
            rectangle = new Rect(rectangle.X * _dpiScale, rectangle.Y * _dpiScale,
                rectangle.Width * _dpiScale, rectangle.Height * _dpiScale);
            if (!IsFiniteImeRectangle(rectangle)) return;
            request.Geometry = geometry with { Rectangle = rectangle };
        }
        // A custom layout query can run callbacks. Never return another editor's
        // geometry after focus changed or the window was closed during the query.
        request.Handled = inputLifetime() && IsActive && !_isClosing && TryGetImeTarget(out UIElement? current, out _) &&
            ReferenceEquals(current, target);
    }

    private static bool IsFiniteImeRectangle(Rect rectangle) =>
        double.IsFinite(rectangle.X) && double.IsFinite(rectangle.Y) &&
        double.IsFinite(rectangle.Width) && double.IsFinite(rectangle.Height) &&
        rectangle.Width >= 0 && rectangle.Height > 0;

    private static Rect TransformImeRectangle(Rect rectangle, Matrix matrix)
    {
        Point a = matrix.Transform(new Point(rectangle.Left, rectangle.Top));
        Point b = matrix.Transform(new Point(rectangle.Right, rectangle.Top));
        Point c = matrix.Transform(new Point(rectangle.Left, rectangle.Bottom));
        Point d = matrix.Transform(new Point(rectangle.Right, rectangle.Bottom));
        double left = Math.Min(Math.Min(a.X, b.X), Math.Min(c.X, d.X));
        double top = Math.Min(Math.Min(a.Y, b.Y), Math.Min(c.Y, d.Y));
        return new Rect(left, top, Math.Max(Math.Max(a.X, b.X), Math.Max(c.X, d.X)) - left,
            Math.Max(Math.Max(a.Y, b.Y), Math.Max(c.Y, d.Y)) - top);
    }

    // ========================================================================
    // Android system soft keyboard (IME) integration
    //
    // Android's IME lives in the managed Activity layer (InputMethodManager +
    // a virtual InputConnection), not in the native platform library. The
    // focused editor's context is pushed here to AndroidActivityBridge, which
    // forwards it to the registered IAndroidSoftKeyboardController. Composition
    // and commit flow back through the InjectAndroidIme* methods below, mirroring
    // the Linux CompositionUpdate/End handling so inline pre-edit still renders.
    // ========================================================================

    private AndroidImeState _lastAndroidImeState = AndroidImeState.Disabled;
    private bool _hasLastAndroidImeState;
    private string _androidComposingText = string.Empty;

    private void UpdateAndroidImeContext()
    {
        if (!AndroidActivityBridge.HasSoftKeyboardController)
            return;

        AndroidImeState state = CreateAndroidImeState();

        // While the IME is mid-composition the editable model is unchanged
        // (pre-edit text lives outside it), so a surrounding-text re-sync would
        // wrongly clear the input connection's composing region. Skip such
        // pushes; still allow enable/disable transitions (e.g. focus changes).
        if (InputMethod.IsComposing &&
            _hasLastAndroidImeState &&
            state.Enabled == _lastAndroidImeState.Enabled)
        {
            return;
        }

        if (!state.Enabled && InputMethod.IsComposing)
            InputMethod.CancelComposition();

        if (_hasLastAndroidImeState && state == _lastAndroidImeState)
            return;

        _lastAndroidImeState = state;
        _hasLastAndroidImeState = true;
        AndroidActivityBridge.UpdateSoftKeyboard(state);
    }

    private void DisableAndroidImeContext(bool force)
    {
        if (!AndroidActivityBridge.HasSoftKeyboardController)
            return;

        if (InputMethod.IsComposing)
            InputMethod.CancelComposition();

        AndroidImeState state = AndroidImeState.Disabled;
        if (!force && _hasLastAndroidImeState && state == _lastAndroidImeState)
            return;

        _androidComposingText = string.Empty;
        _lastAndroidImeState = state;
        _hasLastAndroidImeState = true;
        AndroidActivityBridge.UpdateSoftKeyboard(state);
    }

    /// <summary>
    /// Forces the system soft keyboard to (re)appear for the focused editor even
    /// when the resolved IME state is unchanged — used when the user taps an
    /// already-focused field after dismissing the keyboard with the Back button.
    /// </summary>
    internal void EnsureAndroidSoftKeyboard()
    {
        if (!PlatformFactory.IsAndroid)
            return;

        // A live composition means the keyboard is already shown; forcing a
        // re-push here would bypass the composition guard and disturb the pre-edit.
        if (InputMethod.IsComposing)
            return;

        _hasLastAndroidImeState = false;
        UpdateAndroidImeContext();
    }

    private AndroidImeState CreateAndroidImeState()
    {
        // IsActive tracks Win32/X11 window activation (a FocusGained platform
        // event), which Android never raises — it has a single foreground
        // Activity — so gate on it only off Android; otherwise the keyboard
        // could never appear.
        if (_isClosing ||
            (!PlatformFactory.IsAndroid && !IsActive) ||
            !TryGetImeTarget(out UIElement? target, out IImeSupport? support) ||
            target == null || support == null)
        {
            return AndroidImeState.Disabled;
        }

        SoftKeyboardResolution resolution = SoftKeyboardResolver.Resolve(target);

        // Resolve a Default Return key into a concrete action: a multiline field
        // keeps Enter as a newline; a single-line field with a successor advances
        // focus (requirement 8), otherwise it commits/dismisses.
        TextInputReturnKeyType returnKey = resolution.ReturnKeyType;
        if (returnKey == TextInputReturnKeyType.Default)
        {
            returnKey = resolution.Multiline
                ? TextInputReturnKeyType.Return
                : HasNextFocusable(target)
                    ? TextInputReturnKeyType.Next
                    : TextInputReturnKeyType.Done;
        }

        string surroundingText = string.Empty;
        int selectionStart = 0;
        int selectionEnd = 0;
        if (support.TryGetImeSurroundingText(out ImeSurroundingTextSnapshot snapshot))
        {
            // Bound the text shared with the IME (parity with the Linux path) so a
            // very large editor doesn't push its whole contents on every sync. For
            // ordinary fields the window spans the full text with unchanged offsets.
            if (!ImeTextEncoding.TryCreateUtf8SurroundingWindow(
                    snapshot,
                    ImeTextEncoding.MaximumSurroundingTextUtf8Bytes,
                    out ImeSurroundingTextSnapshot window))
            {
                window = snapshot;
            }

            surroundingText = window.Text ?? string.Empty;
            int a = Math.Clamp(window.CursorIndex, 0, surroundingText.Length);
            int b = Math.Clamp(window.AnchorIndex, 0, surroundingText.Length);
            selectionStart = Math.Min(a, b);
            selectionEnd = Math.Max(a, b);
        }

        return new AndroidImeState(
            Enabled: true,
            ContentType: resolution.ContentType,
            ReturnKeyType: returnKey,
            Multiline: resolution.Multiline,
            ShowSuggestions: resolution.ShowSuggestions,
            AutoCapitalization: resolution.AutoCapitalization,
            Lowercase: resolution.Lowercase,
            Uppercase: resolution.Uppercase,
            SurroundingText: surroundingText,
            SelectionStart: selectionStart,
            SelectionEnd: selectionEnd);
    }

    private static bool HasNextFocusable(UIElement target)
    {
        DependencyObject? next = FocusService.PredictFocus(target, FocusNavigationDirection.Next);
        return next != null && !ReferenceEquals(next, target);
    }

    /// <summary>Applies IME composition (pre-edit) text from the Android input connection.</summary>
    internal void InjectAndroidImeComposition(string compositionText, int caretOffset)
    {
        _androidComposingText = compositionText ?? string.Empty;
        if (!InputMethod.IsComposing)
            InputMethod.StartComposition();
        InputMethod.UpdateComposition(
            _androidComposingText,
            Math.Clamp(caretOffset, 0, _androidComposingText.Length));
    }

    /// <summary>Commits final text from the Android input connection.</summary>
    internal void InjectAndroidImeCommit(string text)
    {
        string result = text ?? string.Empty;
        _androidComposingText = string.Empty;

        // OnImeCompositionEnd only clears the inline pre-edit; the actual text is
        // inserted through the char-input path, matching the Linux CompositionEnd.
        if (InputMethod.IsComposing)
            InputMethod.EndComposition(result.Length == 0 ? null : result);
        if (result.Length != 0)
            CommitAndroidImeText(result);
    }

    private void CommitAndroidImeText(string text)
    {
        // The char-input path filters control characters, so a newline committed
        // by the IME (a multiline field's Enter key arrives as commitText("\n"))
        // would be dropped. Deliver newlines as Enter key presses instead — the
        // editor's AcceptsReturn logic then inserts them — and the rest as text.
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c != '\n' && c != '\r')
                continue;

            if (i > start)
                _inputDispatcher.HandleCharInput(text[start..i], Environment.TickCount);

            Key enterKey = KeyInterop.KeyFromVirtualKey(0x0D);
            _inputDispatcher.HandleKeyDown(enterKey, ModifierKeys.None, false, Environment.TickCount);
            _inputDispatcher.HandleKeyUp(enterKey, ModifierKeys.None, Environment.TickCount);

            if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                i++;
            start = i + 1;
        }

        if (start < text.Length)
            _inputDispatcher.HandleCharInput(text[start..], Environment.TickCount);
    }

    /// <summary>Finishes composition, committing the current pre-edit text as-is.</summary>
    internal void InjectAndroidImeFinishComposing()
    {
        string result = _androidComposingText;
        _androidComposingText = string.Empty;

        // Only an active composition may be committed here. If composition already
        // ended elsewhere (focus change, IsReadOnly toggle, cancel), the tracked
        // pre-edit is stale and finishing must be a no-op — otherwise a routine
        // finishComposingText() would re-insert it into the current editor.
        if (!InputMethod.IsComposing)
            return;

        InputMethod.EndComposition(result.Length == 0 ? null : result);
        if (result.Length != 0)
            _inputDispatcher.HandleCharInput(result, Environment.TickCount);
    }

    /// <summary>
    /// Deletes text around the cursor per the Android input connection. Counts are
    /// UTF-16 code units; they are converted to the editor's UTF-8 delete contract.
    /// </summary>
    internal void InjectAndroidImeDeleteSurrounding(int beforeChars, int afterChars)
    {
        if (!TryGetImeTarget(out _, out IImeSupport? support) || support == null)
            return;
        if (!support.TryGetImeSurroundingText(out ImeSurroundingTextSnapshot snap))
            return;

        string text = snap.Text ?? string.Empty;
        int selStart = Math.Clamp(Math.Min(snap.CursorIndex, snap.AnchorIndex), 0, text.Length);
        int selEnd = Math.Clamp(Math.Max(snap.CursorIndex, snap.AnchorIndex), 0, text.Length);

        // Android's deleteSurroundingText deletes around — but never inside — the
        // selection. The editor's shared delete contract (Wayland semantics) also
        // removes the selection, so restrict this to a collapsed caret where the
        // two agree; a selected range is deleted via key events instead.
        if (selStart != selEnd)
            return;

        int caret = selStart;
        int beforeStart = Math.Clamp(caret - Math.Max(0, beforeChars), 0, text.Length);
        int afterEnd = Math.Clamp(caret + Math.Max(0, afterChars), 0, text.Length);

        int beforeBytes = ImeTextEncoding.GetUtf8ByteOffset(text, caret) -
            ImeTextEncoding.GetUtf8ByteOffset(text, beforeStart);
        int afterBytes = ImeTextEncoding.GetUtf8ByteOffset(text, afterEnd) -
            ImeTextEncoding.GetUtf8ByteOffset(text, caret);

        _ = support.DeleteImeSurroundingText(Math.Max(0, beforeBytes), Math.Max(0, afterBytes));
    }

    /// <summary>Runs the on-screen keyboard's action key on the focused editor.</summary>
    internal void InjectAndroidImeEditorAction(TextInputReturnKeyType action)
    {
        switch (action)
        {
            case TextInputReturnKeyType.Next:
                MoveAndroidImeFocus(FocusNavigationDirection.Next);
                break;

            case TextInputReturnKeyType.Previous:
                MoveAndroidImeFocus(FocusNavigationDirection.Previous);
                break;

            default:
                // Done / Go / Send / Search / Return: raise Enter so any handler
                // bound to it (submit, search command) runs. The controller hides
                // the keyboard for these terminal actions on the Android side.
                Key enterKey = KeyInterop.KeyFromVirtualKey(0x0D);
                _inputDispatcher.HandleKeyDown(enterKey, ModifierKeys.None, false, Environment.TickCount);
                _inputDispatcher.HandleKeyUp(enterKey, ModifierKeys.None, Environment.TickCount);
                break;
        }
    }

    private static void MoveAndroidImeFocus(FocusNavigationDirection direction)
    {
        if (Keyboard.FocusedElement is UIElement current)
            _ = FocusService.MoveFocus(current, direction);
    }

    private void OnMouseMove(nint wParam, nint lParam)
    {
        UpdateNativeCaptionForSnapHover(false);
        var position = GetMousePosition(lParam);
        var (left, middle, right, xButton1, xButton2) = GetMouseButtonStates(wParam);
        var modifiers = GetModifierKeys();
        var buttons = new MouseButtonStates
        {
            Left = left, Middle = middle, Right = right,
            XButton1 = xButton1, XButton2 = xButton2
        };
        _inputDispatcher.HandleMouseMove(position, buttons, modifiers, Environment.TickCount);
    }

    private void RaiseMouseLeaveChain(UIElement oldElement, UIElement? newElement, int timestamp)
    {
        // Build the ancestor chain of the new element for comparison
        HashSet<UIElement> newAncestors = [];
        Visual? current = newElement;
        while (current != null)
        {
            if (current is UIElement uiElement)
            {
                _ = newAncestors.Add(uiElement);
            }

            current = current.VisualParent;
        }

        // Raise MouseLeave for elements that are no longer under the mouse
        current = oldElement;
        while (current != null)
        {
            if (current is UIElement uiElement)
            {
                if (newAncestors.Contains(uiElement))
                {
                    break; // Stop at common ancestor
                }

                uiElement.SetIsMouseOver(false);
                MouseEventArgs args = new(MouseLeaveEvent) { Source = uiElement };
                uiElement.RaiseEvent(args);
            }
            current = current.VisualParent;
        }
    }

    private void RaiseMouseEnterChain(UIElement newElement, UIElement? oldElement, int timestamp)
    {
        // Build the ancestor chain of the old element for comparison
        HashSet<UIElement> oldAncestors = [];
        Visual? current = oldElement;
        while (current != null)
        {
            if (current is UIElement uiElement)
            {
                _ = oldAncestors.Add(uiElement);
            }

            current = current.VisualParent;
        }

        // Collect elements that need MouseEnter (in reverse order, from ancestor to descendant)
        List<UIElement> enterElements = [];
        current = newElement;
        while (current != null)
        {
            if (current is UIElement uiElement)
            {
                if (oldAncestors.Contains(uiElement))
                {
                    break; // Stop at common ancestor
                }

                enterElements.Add(uiElement);
            }
            current = current.VisualParent;
        }

        // Raise MouseEnter from ancestor to descendant
        for (int i = enterElements.Count - 1; i >= 0; i--)
        {
            var uiElement = enterElements[i];
            uiElement.SetIsMouseOver(true);
            MouseEventArgs args = new(MouseEnterEvent) { Source = uiElement };
            uiElement.RaiseEvent(args);
        }
    }

    private static void BuildAncestorChain(UIElement start, List<UIElement> chain)
    {
        chain.Clear();

        UIElement? current = start;
        while (current != null)
        {
            chain.Add(current);
            current = current.VisualParent as UIElement;
        }
    }

    private static void ApplyPressedState(List<UIElement> chain, bool isPressed)
    {
        for (int i = 0; i < chain.Count; i++)
        {
            chain[i].SetIsPressed(isPressed);
        }
    }

    private void ActivateMousePressedChain(UIElement target)
    {
        ClearMousePressedChain();
        BuildAncestorChain(target, _mousePressedChain);
        ApplyPressedState(_mousePressedChain, isPressed: true);
    }

    private void ClearMousePressedChain()
    {
        if (_mousePressedChain.Count == 0)
        {
            return;
        }

        ApplyPressedState(_mousePressedChain, isPressed: false);
        _mousePressedChain.Clear();
    }

    private void ActivateKeyboardPressedChain(UIElement target)
    {
        ClearKeyboardPressedChain();
        BuildAncestorChain(target, _keyboardPressedChain);
        ApplyPressedState(_keyboardPressedChain, isPressed: true);
        _keyboardPressActive = true;
    }

    private void ClearKeyboardPressedChain()
    {
        if (_keyboardPressedChain.Count == 0 && !_keyboardPressActive)
        {
            return;
        }

        ApplyPressedState(_keyboardPressedChain, isPressed: false);
        _keyboardPressedChain.Clear();
        _keyboardPressActive = false;
    }

    private void ClearPressedChains()
    {
        ClearMousePressedChain();
        ClearKeyboardPressedChain();
    }

    private void OnMouseButtonDown(MouseButton button, nint wParam, nint lParam, int clickCount = 1)
    {
        var position = GetMousePosition(lParam);
        var (left, middle, right, xButton1, xButton2) = GetMouseButtonStates(wParam);
        var modifiers = GetModifierKeys();
        var buttons = new MouseButtonStates
        {
            Left = left, Middle = middle, Right = right,
            XButton1 = xButton1, XButton2 = xButton2
        };
        _inputDispatcher.HandleMouseDown(button, position, buttons, modifiers, clickCount, Environment.TickCount);
    }

    private void OnMouseButtonUp(MouseButton button, nint wParam, nint lParam)
    {
        var position = GetMousePosition(lParam);
        var (left, middle, right, xButton1, xButton2) = GetMouseButtonStates(wParam);
        var modifiers = GetModifierKeys();
        var buttons = new MouseButtonStates
        {
            Left = left, Middle = middle, Right = right,
            XButton1 = xButton1, XButton2 = xButton2
        };
        _inputDispatcher.HandleMouseUp(button, position, buttons, modifiers, Environment.TickCount);
    }

    private void UpdateMouseOverState(UIElement? newMouseOverElement, int timestamp)
    {
        if (newMouseOverElement == _lastMouseOverElement)
        {
            return;
        }

        if (_lastMouseOverElement != null)
        {
            RaiseMouseLeaveChain(_lastMouseOverElement, newMouseOverElement, timestamp);
        }

        if (newMouseOverElement != null)
        {
            RaiseMouseEnterChain(newMouseOverElement, _lastMouseOverElement, timestamp);
        }

        _lastMouseOverElement = newMouseOverElement;
    }

    private MenuItem? HitTopLevelMenuItemBehindOverlay(Point windowPosition)
    {
        var hitElement = HitIgnoringOverlay(windowPosition)?.VisualHit as UIElement;
        return FindTopLevelMenuItemAncestor(hitElement);
    }

    private HitTestResult? HitIgnoringOverlay(Point windowPosition)
    {
        // Window.GetVisualChild order is topmost-last, so iterate reverse to preserve hit-test priority.
        for (int i = VisualChildrenCount - 1; i >= 0; i--)
        {
            if (GetVisualChild(i) is not FrameworkElement fe || fe == OverlayLayer)
            {
                continue;
            }

            var hit = fe.HitTest(windowPosition);
            if (hit != null)
            {
                return hit;
            }
        }

        return null;
    }

    private UIElement? HitTestElement(Point windowPosition, string source = "hit-test")
    {
        // Bring layout up to date before reading any element's _visualBounds /
        // _cachedScreenOffset. Mirrors WPF's MouseDevice.Synchronize →
        // ContextLayoutManager.UpdateLayout pattern: an input event that arrives
        // between an InvalidateArrange call and the next render frame would
        // otherwise hit-test against stale geometry (the bug that forced the
        // previous TryHitTestCachedSubtree fast path to be disabled).
        EnsureLayoutValidForInput();
        return HitTestArrangedTree(windowPosition);
    }

    private UIElement? HitTestArrangedTree(Point windowPosition)
    {
        long generation = _layoutManager.Generation;
        // Physical scroll translation can move content without a queued layout
        // pass, so the layout generation alone does not validate the hit.
        long screenOffsetEpoch = UIElement.ScreenOffsetEpoch;
        // Popup/modal roots can be attached to OverlayLayer between two input messages without
        // changing the owner's normal content-layout generation.  Never reuse an underlying-tree
        // hit while an overlay is active; the overlay must receive first hit-test priority.
        bool overlayRequiresFreshHit = OverlayLayer.HasPopupRoots ||
                                       OverlayLayer.HasModalRoots ||
                                       ActiveInPlaceDialogs.Count != 0;
        if (!overlayRequiresFreshHit &&
            generation == _hitMemoLayoutGeneration &&
            screenOffsetEpoch == _hitMemoScreenOffsetEpoch &&
            UIElement.HitTestEpoch == _hitMemoHitTestEpoch &&
            _hitMemoPoint == windowPosition &&
            (_hitMemoElement == null || IsElementAttachedToThisWindow(_hitMemoElement)))
        {
            return _hitMemoElement;
        }

        var hitElement = HitTest(windowPosition)?.VisualHit as UIElement;

        _hitMemoLayoutGeneration = generation;
        _hitMemoScreenOffsetEpoch = screenOffsetEpoch;
        _hitMemoHitTestEpoch = UIElement.HitTestEpoch;
        _hitMemoPoint = windowPosition;
        _hitMemoElement = hitElement;

        return hitElement;
    }

    private bool IsElementAttachedToThisWindow(UIElement element)
    {
        for (Visual? current = element; current != null; current = current.VisualParent)
        {
            if (ReferenceEquals(current, this))
                return true;
        }

        return false;
    }

    // Flush any queued measure/arrange so input handlers see the same layout
    // the next render will. No-op when the window is closing or the queue is
    // empty — the common steady-state path stays free of layout work.
    internal void EnsureLayoutValidForInput()
    {
        if (_isClosing || Handle == nint.Zero)
            return;

        if (!_layoutManager.HasPendingLayout && !_isFirstLayout)
            return;

        UpdateLayout();
    }

    private static MenuItem? FindTopLevelMenuItemAncestor(UIElement? element)
    {
        var current = element;
        while (current != null)
        {
            if (current is MenuItem menuItem
                && menuItem.VisualParent is Panel panel
                && panel.VisualParent is Menu)
            {
                return menuItem;
            }

            current = current.VisualParent as UIElement;
        }

        return null;
    }

    // Light dismiss is now handled by OverlayLayer.TryHandleLightDismiss()

    private void OnMouseWheel(nint wParam, nint lParam)
    {
        // WM_MOUSEWHEEL lParam contains SCREEN coordinates (physical pixels).
        int screenX = (short)(lParam.ToInt64() & 0xFFFF);
        int screenY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        POINT pt = new() { X = screenX, Y = screenY };
        _ = ScreenToClient(Handle, ref pt);
        Point position = new(pt.X / _dpiScale, pt.Y / _dpiScale);

        int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
        var (left, middle, right, xButton1, xButton2) = GetMouseButtonStates(wParam);
        var modifiers = GetModifierKeys();
        var buttons = new MouseButtonStates
        {
            Left = left, Middle = middle, Right = right,
            XButton1 = xButton1, XButton2 = xButton2
        };
        _inputDispatcher.HandleMouseWheel(position, delta, buttons, modifiers, Environment.TickCount);
    }

    private void OnPointerMessage(uint msg, nint wParam, nint lParam)
    {
        if (!Win32PointerInterop.TryGetPointerData(Handle, wParam, _dpiScale, out var pointerData))
            return;
        if (pointerData.Kind == PointerInputKind.Mouse)
            return;

        bool isDown = msg == Win32PointerInterop.WM_POINTERDOWN;
        bool isUp = msg == Win32PointerInterop.WM_POINTERUP;
        _inputDispatcher.HandlePointerInput(pointerData, isDown, isUp, Environment.TickCount);
    }

    private void OnPointerWheel(nint wParam, nint lParam)
    {
        if (!Win32PointerInterop.TryGetPointerData(Handle, wParam, _dpiScale, out var pointerData))
            return;
        if (pointerData.Kind == PointerInputKind.Mouse)
            return;
        _inputDispatcher.HandlePointerWheel(pointerData, Environment.TickCount);
    }

    private void OnPointerCaptureChanged(nint wParam)
    {
        uint pointerId = Win32PointerInterop.GetPointerId(wParam);
        _inputDispatcher.HandlePointerCaptureChanged(pointerId, Environment.TickCount);
    }

    private void DispatchTouchSourcePipeline(
        UIElement target,
        PointerInputData pointerData,
        bool isDown,
        bool isUp,
        int timestamp,
        ref bool sourceHandled,
        ref bool sourceCanceled)
    {
        TouchDevice touchDevice = isDown
            ? Touch.RegisterTouchPoint((int)pointerData.PointerId, pointerData.Position, target)
            : Touch.GetDevice((int)pointerData.PointerId) ?? Touch.RegisterTouchPoint((int)pointerData.PointerId, pointerData.Position, target);

        touchDevice.UpdatePosition(pointerData.Position);
        touchDevice.SetDirectlyOver(target);

        // --- Touch → Stylus promotion ---
        // Feed touch input through the RealTimeStylus / StylusPlugIn pipeline so that
        // controls like InkCanvas (which rely on StylusPlugIns) work with touch.
        PromoteTouchToStylus(target, pointerData, isDown, isUp, timestamp);

        RoutedEvent previewEvent = isDown ? PreviewTouchDownEvent : (isUp ? PreviewTouchUpEvent : PreviewTouchMoveEvent);
        RoutedEvent bubbleEvent = isDown ? TouchDownEvent : (isUp ? TouchUpEvent : TouchMoveEvent);

        TouchEventArgs previewArgs = new(touchDevice, timestamp) { RoutedEvent = previewEvent };
        target.RaiseEvent(previewArgs);

        sourceHandled |= previewArgs.Handled;
        sourceCanceled |= previewArgs.Cancel;

        if (!previewArgs.Handled)
        {
            TouchEventArgs bubbleArgs = new(touchDevice, timestamp) { RoutedEvent = bubbleEvent };
            target.RaiseEvent(bubbleArgs);
            sourceHandled |= bubbleArgs.Handled;
            sourceCanceled |= bubbleArgs.Cancel;
        }

        if (isUp || sourceCanceled)
        {
            touchDevice.DeactivateForManager();
            Touch.UnregisterTouchPoint((int)pointerData.PointerId);

            // Clean up the promoted stylus device.
            _activeStylusDevices.Remove(pointerData.PointerId);
        }
    }

    /// <summary>
    /// Promotes a touch pointer into the Stylus pipeline so that StylusPlugIns
    /// (DynamicRenderer, InkCollectionStylusPlugIn, etc.) receive the input.
    /// </summary>
    private void PromoteTouchToStylus(
        UIElement target,
        PointerInputData pointerData,
        bool isDown,
        bool isUp,
        int timestamp)
    {
        if (!_activeStylusDevices.TryGetValue(pointerData.PointerId, out var stylusDevice))
        {
            stylusDevice = StylusDevice.ForTouch(pointerData.PointerId);
            _activeStylusDevices[pointerData.PointerId] = stylusDevice;
        }

        var properties = pointerData.Point.Properties;
        float pressure = properties.Pressure;

        stylusDevice.UpdateState(
            pointerData.Position,
            pointerData.StylusPoints,
            inAir: !pointerData.Point.IsInContact,
            inverted: false,
            inRange: pointerData.IsInRange,
            barrelPressed: false,
            eraserPressed: false,
            directlyOver: target);

        StylusInputAction inputAction = ResolveStylusInputAction(isDown, isUp, pointerData.Point.IsInContact);
        RealTimeStylusProcessResult processResult = _realTimeStylus.Process(
            pointerData.PointerId,
            target,
            inputAction,
            stylusDevice.GetStylusPoints(target),
            timestamp,
            inAir: !pointerData.Point.IsInContact,
            inRange: pointerData.IsInRange,
            barrelButtonPressed: false,
            eraserPressed: false,
            inverted: false,
            pointerCanceled: pointerData.IsCanceled);

        // Update stylus device with any modifications made by plugins.
        stylusDevice.UpdateState(
            pointerData.Position,
            processResult.RawStylusInput.GetStylusPoints(),
            inAir: !pointerData.Point.IsInContact,
            inverted: false,
            inRange: pointerData.IsInRange,
            barrelPressed: false,
            eraserPressed: false,
            directlyOver: target);

        // Raise Stylus RoutedEvents (Preview + Bubble) so handlers see touch as stylus.
        RoutedEvent previewEvent = isDown ? PreviewStylusDownEvent : (isUp ? PreviewStylusUpEvent : PreviewStylusMoveEvent);
        RoutedEvent bubbleEvent = isDown ? StylusDownEvent : (isUp ? StylusUpEvent : StylusMoveEvent);

        StylusEventArgs previewArgs = CreateStylusEventArgs(stylusDevice, timestamp, previewEvent, isDown);
        target.RaiseEvent(previewArgs);

        if (!previewArgs.Handled && !processResult.Canceled)
        {
            StylusEventArgs bubbleArgs = CreateStylusEventArgs(stylusDevice, timestamp, bubbleEvent, isDown);
            target.RaiseEvent(bubbleArgs);
        }

        _realTimeStylus.QueueProcessedCallbacks(processResult);
    }

    private void DispatchStylusSourcePipeline(
        UIElement target,
        PointerInputData pointerData,
        bool isDown,
        bool isUp,
        int timestamp,
        ref bool sourceHandled,
        ref bool sourceCanceled)
    {
        if (!_activeStylusDevices.TryGetValue(pointerData.PointerId, out var stylusDevice))
        {
            stylusDevice = new StylusDevice((int)pointerData.PointerId);
            _activeStylusDevices[pointerData.PointerId] = stylusDevice;
        }

        Tablet.CurrentStylusDevice = stylusDevice;

        var properties = pointerData.Point.Properties;
        stylusDevice.UpdateState(
            pointerData.Position,
            pointerData.StylusPoints,
            inAir: !pointerData.Point.IsInContact,
            inverted: properties.IsInverted,
            inRange: pointerData.IsInRange,
            barrelPressed: properties.IsBarrelButtonPressed,
            eraserPressed: properties.IsEraser,
            directlyOver: target);

        StylusInputAction inputAction = ResolveStylusInputAction(isDown, isUp, pointerData.Point.IsInContact);
        RealTimeStylusProcessResult processResult = _realTimeStylus.Process(
            pointerData.PointerId,
            target,
            inputAction,
            stylusDevice.GetStylusPoints(target),
            timestamp,
            inAir: !pointerData.Point.IsInContact,
            inRange: pointerData.IsInRange,
            barrelButtonPressed: properties.IsBarrelButtonPressed,
            eraserPressed: properties.IsEraser,
            inverted: properties.IsInverted,
            pointerCanceled: pointerData.IsCanceled);

        stylusDevice.UpdateState(
            pointerData.Position,
            processResult.RawStylusInput.GetStylusPoints(),
            inAir: !pointerData.Point.IsInContact,
            inverted: properties.IsInverted,
            inRange: pointerData.IsInRange,
            barrelPressed: properties.IsBarrelButtonPressed,
            eraserPressed: properties.IsEraser,
            directlyOver: target);

        RaiseStylusExtendedEvents(target, stylusDevice, timestamp, inputAction, processResult);

        RoutedEvent previewEvent = isDown ? PreviewStylusDownEvent : (isUp ? PreviewStylusUpEvent : PreviewStylusMoveEvent);
        RoutedEvent bubbleEvent = isDown ? StylusDownEvent : (isUp ? StylusUpEvent : StylusMoveEvent);

        StylusEventArgs previewArgs = CreateStylusEventArgs(stylusDevice, timestamp, previewEvent, isDown);
        target.RaiseEvent(previewArgs);

        sourceHandled |= previewArgs.Handled;
        sourceCanceled |= previewArgs.Cancel || processResult.Canceled;

        if (!previewArgs.Handled && !processResult.Canceled)
        {
            StylusEventArgs bubbleArgs = CreateStylusEventArgs(stylusDevice, timestamp, bubbleEvent, isDown);
            target.RaiseEvent(bubbleArgs);
            sourceHandled |= bubbleArgs.Handled;
            sourceCanceled |= bubbleArgs.Cancel;
        }

        _realTimeStylus.QueueProcessedCallbacks(processResult);

        if (isUp || sourceCanceled || processResult.SessionEnded)
        {
            _activeStylusDevices.Remove(pointerData.PointerId);
            if (ReferenceEquals(Tablet.CurrentStylusDevice, stylusDevice))
            {
                Tablet.CurrentStylusDevice = null;
            }
        }
    }

    private static StylusInputAction ResolveStylusInputAction(bool isDown, bool isUp, bool isInContact)
    {
        if (isDown)
        {
            return StylusInputAction.Down;
        }

        if (isUp)
        {
            return StylusInputAction.Up;
        }

        return isInContact ? StylusInputAction.Move : StylusInputAction.InAirMove;
    }

    private static StylusEventArgs CreateStylusEventArgs(StylusDevice stylusDevice, int timestamp, RoutedEvent routedEvent, bool isDown)
    {
        StylusEventArgs args = isDown
            ? new StylusDownEventArgs(stylusDevice, timestamp)
            : new StylusEventArgs(stylusDevice, timestamp);
        args.RoutedEvent = routedEvent;
        return args;
    }

    private static StylusButton? GetBarrelButton(StylusDevice stylusDevice)
    {
        foreach (var button in stylusDevice.StylusButtons)
        {
            if (button.Name.Equals("Barrel", StringComparison.OrdinalIgnoreCase))
            {
                return button;
            }
        }

        return stylusDevice.StylusButtons.Count > 0 ? stylusDevice.StylusButtons[0] : null;
    }

    private static void RaiseStylusSimpleEvent(UIElement target, StylusDevice stylusDevice, int timestamp, RoutedEvent routedEvent)
    {
        var args = new StylusEventArgs(stylusDevice, timestamp) { RoutedEvent = routedEvent };
        target.RaiseEvent(args);
    }

    private static void RaiseStylusSystemGestureEvent(UIElement target, StylusDevice stylusDevice, int timestamp, SystemGesture gesture)
    {
        var args = new StylusSystemGestureEventArgs(stylusDevice, timestamp, gesture)
        {
            RoutedEvent = StylusSystemGestureEvent
        };
        target.RaiseEvent(args);
    }

    private static void RaiseStylusButtonEvent(UIElement target, StylusDevice stylusDevice, int timestamp, RoutedEvent routedEvent)
    {
        StylusButton? button = GetBarrelButton(stylusDevice);
        if (button == null)
        {
            return;
        }

        var args = new StylusButtonEventArgs(stylusDevice, timestamp, button)
        {
            RoutedEvent = routedEvent
        };
        target.RaiseEvent(args);
    }

    private static void RaiseStylusExtendedEvents(
        UIElement target,
        StylusDevice stylusDevice,
        int timestamp,
        StylusInputAction inputAction,
        RealTimeStylusProcessResult processResult)
    {
        if (processResult.LeftElement && processResult.PreviousTarget != null)
        {
            RaiseStylusSimpleEvent(processResult.PreviousTarget, stylusDevice, timestamp, StylusLeaveEvent);
        }

        if (processResult.EnteredElement)
        {
            RaiseStylusSimpleEvent(target, stylusDevice, timestamp, StylusEnterEvent);
        }

        if (processResult.EnteredRange)
        {
            RaiseStylusSimpleEvent(target, stylusDevice, timestamp, StylusInRangeEvent);
            RaiseStylusSystemGestureEvent(target, stylusDevice, timestamp, SystemGesture.HoverEnter);
        }

        if (processResult.ExitedRange)
        {
            RaiseStylusSimpleEvent(processResult.PreviousTarget ?? target, stylusDevice, timestamp, StylusOutOfRangeEvent);
            RaiseStylusSystemGestureEvent(processResult.PreviousTarget ?? target, stylusDevice, timestamp, SystemGesture.HoverLeave);
        }

        if (processResult.BarrelButtonDown)
        {
            RaiseStylusButtonEvent(target, stylusDevice, timestamp, StylusButtonDownEvent);
        }

        if (processResult.BarrelButtonUp)
        {
            RaiseStylusButtonEvent(target, stylusDevice, timestamp, StylusButtonUpEvent);
        }

        switch (inputAction)
        {
            case StylusInputAction.Down:
                RaiseStylusSystemGestureEvent(
                    target,
                    stylusDevice,
                    timestamp,
                    stylusDevice.StylusButtons.Count > 0 && stylusDevice.StylusButtons[0].StylusButtonState == StylusButtonState.Down
                        ? SystemGesture.RightTap
                        : SystemGesture.Tap);
                RaiseStylusSystemGestureEvent(target, stylusDevice, timestamp, SystemGesture.HoldEnter);
                break;

            case StylusInputAction.Move:
                RaiseStylusSystemGestureEvent(
                    target,
                    stylusDevice,
                    timestamp,
                    stylusDevice.StylusButtons.Count > 0 && stylusDevice.StylusButtons[0].StylusButtonState == StylusButtonState.Down
                        ? SystemGesture.RightDrag
                        : SystemGesture.Drag);
                break;

            case StylusInputAction.InAirMove:
                RaiseStylusSimpleEvent(target, stylusDevice, timestamp, StylusInAirMoveEvent);
                break;

            case StylusInputAction.Up:
                RaiseStylusSystemGestureEvent(target, stylusDevice, timestamp, SystemGesture.HoldLeave);
                break;
        }
    }

    private void DispatchManipulationPipeline(
        UIElement target,
        PointerInputData pointerData,
        bool isDown,
        bool isUp,
        bool sourceHandled,
        int timestamp)
    {
        PointerManipulationSession? existingSession = null;
        if (!isDown && !_activeManipulationSessions.TryGetValue(pointerData.PointerId, out existingSession))
            return;

        if (isDown)
        {
            if (sourceHandled || !target.IsManipulationEnabled)
                return;

            if (!RaiseManipulationStartingPipeline(target))
                return;

            RaiseManipulationStartedPipeline(target, pointerData.Point.Position, timestamp);
            _activeManipulationSessions[pointerData.PointerId] = new PointerManipulationSession(target, pointerData.Point.Position, timestamp);
            return;
        }

        if (existingSession == null)
            return;

        if (isUp)
        {
            RaiseManipulationInertiaStartingPipeline(existingSession, timestamp);
            RaiseManipulationCompletedPipeline(existingSession, isInertial: false, timestamp);
            _activeManipulationSessions.Remove(pointerData.PointerId);
            return;
        }

        if (sourceHandled)
            return;

        RaiseManipulationDeltaPipeline(existingSession, pointerData.Point.Position, timestamp);
    }

    private bool RaiseManipulationStartingPipeline(UIElement target)
    {
        ManipulationStartingEventArgs previewArgs = new()
        {
            RoutedEvent = PreviewManipulationStartingEvent,
            ManipulationContainer = target,
            Mode = ManipulationModes.All
        };
        target.RaiseEvent(previewArgs);
        if (previewArgs.CancelRequested)
            return false;

        if (!previewArgs.Handled)
        {
            ManipulationStartingEventArgs bubbleArgs = new()
            {
                RoutedEvent = ManipulationStartingEvent,
                ManipulationContainer = previewArgs.ManipulationContainer ?? target,
                Mode = previewArgs.Mode,
                Pivot = previewArgs.Pivot,
                IsSingleTouchEnabled = previewArgs.IsSingleTouchEnabled
            };
            target.RaiseEvent(bubbleArgs);
            if (bubbleArgs.CancelRequested)
                return false;
        }

        return true;
    }

    private static void RaiseManipulationStartedPipeline(UIElement target, Point origin, int timestamp)
    {
        ManipulationStartedEventArgs previewArgs = new()
        {
            RoutedEvent = PreviewManipulationStartedEvent,
            ManipulationContainer = target,
            ManipulationOrigin = origin
        };
        target.RaiseEvent(previewArgs);

        if (!previewArgs.Handled)
        {
            ManipulationStartedEventArgs bubbleArgs = new()
            {
                RoutedEvent = ManipulationStartedEvent,
                ManipulationContainer = target,
                ManipulationOrigin = origin
            };
            target.RaiseEvent(bubbleArgs);
        }
    }

    private static void RaiseManipulationDeltaPipeline(PointerManipulationSession session, Point currentPoint, int timestamp)
    {
        Vector deltaTranslation = currentPoint - session.LastPoint;
        int dt = Math.Max(1, timestamp - session.LastTimestamp);
        Vector velocity = new(deltaTranslation.X / dt, deltaTranslation.Y / dt);
        Vector cumulative = session.CumulativeTranslation + deltaTranslation;

        ManipulationDelta delta = CreateManipulationDelta(deltaTranslation);
        ManipulationDelta cumulativeDelta = CreateManipulationDelta(cumulative);
        ManipulationVelocities velocities = new()
        {
            LinearVelocity = velocity,
            AngularVelocity = 0,
            ExpansionVelocity = Vector.Zero
        };

        ManipulationDeltaEventArgs previewArgs = new()
        {
            RoutedEvent = PreviewManipulationDeltaEvent,
            ManipulationContainer = session.Target,
            ManipulationOrigin = session.Origin,
            DeltaManipulation = delta,
            CumulativeManipulation = cumulativeDelta,
            Velocities = velocities,
            IsInertial = false
        };
        session.Target.RaiseEvent(previewArgs);

        if (!previewArgs.Handled)
        {
            ManipulationDeltaEventArgs bubbleArgs = new()
            {
                RoutedEvent = ManipulationDeltaEvent,
                ManipulationContainer = session.Target,
                ManipulationOrigin = session.Origin,
                DeltaManipulation = delta,
                CumulativeManipulation = cumulativeDelta,
                Velocities = velocities,
                IsInertial = false
            };
            session.Target.RaiseEvent(bubbleArgs);
        }

        session.LastPoint = currentPoint;
        session.LastTimestamp = timestamp;
        session.CumulativeTranslation = cumulative;
        session.LastVelocity = velocity;
    }

    private static void RaiseManipulationInertiaStartingPipeline(PointerManipulationSession session, int timestamp)
    {
        if (session.LastVelocity.Length <= 0.01)
            return;

        ManipulationVelocities velocities = new()
        {
            LinearVelocity = session.LastVelocity,
            AngularVelocity = 0,
            ExpansionVelocity = Vector.Zero
        };

        ManipulationInertiaStartingEventArgs previewArgs = new()
        {
            RoutedEvent = PreviewManipulationInertiaStartingEvent,
            ManipulationContainer = session.Target,
            ManipulationOrigin = session.Origin,
            InitialVelocities = velocities
        };
        session.Target.RaiseEvent(previewArgs);

        if (!previewArgs.Handled)
        {
            ManipulationInertiaStartingEventArgs bubbleArgs = new()
            {
                RoutedEvent = ManipulationInertiaStartingEvent,
                ManipulationContainer = session.Target,
                ManipulationOrigin = session.Origin,
                InitialVelocities = velocities,
                TranslationBehavior = previewArgs.TranslationBehavior,
                RotationBehavior = previewArgs.RotationBehavior,
                ExpansionBehavior = previewArgs.ExpansionBehavior
            };
            session.Target.RaiseEvent(bubbleArgs);
        }
    }

    private static void RaiseManipulationCompletedPipeline(PointerManipulationSession session, bool isInertial, int timestamp)
    {
        ManipulationDelta total = CreateManipulationDelta(session.CumulativeTranslation);
        ManipulationVelocities velocities = new()
        {
            LinearVelocity = session.LastVelocity,
            AngularVelocity = 0,
            ExpansionVelocity = Vector.Zero
        };

        ManipulationCompletedEventArgs previewArgs = new()
        {
            RoutedEvent = PreviewManipulationCompletedEvent,
            ManipulationContainer = session.Target,
            ManipulationOrigin = session.Origin,
            TotalManipulation = total,
            FinalVelocities = velocities,
            IsInertial = isInertial
        };
        session.Target.RaiseEvent(previewArgs);

        if (!previewArgs.Handled)
        {
            ManipulationCompletedEventArgs bubbleArgs = new()
            {
                RoutedEvent = ManipulationCompletedEvent,
                ManipulationContainer = session.Target,
                ManipulationOrigin = session.Origin,
                TotalManipulation = total,
                FinalVelocities = velocities,
                IsInertial = isInertial
            };
            session.Target.RaiseEvent(bubbleArgs);
        }
    }

    private void CancelManipulationSession(uint pointerId, int timestamp)
    {
        if (!_activeManipulationSessions.TryGetValue(pointerId, out var session))
            return;

        ManipulationBoundaryFeedbackEventArgs previewBoundary = new()
        {
            RoutedEvent = PreviewManipulationBoundaryFeedbackEvent,
            ManipulationContainer = session.Target,
            BoundaryFeedback = CreateManipulationDelta(Vector.Zero)
        };
        session.Target.RaiseEvent(previewBoundary);

        if (!previewBoundary.Handled)
        {
            ManipulationBoundaryFeedbackEventArgs bubbleBoundary = new()
            {
                RoutedEvent = ManipulationBoundaryFeedbackEvent,
                ManipulationContainer = session.Target,
                BoundaryFeedback = previewBoundary.BoundaryFeedback
            };
            session.Target.RaiseEvent(bubbleBoundary);
        }

        RaiseManipulationCompletedPipeline(session, isInertial: false, timestamp);
        _activeManipulationSessions.Remove(pointerId);
    }

    private static ManipulationDelta CreateManipulationDelta(Vector translation)
    {
        return new ManipulationDelta
        {
            Translation = translation,
            Rotation = 0,
            Scale = new Vector(1, 1),
            Expansion = Vector.Zero
        };
    }

    private void RaisePointerDownPipeline(UIElement target, PointerPoint point, ModifierKeys modifiers, int timestamp)
    {
        PointerDownEventArgs previewArgs = new(point, modifiers, timestamp) { RoutedEvent = PreviewPointerDownEvent };
        target.RaiseEvent(previewArgs);
        if (previewArgs.Cancel)
        {
            RaisePointerCancelPipeline(target, point, modifiers, timestamp);
            return;
        }

        bool handled = previewArgs.Handled;
        if (!previewArgs.Handled)
        {
            PointerDownEventArgs bubbleArgs = new(point, modifiers, timestamp) { RoutedEvent = PointerDownEvent };
            target.RaiseEvent(bubbleArgs);
            handled = handled || bubbleArgs.Handled || bubbleArgs.Cancel;
            if (bubbleArgs.Cancel)
            {
                RaisePointerCancelPipeline(target, point, modifiers, timestamp);
                return;
            }
        }

        if (!handled)
        {
            PointerPressedEventArgs legacyArgs = new(point, modifiers, timestamp) { RoutedEvent = PointerPressedEvent };
            target.RaiseEvent(legacyArgs);
            if (legacyArgs.Cancel)
            {
                RaisePointerCancelPipeline(target, point, modifiers, timestamp);
            }
        }
    }

    private void RaisePointerMovePipeline(UIElement target, PointerPoint point, ModifierKeys modifiers, int timestamp)
    {
        PointerMoveEventArgs previewArgs = new(point, modifiers, timestamp) { RoutedEvent = PreviewPointerMoveEvent };
        target.RaiseEvent(previewArgs);
        if (previewArgs.Cancel)
        {
            RaisePointerCancelPipeline(target, point, modifiers, timestamp);
            return;
        }

        bool handled = previewArgs.Handled;
        if (!previewArgs.Handled)
        {
            PointerMoveEventArgs bubbleArgs = new(point, modifiers, timestamp) { RoutedEvent = PointerMoveEvent };
            target.RaiseEvent(bubbleArgs);
            handled = handled || bubbleArgs.Handled || bubbleArgs.Cancel;
            if (bubbleArgs.Cancel)
            {
                RaisePointerCancelPipeline(target, point, modifiers, timestamp);
                return;
            }
        }

        if (!handled)
        {
            PointerMovedEventArgs legacyArgs = new(point, modifiers, timestamp) { RoutedEvent = PointerMovedEvent };
            target.RaiseEvent(legacyArgs);
            if (legacyArgs.Cancel)
            {
                RaisePointerCancelPipeline(target, point, modifiers, timestamp);
            }
        }
    }

    private void RaisePointerUpPipeline(UIElement target, PointerPoint point, ModifierKeys modifiers, int timestamp)
    {
        PointerUpEventArgs previewArgs = new(point, modifiers, timestamp) { RoutedEvent = PreviewPointerUpEvent };
        target.RaiseEvent(previewArgs);
        if (previewArgs.Cancel)
        {
            RaisePointerCancelPipeline(target, point, modifiers, timestamp);
            return;
        }

        bool handled = previewArgs.Handled;
        if (!previewArgs.Handled)
        {
            PointerUpEventArgs bubbleArgs = new(point, modifiers, timestamp) { RoutedEvent = PointerUpEvent };
            target.RaiseEvent(bubbleArgs);
            handled = handled || bubbleArgs.Handled || bubbleArgs.Cancel;
            if (bubbleArgs.Cancel)
            {
                RaisePointerCancelPipeline(target, point, modifiers, timestamp);
                return;
            }
        }

        if (!handled)
        {
            PointerReleasedEventArgs legacyArgs = new(point, modifiers, timestamp) { RoutedEvent = PointerReleasedEvent };
            target.RaiseEvent(legacyArgs);
            if (legacyArgs.Cancel)
            {
                RaisePointerCancelPipeline(target, point, modifiers, timestamp);
            }
        }
    }

    private void RaisePointerCancelPipeline(UIElement target, PointerPoint point, ModifierKeys modifiers, int timestamp)
    {
        PointerCancelEventArgs previewArgs = new(point, modifiers, timestamp) { RoutedEvent = PreviewPointerCancelEvent };
        target.RaiseEvent(previewArgs);
        if (!previewArgs.Handled)
        {
            PointerCancelEventArgs bubbleArgs = new(point, modifiers, timestamp) { RoutedEvent = PointerCancelEvent };
            target.RaiseEvent(bubbleArgs);
        }
    }

    private static void RaisePointerWheelPipeline(UIElement target, PointerPoint point, ModifierKeys modifiers, int timestamp)
    {
        PointerWheelChangedEventArgs args = new(point, modifiers, timestamp) { RoutedEvent = PointerEvents.PointerWheelChangedEvent };
        target.RaiseEvent(args);
    }

    private void CleanupPointerSession(uint pointerId)
    {
        _activePointerTargets.Remove(pointerId);
        _lastPointerPoints.Remove(pointerId);
        if (_activeStylusDevices.TryGetValue(pointerId, out var stylusDevice))
        {
            _activeStylusDevices.Remove(pointerId);
            if (ReferenceEquals(Tablet.CurrentStylusDevice, stylusDevice))
            {
                Tablet.CurrentStylusDevice = null;
            }
        }

        _realTimeStylus.CancelSession(pointerId);
        _activeManipulationSessions.Remove(pointerId);

        TouchDevice? touchDevice = Touch.GetDevice((int)pointerId);
        if (touchDevice != null)
        {
            touchDevice.DeactivateForManager();
            Touch.UnregisterTouchPoint((int)pointerId);
        }
    }

    private static PointerPoint CreateMousePointerPoint(
        Point position,
        MouseButtonState left,
        MouseButtonState middle,
        MouseButtonState right,
        MouseButtonState xButton1,
        MouseButtonState xButton2,
        ModifierKeys modifiers,
        int timestamp,
        PointerUpdateKind updateKind,
        int mouseWheelDelta = 0)
    {
        PointerPointProperties properties = new()
        {
            IsLeftButtonPressed = left == MouseButtonState.Pressed,
            IsMiddleButtonPressed = middle == MouseButtonState.Pressed,
            IsRightButtonPressed = right == MouseButtonState.Pressed,
            IsXButton1Pressed = xButton1 == MouseButtonState.Pressed,
            IsXButton2Pressed = xButton2 == MouseButtonState.Pressed,
            MouseWheelDelta = mouseWheelDelta,
            PointerUpdateKind = updateKind,
            IsPrimary = true
        };

        bool isInContact = properties.IsLeftButtonPressed ||
                           properties.IsMiddleButtonPressed ||
                           properties.IsRightButtonPressed ||
                           properties.IsXButton1Pressed ||
                           properties.IsXButton2Pressed;

        return new PointerPoint(
            MousePointerId,
            position,
            PointerDeviceType.Mouse,
            isInContact,
            properties,
            (ulong)timestamp,
            0);
    }

    private static PointerUpdateKind MapMouseButtonToPointerUpdateKind(MouseButton button, bool isPressed)
    {
        return (button, isPressed) switch
        {
            (MouseButton.Left, true) => PointerUpdateKind.LeftButtonPressed,
            (MouseButton.Left, false) => PointerUpdateKind.LeftButtonReleased,
            (MouseButton.Right, true) => PointerUpdateKind.RightButtonPressed,
            (MouseButton.Right, false) => PointerUpdateKind.RightButtonReleased,
            (MouseButton.Middle, true) => PointerUpdateKind.MiddleButtonPressed,
            (MouseButton.Middle, false) => PointerUpdateKind.MiddleButtonReleased,
            (MouseButton.XButton1, true) => PointerUpdateKind.XButton1Pressed,
            (MouseButton.XButton1, false) => PointerUpdateKind.XButton1Released,
            (MouseButton.XButton2, true) => PointerUpdateKind.XButton2Pressed,
            (MouseButton.XButton2, false) => PointerUpdateKind.XButton2Released,
            _ => PointerUpdateKind.Other
        };
    }

    /// <summary>
    /// Extracts mouse position from lParam and converts from physical pixels to DIPs.
    /// For client-area messages (WM_MOUSEMOVE, WM_LBUTTONDOWN, etc.).
    /// </summary>
    private Point GetMousePosition(nint lParam)
    {
        int x = (short)(lParam.ToInt64() & 0xFFFF);
        int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        return new Point(x / _dpiScale, y / _dpiScale);
    }

    private static (MouseButtonState left, MouseButtonState middle, MouseButtonState right, MouseButtonState xButton1, MouseButtonState xButton2) GetMouseButtonStates(nint wParam)
    {
        int flags = (int)wParam.ToInt64();
        return (
            (flags & MK_LBUTTON) != 0 ? MouseButtonState.Pressed : MouseButtonState.Released,
            (flags & MK_MBUTTON) != 0 ? MouseButtonState.Pressed : MouseButtonState.Released,
            (flags & MK_RBUTTON) != 0 ? MouseButtonState.Pressed : MouseButtonState.Released,
            (flags & MK_XBUTTON1) != 0 ? MouseButtonState.Pressed : MouseButtonState.Released,
            (flags & MK_XBUTTON2) != 0 ? MouseButtonState.Pressed : MouseButtonState.Released
        );
    }

    private static ModifierKeys GetModifierKeys()
    {
        ModifierKeys modifiers = ModifierKeys.None;
        if (IsVirtualKeyDown(VK_SHIFT))
        {
            modifiers |= ModifierKeys.Shift;
        }

        if (IsVirtualKeyDown(VK_CONTROL))
        {
            modifiers |= ModifierKeys.Control;
        }

        if (IsVirtualKeyDown(VK_MENU))
        {
            modifiers |= ModifierKeys.Alt;
        }

        return modifiers;
    }

    internal static void SetKeyStateProviderForTesting(Func<int, short>? provider)
    {
        s_getKeyStateProvider = provider ?? GetPlatformKeyState;
    }

    private static bool IsVirtualKeyDown(int nVirtKey)
    {
        return (s_getKeyStateProvider(nVirtKey) & 0x8000) != 0;
    }

    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int nVirtKey);

    private static short GetPlatformKeyState(int virtualKey) =>
        PlatformFactory.IsWindows
            ? GetKeyState(virtualKey)
            : Jalium.UI.Interop.NativeMethods.InputGetKeyState(virtualKey);

    // The native platform ABI preserves the Win32 high-bit/down convention,
    // allowing every modifier and escape-state caller to share this provider.
    private static Func<int, short> s_getKeyStateProvider = GetPlatformKeyState;


    Window IInputDispatcherHost.Self => this;
    nint IInputDispatcherHost.Handle => Handle;
    double IInputDispatcherHost.DpiScale => _dpiScale;

    UIElement? IInputDispatcherHost.HitTestElement(Point windowPosition, string tag) => HitTestElement(windowPosition, tag);

    UIElement? IInputDispatcherHost.HitTestWheelElement(Point windowPosition, bool canDeferSlotLayout) =>
        canDeferSlotLayout && !_isFirstLayout && !_layoutManager.HasPendingLayoutOutsideScrolling
            ? HitTestArrangedTree(windowPosition)
            : HitTestElement(windowPosition, "mouse-wheel");
    HitTestResult? IInputDispatcherHost.HitIgnoringOverlay(Point windowPosition) => HitIgnoringOverlay(windowPosition);

    OverlayLayer IInputDispatcherHost.OverlayLayer => OverlayLayer;
    IReadOnlyList<Popup> IInputDispatcherHost.ActiveExternalPopups => ActiveExternalPopups;
    IReadOnlyList<Popup> IInputDispatcherHost.MouseDismissPopups => OperatingSystem.IsMacOS() ? GetMacOSMousePopupGroup() : ActiveExternalPopups;
    IReadOnlyList<Popup> IInputDispatcherHost.BlockingExternalPopups => OperatingSystem.IsMacOS()
        ? MacOSExternalPopupGroup.Where(p => _macOSHostedPopupRoot == null ||
            !ReferenceEquals(p, _macOSHostedPopupRoot.OwnerPopup) && !p.IsAncestorOfPopupRoot(_macOSHostedPopupRoot)).ToArray()
        : ActiveExternalPopups;
    PopupRoot? IInputDispatcherHost.HostedPopupRoot => _macOSHostedPopupRoot;
    bool IInputDispatcherHost.TryDismissPopupOnEscape(UIElement target) => OperatingSystem.IsMacOS() && TryDismissMacOSFocusedPopup(target);
    ContentDialog? IInputDispatcherHost.ActiveContentDialog => OperatingSystem.IsMacOS() ? MacOSInputDialog : ActiveContentDialog;
    IReadOnlyList<ContentDialog> IInputDispatcherHost.ActiveInPlaceDialogs =>
        OperatingSystem.IsMacOS() ? MacOSInputOwner.ActiveInPlaceDialogs : ActiveInPlaceDialogs;
    UIElement IInputDispatcherHost.KeyboardScopeRoot => OperatingSystem.IsMacOS() ? MacOSInputOwner : this;

    bool IInputDispatcherHost.IsTitleBarVisible() => IsTitleBarVisible();
    TitleBarButton? IInputDispatcherHost.GetTitleBarButtonAtPoint(Point point, double windowWidth) => GetTitleBarButtonAtPoint(point, windowWidth);
    WindowTitleBarStyle IInputDispatcherHost.TitleBarStyle => UsesManagedTitleBar
        ? WindowTitleBarStyle.Custom : WindowTitleBarStyle.Native;
    TitleBar? IInputDispatcherHost.TitleBar => TitleBar;

    UIElement IInputDispatcherHost.GetKeyboardEventTarget() => GetKeyboardEventTarget();
    UIElement? IInputDispatcherHost.GetTextInputTarget() => GetTextInputTarget();
    ContentDialog? IInputDispatcherHost.FindContainingInPlaceDialog() => FindContainingInPlaceDialog();
    Button? IInputDispatcherHost.FindButton(UIElement root, Func<Button, bool> predicate) => FindButton(root, predicate);
    Button? IInputDispatcherHost.FindDefaultOrCancelButton(bool cancel) => OperatingSystem.IsMacOS()
        ? FindMacOSDefaultOrCancelButton(cancel)
        : FindButton((UIElement?)ActiveContentDialog ?? (UIElement?)FindContainingInPlaceDialog() ?? this,
            button => cancel ? button.IsCancel : button.IsDefault);

    bool IInputDispatcherHost.CanOpenDevTools => CanOpenDevTools;

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "DevTools opt-in; only reached via explicit F12 / manual host plumbing.")]
    void IInputDispatcherHost.ToggleDevTools() => ToggleDevTools();

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "DevTools opt-in; production AOT consumers do not invoke this path.")]
    void IInputDispatcherHost.OpenDevTools() => OpenDevTools();

    void IInputDispatcherHost.ActivateDevToolsPicker() => _devToolsWindow?.ActivatePicker();

    bool IInputDispatcherHost.CanToggleDebugHud
        => !_managedTeardownStarted &&
           Jalium.UI.Hosting.DeveloperToolsResolver.IsDebugHudEnabled;

    bool IInputDispatcherHost.DebugHudEnabled
    {
        get => _debugHud.Enabled;
        set => _debugHud.Enabled = !_managedTeardownStarted && value;
    }

    Visibility IInputDispatcherHost.DebugHudOverlayVisibility
    {
        set
        {
            if (_managedTeardownStarted)
            {
                return;
            }

            if (_debugHudOverlay == null && value == Visibility.Visible)
            {
                RequestFullRendering(EmptyRenderingDemand.DeveloperOverlay);
                _debugHudOverlay = new DebugHudOverlay();
                OverlayLayer.AddOverlayChild(_debugHudOverlay);
            }

            if (_debugHudOverlay != null)
            {
                _debugHudOverlay.Visibility = value;
            }
        }
    }

    /// <summary>
    /// Gets the per-window frame history ring buffer used by DevTools for trend plots.
    /// Populated on every completed frame by the render HUD.
    /// </summary>
    public Jalium.UI.Diagnostics.FrameHistory FrameHistory => _debugHud.FrameHistory;

    /// <summary>
    /// Hot-switches the rendering engine (Vello/Impeller/Auto) for this window's render target.
    /// Falls through silently if the render target is not yet created.
    /// </summary>
    public void SetRenderingEngineOverride(Jalium.UI.Interop.RenderingEngine engine)
    {
        if (engine != Jalium.UI.Interop.RenderingEngine.Auto)
        {
            RequestFullRendering(EmptyRenderingDemand.RenderingEngine);
        }
        RenderTarget?.SetRenderingEngine(engine);
        RequestFullInvalidation();
        InvalidateWindow();
    }

    /// <summary>
    /// Returns the active rendering engine for this window, or Auto if no target is bound.
    /// </summary>
    public Jalium.UI.Interop.RenderingEngine CurrentRenderingEngine
        => RenderTarget?.RenderingEngine ?? Jalium.UI.Interop.RenderingEngine.Auto;

    /// <summary>
    /// Returns the active graphics backend (D3D12/Vulkan/Metal/Software).
    /// </summary>
    public Jalium.UI.Interop.RenderBackend CurrentRenderBackend
        => RenderTarget?.Backend ?? Jalium.UI.Interop.RenderBackend.Auto;

    bool IInputDispatcherHost.OnPreviewWindowKeyDown(Key key, ModifierKeys modifiers, bool isRepeat) => IsMacOSPopupHost
        ? MacOSInputOwner.OnPreviewWindowKeyDown(key, modifiers, isRepeat) : OnPreviewWindowKeyDown(key, modifiers, isRepeat) || TryHandleLinuxWindowSystemKey(key, modifiers, isRepeat);
    bool IInputDispatcherHost.OnPreviewWindowKeyUp(Key key, ModifierKeys modifiers) => IsMacOSPopupHost
        ? MacOSInputOwner.OnPreviewWindowKeyUp(key, modifiers) : OnPreviewWindowKeyUp(key, modifiers);
    bool IInputDispatcherHost.OnPreviewWindowMouseDown(MouseButton button, Point position, int clickCount) => IsMacOSPopupHost
        ? MacOSInputOwner.OnPreviewWindowMouseDown(button, GetMacOSOwnerInputPoint(position), clickCount) : OnPreviewWindowMouseDown(button, position, clickCount);
    bool IInputDispatcherHost.OnPreviewWindowMouseUp(MouseButton button, Point position) => IsMacOSPopupHost
        ? MacOSInputOwner.OnPreviewWindowMouseUp(button, GetMacOSOwnerInputPoint(position)) : OnPreviewWindowMouseUp(button, position);
    bool IInputDispatcherHost.OnPreviewWindowMouseMove(Point position) => IsMacOSPopupHost
        ? MacOSInputOwner.OnPreviewWindowMouseMove(GetMacOSOwnerInputPoint(position)) : OnPreviewWindowMouseMove(position);
    bool IInputDispatcherHost.OnPreviewWindowMouseWheel(int delta, Point position) => IsMacOSPopupHost
        ? MacOSInputOwner.OnPreviewWindowMouseWheel(delta, GetMacOSOwnerInputPoint(position)) : OnPreviewWindowMouseWheel(delta, position);

    void IInputDispatcherHost.InvalidateWindow() => InvalidateWindow();
    void IInputDispatcherHost.RequestFullInvalidation() => RequestFullInvalidation();

    bool IInputDispatcherHost.RequestTrackMouseLeave()
    {
        if (!PlatformFactory.IsWindows) return true;
        if (Handle != nint.Zero)
        {
            TRACKMOUSEEVENT tme = new()
            {
                cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<TRACKMOUSEEVENT>(),
                dwFlags = TME_LEAVE,
                hwndTrack = Handle,
                dwHoverTime = 0
            };
            return TrackMouseEvent(ref tme);
        }
        return false;
    }

    void IInputDispatcherHost.SetPlatformCursor(int cursorType)
    {
        _platformWindow?.SetCursor(MapCursorTypeToPlatformShape((CursorType)cursorType));
    }

    Cursor? IInputDispatcherHost.GetWindowChromeCursor(Point position) => GetLinuxWindowChromeCursor(position);

    /// <summary>
    /// Translates the managed <see cref="CursorType"/> enum (28 WPF-parity values)
    /// into the native JaliumCursorShape ABI enum (12 values, jalium_platform.h).
    /// The two enums share no numbering — passing the raw managed value shows the
    /// wrong cursor for nearly every shape (Arrow renders as IBeam, SizeWE hides
    /// the cursor, ...), so every platform-window cursor update must go through
    /// this mapping.
    /// </summary>
    internal static int MapCursorTypeToPlatformShape(CursorType cursorType) => cursorType switch
    {
        CursorType.None => 11,                 // JALIUM_CURSOR_HIDDEN
        CursorType.No => 9,                    // JALIUM_CURSOR_NOT_ALLOWED
        CursorType.AppStarting => 10,          // JALIUM_CURSOR_WAIT (closest match)
        CursorType.Cross => 3,                 // JALIUM_CURSOR_CROSSHAIR
        CursorType.IBeam => 2,                 // JALIUM_CURSOR_IBEAM
        CursorType.SizeAll => 8,               // JALIUM_CURSOR_RESIZE_ALL
        CursorType.SizeNESW => 6,              // JALIUM_CURSOR_RESIZE_NESW
        CursorType.SizeNS => 4,                // JALIUM_CURSOR_RESIZE_NS
        CursorType.SizeNWSE => 7,              // JALIUM_CURSOR_RESIZE_NWSE
        CursorType.SizeWE => 5,                // JALIUM_CURSOR_RESIZE_EW
        CursorType.Wait => 10,                 // JALIUM_CURSOR_WAIT
        CursorType.Hand => 1,                  // JALIUM_CURSOR_HAND
        CursorType.Pen => 3,                   // JALIUM_CURSOR_CROSSHAIR (closest match)
        CursorType.ScrollNS or CursorType.ScrollN or CursorType.ScrollS => 4,
        CursorType.ScrollWE or CursorType.ScrollW or CursorType.ScrollE => 5,
        CursorType.ScrollNW or CursorType.ScrollSE => 7,
        CursorType.ScrollNE or CursorType.ScrollSW => 6,
        CursorType.ScrollAll => 8,             // JALIUM_CURSOR_RESIZE_ALL
        // Arrow, AppStarting fallback, Help, UpArrow, ArrowCD and anything new.
        _ => 0,                                // JALIUM_CURSOR_ARROW
    };

    /// <summary>
    /// Gets the pointer position in global screen coordinates (physical pixels).
    /// Win32 and X11 expose that coordinate space. Wayland exposes only
    /// surface-local pointer-event coordinates, so its native ABI reports
    /// NotSupported and this method returns false; callers must then use the
    /// local coordinates carried by the active input event or disable the
    /// screen-space operation safely.
    /// </summary>
    internal static bool TryGetCursorScreenPoint(out Point screenPoint)
    {
        if (OperatingSystem.IsWindows())
        {
            if (Jalium.UI.Interop.Win32.Win32Methods.GetCursorPos(out var winPoint))
            {
                screenPoint = new Point(winPoint.X, winPoint.Y);
                return true;
            }

            screenPoint = default;
            return false;
        }

        try
        {
            if (Interop.NativeMethods.InputGetCursorPos(out var x, out var y) !=
                JaliumResult.Ok)
            {
                screenPoint = default;
                return false;
            }
            screenPoint = new Point(x, y);
            return true;
        }
        catch (DllNotFoundException)
        {
            screenPoint = default;
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            screenPoint = default;
            return false;
        }
    }

    /// <summary>
    /// Gets this window's rectangle in screen coordinates (physical pixels).
    /// Windows reports the outer frame rect; platform windows report the client
    /// origin plus client size — self-consistent within a platform, which is
    /// what drag-delta math needs.
    /// </summary>
    internal bool TryGetWindowScreenRect(out Rect physicalRect)
    {
        if (OperatingSystem.IsWindows())
        {
            if (Handle != nint.Zero &&
                Jalium.UI.Interop.Win32.Win32Methods.GetWindowRect(Handle, out var rc))
            {
                physicalRect = new Rect(rc.left, rc.top, rc.right - rc.left, rc.bottom - rc.top);
                return true;
            }
        }
        else if (_platformWindow != null)
        {
            _platformWindow.GetPosition(out var x, out var y);
            var width = _platformWindow.GetWidth();
            var height = _platformWindow.GetHeight();
            if (width > 0 && height > 0)
            {
                physicalRect = new Rect(x, y, width, height);
                return true;
            }
        }

        physicalRect = default;
        return false;
    }

    /// <summary>
    /// Gets the screen position (physical pixels) of this window's client-area
    /// origin. Used to translate element rects into screen space.
    /// </summary>
    internal bool TryGetClientOriginOnScreen(out Point screenOrigin)
    {
        if (OperatingSystem.IsWindows())
        {
            if (Handle != nint.Zero)
            {
                var origin = new Jalium.UI.Interop.Win32.POINT { X = 0, Y = 0 };
                if (Jalium.UI.Interop.Win32.Win32Methods.ClientToScreen(Handle, ref origin))
                {
                    screenOrigin = new Point(origin.X, origin.Y);
                    return true;
                }
            }
        }
        else if (_platformWindow != null)
        {
            if (!_platformWindow.TryGetClientOrigin(out var x, out var y))
            {
                screenOrigin = default;
                return false;
            }
            screenOrigin = new Point(x, y);
            return true;
        }

        screenOrigin = default;
        return false;
    }

    bool IWindowHost.TryGetClientOriginOnScreen(out Point screenOrigin) => TryGetClientOriginOnScreen(out screenOrigin);

    /// <summary>
    /// Moves this window so its origin lands on the given screen point
    /// (physical pixels), without resizing or activating it.
    /// </summary>
    internal bool TryMoveWindowToScreenPoint(int physicalX, int physicalY)
    {
        if (OperatingSystem.IsWindows())
        {
            if (Handle == nint.Zero)
                return false;

            // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
            return Jalium.UI.Interop.Win32.Win32Methods.SetWindowPos(
                Handle, nint.Zero, physicalX, physicalY, 0, 0, 0x0001 | 0x0004 | 0x0010);
        }

        if (_platformWindow != null)
        {
            _platformWindow.Move(physicalX, physicalY);
            return true;
        }

        return false;
    }

    void IInputDispatcherHost.UpdateInputMethodAssociation() => UpdateInputMethodAssociation();

    bool IInputDispatcherHost.IsPopupWindow(nint hwnd) => PopupWindow.IsPopupWindow(hwnd);
    bool IInputDispatcherHost.IsVirtualKeyDown(int nVirtKey) => IsVirtualKeyDown(nVirtKey);
    void IInputDispatcherHost.WakeRenderPipeline() => WakeRenderPipeline();

    Jalium.UI.Input.StylusPlugIns.RealTimeStylus IInputDispatcherHost.RealTimeStylus => _realTimeStylus;



    /// <summary>Identifies the <see cref="AllowsTransparency"/> dependency property.</summary>
    public static readonly DependencyProperty AllowsTransparencyProperty =
        DependencyProperty.Register(
            nameof(AllowsTransparency),
            typeof(bool),
            typeof(Window),
            new PropertyMetadata(false, OnAllowsTransparencyChanged));

    private static void OnAllowsTransparencyChanged(
        DependencyObject d,
        DependencyPropertyChangedEventArgs e)
    {
        if (d is not Window window) return;
        if (e.NewValue is true)
        {
            window.RequestFullRendering(EmptyRenderingDemand.Transparency);
        }
        if (OperatingSystem.IsMacOS())
        {
            window.UpdateWindowStyle();
            window.InvalidateVisual();
        }
    }

    private static readonly DependencyPropertyKey IsActivePropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(IsActive),
            typeof(bool),
            typeof(Window),
            new PropertyMetadata(false));

    /// <summary>Identifies the read-only <see cref="IsActive"/> dependency property.</summary>
    public static readonly DependencyProperty IsActiveProperty = IsActivePropertyKey.DependencyProperty;

    /// <summary>Identifies the <see cref="TaskbarItemInfo"/> dependency property.</summary>
    public static readonly DependencyProperty TaskbarItemInfoProperty =
        DependencyProperty.Register(
            nameof(TaskbarItemInfo),
            typeof(Jalium.UI.Shell.TaskbarItemInfo),
            typeof(Window),
            new PropertyMetadata(null, OnTaskbarItemInfoChanged));

    /// <summary>Identifies the routed <see cref="DpiChanged"/> event.</summary>
    public static readonly RoutedEvent DpiChangedEvent =
        EventManager.RegisterRoutedEvent(
            nameof(DpiChanged),
            RoutingStrategy.Bubble,
            typeof(DpiChangedEventHandler),
            typeof(Window));

#pragma warning disable WPF0001 // Window.ThemeMode mirrors WPF's experimental API.
    private ThemeMode _themeMode = ThemeMode.None;

    /// <summary>Gets or sets the theme mode requested for this window.</summary>
    [Experimental("WPF0001")]
    public ThemeMode ThemeMode
    {
        get => _themeMode;
        set
        {
            if (_themeMode == value)
            {
                return;
            }

            _themeMode = value;
            UpdateWindowThemeResources();
        }
    }
#pragma warning restore WPF0001

    /// <inheritdoc />
    protected internal override IEnumerator LogicalChildren => base.LogicalChildren;

    /// <inheritdoc />
    protected override void OnManipulationBoundaryFeedback(ManipulationBoundaryFeedbackEventArgs e)
    {
        base.OnManipulationBoundaryFeedback(e);
    }

    private void SetIsActive(bool value) => SetValue(IsActivePropertyKey, value);



    private const ushort VT_LPWSTR = 31;
    private const int MaxAppUserModelIdLength = 128;
    // Stable PKEY_AppUserModel_* values from the Windows SDK's propkey.h.
    // Resolving these four known keys by name initializes the property schema
    // catalog on every process' first window for no additional information.
    private static readonly Guid AppUserModelPropertyFormat = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private const uint AppUserModelIdPropertyId = 5;
    private const uint RelaunchCommandPropertyId = 2;
    private const uint RelaunchDisplayNamePropertyId = 4;
    private const uint RelaunchIconPropertyId = 3;
    private static readonly Guid IPropertyStoreGuid = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly object s_taskbarIdentityLock = new();
    private static string? s_processAppUserModelId;
    private int _taskbarRelaunchPropertyMask;

    private void PrepareTaskbarRelaunchIdentity()
    {
        var info = BuildTaskbarRelaunchInfo(Environment.ProcessPath, Environment.GetCommandLineArgs(), Title);
        if (string.IsNullOrWhiteSpace(info.AppUserModelId))
        {
            return;
        }

        EnsureProcessAppUserModelId(info.AppUserModelId);
    }

    private void ApplyTaskbarRelaunchProperties()
        => ApplyTaskbarRelaunchProperties(
            BuildTaskbarRelaunchInfo(Environment.ProcessPath, Environment.GetCommandLineArgs(), Title));

    internal void ApplyTaskbarRelaunchProperties(TaskbarRelaunchInfo info)
    {
        if (Handle == nint.Zero)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(info.AppUserModelId) ||
            string.IsNullOrWhiteSpace(info.Command) ||
            string.IsNullOrWhiteSpace(info.DisplayName) ||
            !TryGetWindowPropertyStore(Handle, out var propertyStore))
        {
            return;
        }

        using (propertyStore)
        {
            // The Shell can reject an overlong relaunch command. Preserve the
            // window's grouping identity even when optional relaunch data fails.
            TrackTaskbarProperty(propertyStore, RelaunchCommandPropertyId, info.Command);
            TrackTaskbarProperty(propertyStore, RelaunchDisplayNamePropertyId, info.DisplayName);

            if (!string.IsNullOrWhiteSpace(info.IconResource))
            {
                TrackTaskbarProperty(propertyStore, RelaunchIconPropertyId, info.IconResource);
            }

            // Setting the ID notifies the taskbar. Publish it after the relaunch
            // properties so that notification observes a complete window identity.
            if (!TrackTaskbarProperty(propertyStore, AppUserModelIdPropertyId, info.AppUserModelId))
            {
                return;
            }

            _ = propertyStore.Commit();
        }
    }

    private bool TrackTaskbarProperty(PropertyStoreHandle store, uint propertyId, string value)
    {
        if (!TrySetTaskbarProperty(store, propertyId, value))
        {
            return false;
        }

        _taskbarRelaunchPropertyMask |= 1 << (int)propertyId;
        return true;
    }

    internal void ReleaseTaskbarRelaunchProperties(nint nativeHandle)
    {
        if (_taskbarRelaunchPropertyMask == 0 || nativeHandle == nint.Zero ||
            !OperatingSystem.IsWindows())
        {
            return;
        }

        // SHGetPropertyStoreForWindow requires VT_EMPTY before the HWND goes
        // away; releasing IPropertyStore alone does not free its window values.
        // Only remove keys successfully published by this Window. A never-shown
        // window therefore does not load Shell libraries just to clean up.
        int properties = Interlocked.Exchange(ref _taskbarRelaunchPropertyMask, 0);
        if (!TryGetWindowPropertyStore(nativeHandle, out var propertyStore))
        {
            return;
        }

        using (propertyStore)
        {
            for (uint propertyId = RelaunchCommandPropertyId;
                 propertyId <= AppUserModelIdPropertyId; propertyId++)
            {
                if ((properties & (1 << (int)propertyId)) == 0)
                {
                    continue;
                }

                var key = new PROPERTYKEY { fmtid = AppUserModelPropertyFormat, pid = propertyId };
                PROPVARIANT empty = default;
                _ = propertyStore.SetValue(ref key, ref empty);
            }
        }
    }

    private static void EnsureProcessAppUserModelId(string appUserModelId)
    {
        if (string.IsNullOrWhiteSpace(appUserModelId))
        {
            return;
        }

        lock (s_taskbarIdentityLock)
        {
            if (string.Equals(s_processAppUserModelId, appUserModelId, StringComparison.Ordinal))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(s_processAppUserModelId))
            {
                return;
            }

            if (SetCurrentProcessExplicitAppUserModelID(appUserModelId) >= 0)
            {
                s_processAppUserModelId = appUserModelId;
            }
        }
    }

    internal static TaskbarRelaunchInfo BuildTaskbarRelaunchInfo(
        string? processPath,
        IReadOnlyList<string>? commandLineArgs,
        string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(processPath))
        {
            return default;
        }

        var launcherPath = NormalizeLaunchPath(processPath)!;
        var entryPath = ResolveEntryPointPath(launcherPath, commandLineArgs);
        var displayNameSource = entryPath ?? launcherPath;
        var displayName = BuildTaskbarDisplayName(displayNameSource, windowTitle);

        List<string> parts =
        [
            QuoteCommandLineArgument(launcherPath)
        ];

        if (!string.IsNullOrWhiteSpace(entryPath))
        {
            parts.Add(QuoteCommandLineArgument(entryPath));
        }

        if (commandLineArgs != null)
        {
            for (int i = 1; i < commandLineArgs.Count; i++)
            {
                parts.Add(QuoteCommandLineArgument(commandLineArgs[i] ?? string.Empty));
            }
        }

        return new TaskbarRelaunchInfo(
            BuildTaskbarAppUserModelId(displayName),
            string.Join(" ", parts),
            displayName,
            BuildTaskbarIconResource(displayNameSource));
    }

    private static unsafe bool TryGetWindowPropertyStore(nint hwnd, out PropertyStoreHandle propertyStore)
    {
        propertyStore = default;
        if (hwnd == nint.Zero)
        {
            return false;
        }

        // A P/Invoke stub caches its library for the process lifetime. These
        // startup operations only need Shell while the property-store interface
        // is in use. Own one loader reference and release it after COM Release;
        // any other Shell consumer keeps its independent reference untouched.
        nint library = NativeLibrary.Load("shell32.dll", typeof(Window).Assembly, DllImportSearchPath.System32);
        try
        {
            var getStore = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)
                NativeLibrary.GetExport(library, "SHGetPropertyStoreForWindow");
            var propertyStoreGuid = IPropertyStoreGuid;
            nint propertyStorePointer = nint.Zero;
            int result = getStore(hwnd, &propertyStoreGuid, &propertyStorePointer);
            if (propertyStorePointer == nint.Zero)
            {
                return false;
            }

            propertyStore = new PropertyStoreHandle(propertyStorePointer, library);
            library = nint.Zero; // Ownership transfers with the live COM pointer.
            if (result < 0)
            {
                propertyStore.Dispose();
                propertyStore = default;
                return false;
            }
            return true;
        }
        finally
        {
            if (library != nint.Zero) NativeLibrary.Free(library);
        }
    }

    private static bool TrySetTaskbarProperty(PropertyStoreHandle propertyStore, uint propertyId, string value)
    {
        if (propertyStore.IsInvalid ||
            string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var propertyKey = new PROPERTYKEY { fmtid = AppUserModelPropertyFormat, pid = propertyId };
        var propVariant = PROPVARIANT.FromString(value);
        try
        {
            return propertyStore.SetValue(ref propertyKey, ref propVariant) >= 0;
        }
        finally
        {
            // SetValue copies this input. This helper only creates VT_LPWSTR
            // values and owns their CoTaskMem allocation, so no generic OLE
            // variant cleanup or property-system initialization is needed.
            Marshal.FreeCoTaskMem(propVariant.pszVal);
        }
    }

    private static string BuildTaskbarDisplayName(string path, string? windowTitle)
    {
        var fileName = string.Empty;
        try
        {
            fileName = Path.GetFileNameWithoutExtension(path);
        }
        catch
        {
        }

        if (!string.IsNullOrWhiteSpace(fileName))
        {
            return fileName;
        }

        if (!string.IsNullOrWhiteSpace(windowTitle))
        {
            return windowTitle;
        }

        return "Application";
    }

    private static string BuildTaskbarAppUserModelId(string displayName)
    {
        StringBuilder builder = new(Math.Min(displayName.Length + 4, MaxAppUserModelIdLength));
        builder.Append("App.");

        var previousWasSeparator = true;
        foreach (var c in displayName)
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(c);
                previousWasSeparator = false;
            }
            else if (!previousWasSeparator)
            {
                builder.Append('.');
                previousWasSeparator = true;
            }

            if (builder.Length >= MaxAppUserModelIdLength)
            {
                break;
            }
        }

        while (builder.Length > 4 && builder[^1] == '.')
        {
            builder.Length--;
        }

        if (builder.Length == 4)
        {
            builder.Append("Application");
        }

        return builder.ToString();
    }

    private static string? BuildTaskbarIconResource(string displayNameSource)
    {
        if (!OperatingSystem.IsWindows() || !HasExecutableExtension(displayNameSource))
            return null;

        // The Shell expects a negative resource ID here for an executable.
        int resourceId = Controls.Helpers.IconHelper.GetExecutableIconGroupId(displayNameSource);
        return resourceId > 0 ? FormattableString.Invariant($"{displayNameSource},-{resourceId}") : null;
    }

    private static string? ResolveEntryPointPath(string launcherPath, IReadOnlyList<string>? commandLineArgs)
    {
        if (commandLineArgs == null || commandLineArgs.Count == 0 || string.IsNullOrWhiteSpace(commandLineArgs[0]))
        {
            return null;
        }

        var candidate = NormalizeLaunchPath(commandLineArgs[0]);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        if (PathsEqual(candidate, launcherPath))
        {
            return null;
        }

        return HasExecutableExtension(candidate) || candidate.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? candidate
            : null;
    }

    private static string? NormalizeLaunchPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasExecutableExtension(string path)
    {
        return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    internal static string QuoteCommandLineArgument(string argument)
    {
        argument ??= string.Empty;
        if (argument.Length == 0)
        {
            return "\"\"";
        }

        var requiresQuotes = false;
        foreach (var c in argument)
        {
            if (char.IsWhiteSpace(c) || c == '"')
            {
                requiresQuotes = true;
                break;
            }
        }

        if (!requiresQuotes)
        {
            return argument;
        }

        StringBuilder builder = new(argument.Length + 2);
        builder.Append('"');

        var backslashCount = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashCount++;
                continue;
            }

            if (c == '"')
            {
                builder.Append('\\', (backslashCount * 2) + 1);
                builder.Append('"');
                backslashCount = 0;
                continue;
            }

            if (backslashCount > 0)
            {
                builder.Append('\\', backslashCount);
                backslashCount = 0;
            }

            builder.Append(c);
        }

        if (backslashCount > 0)
        {
            builder.Append('\\', backslashCount * 2);
        }

        builder.Append('"');
        return builder.ToString();
    }

    private static unsafe int SetCurrentProcessExplicitAppUserModelID(string appID)
    {
        nint library = NativeLibrary.Load("shell32.dll", typeof(Window).Assembly, DllImportSearchPath.System32);
        try
        {
            var setId = (delegate* unmanaged[Stdcall]<char*, int>)
                NativeLibrary.GetExport(library, "SetCurrentProcessExplicitAppUserModelID");
            fixed (char* value = appID)
            {
                return setId(value);
            }
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)]
        public ushort vt;

        [FieldOffset(2)]
        public ushort wReserved1;

        [FieldOffset(4)]
        public ushort wReserved2;

        [FieldOffset(6)]
        public ushort wReserved3;

        [FieldOffset(8)]
        public nint pszVal;

        // The native union includes counted pointers even when this instance
        // stores only VT_LPWSTR: 16-byte union on x64, 8-byte union on x86.
        // Keep the complete ABI size so native copies cannot read past it.
        [FieldOffset(8)]
        private CountedPointer _unionStorage;

        public static PROPVARIANT FromString(string value)
        {
            return new PROPVARIANT
            {
                vt = VT_LPWSTR,
                pszVal = Marshal.StringToCoTaskMemUni(value)
            };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CountedPointer
    {
        public uint Count;
        public nint Pointer;
    }

    private readonly unsafe struct PropertyStoreHandle : IDisposable
    {
        private readonly nint _instance;
        private readonly nint _library;

        public PropertyStoreHandle(nint instance, nint library)
        {
            _instance = instance;
            _library = library;
        }

        public bool IsInvalid => _instance == nint.Zero;

        public int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value)
        {
            var vtable = *(nint**)_instance;
            var setValue = (delegate* unmanaged[Stdcall]<nint, PROPERTYKEY*, PROPVARIANT*, int>)vtable[6];
            fixed (PROPERTYKEY* keyPtr = &key)
            fixed (PROPVARIANT* valuePtr = &value)
            {
                return setValue(_instance, keyPtr, valuePtr);
            }
        }

        public int Commit()
        {
            var vtable = *(nint**)_instance;
            var commit = (delegate* unmanaged[Stdcall]<nint, int>)vtable[7];
            return commit(_instance);
        }

        public void Dispose()
        {
            if (_instance == nint.Zero)
            {
                return;
            }

            try
            {
                var vtable = *(nint**)_instance;
                var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtable[2];
                _ = release(_instance);
            }
            finally
            {
                if (_library != nint.Zero) NativeLibrary.Free(_library);
            }
        }
    }

}


/// <summary>
/// Specifies the state of a window.
/// </summary>
public enum WindowState
{
    Normal,
    Minimized,
    Maximized,
    /// <summary>
    /// The window occupies the entire screen with no borders or title bar.
    /// </summary>
    FullScreen
}

/// <summary>
/// Specifies the title bar style for a window.
/// </summary>
public enum WindowTitleBarStyle
{
    /// <summary>
    /// Request a native title bar. Linux uses application chrome when the
    /// compositor does not provide server-side decorations.
    /// </summary>
    Native,

    /// <summary>
    /// Use a custom title bar rendered by the application.
    /// </summary>
    Custom
}

/// <summary>
/// Specifies whether a window can be resized and whether it has minimize and maximize buttons.
/// </summary>
public enum ResizeMode
{
    /// <summary>
    /// A window cannot be resized. The Minimize and Maximize buttons are not displayed.
    /// </summary>
    NoResize,

    /// <summary>
    /// A window can only be minimized and restored. The Minimize button is displayed and enabled.
    /// </summary>
    CanMinimize,

    /// <summary>
    /// A window can be resized. The Minimize and Maximize buttons are displayed and enabled.
    /// </summary>
    CanResize,

    /// <summary>
    /// A window can be resized, with a resize grip displayed in the lower-right corner.
    /// </summary>
    CanResizeWithGrip
}

/// <summary>
/// Specifies the type of border that a Window has.
/// </summary>
public enum WindowStyle
{
    /// <summary>
    /// Only the client area is visible 鈥?the title bar and border are not shown.
    /// </summary>
    None,

    /// <summary>
    /// A window with a single border. This is the default value.
    /// </summary>
    SingleBorderWindow,

    /// <summary>
    /// A window with a 3-D border.
    /// </summary>
    ThreeDBorderWindow,

    /// <summary>
    /// A fixed tool window.
    /// </summary>
    ToolWindow
}

/// <summary>
/// Specifies the position that a Window will be shown in when it is first opened.
/// </summary>
public enum WindowStartupLocation
{
    /// <summary>
    /// The startup location of a Window is set from code, or defers to the default Windows position.
    /// </summary>
    Manual,

    /// <summary>
    /// The startup location of a Window is the center of the screen.
    /// </summary>
    CenterScreen,

    /// <summary>
    /// The startup location of a Window is the center of the Window that owns it.
    /// </summary>
    CenterOwner
}

internal readonly record struct TaskbarRelaunchInfo(
    string AppUserModelId,
    string Command,
    string DisplayName,
    string? IconResource);
