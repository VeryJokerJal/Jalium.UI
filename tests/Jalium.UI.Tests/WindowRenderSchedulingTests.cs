using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.UI.Media.Rendering;
using Jalium.UI.Rendering;

namespace Jalium.UI.Tests;

// [Collection("Application")] is mandatory: these tests construct Window
// instances; running in parallel with other Window-constructing test classes
// races DependencyProperty metadata registration (random flaky failures).
[Collection("Application")]
public class WindowRenderSchedulingTests
{
    private const int RenderFlag_Scheduled = 1 << 0;
    private const int RenderFlag_Rendering = 1 << 1;
    private const int RenderFlag_Requested = 1 << 2;
    private const int RenderFlag_DirtyBetween = 1 << 3;

    [Fact]
    public void RenderTarget_TryBeginDraw_WhenGpuBusy_ReturnsFalse()
    {
        var native = new RenderTargetTestNative
        {
            BeginDrawResult = (int)JaliumResult.InvalidState
        };

        using var renderTarget = CreateRenderTarget(native, width: 320, height: 240, hwnd: new nint(0x2101));

        Assert.False(renderTarget.TryBeginDraw());
    }

    [Fact]
    public void RenderTarget_TryBeginDraw_WhenBeginFails_Throws()
    {
        var native = new RenderTargetTestNative
        {
            BeginDrawResult = (int)JaliumResult.DeviceLost
        };

        using var renderTarget = CreateRenderTarget(native, width: 320, height: 240, hwnd: new nint(0x2102));

        var exception = Assert.Throws<RenderPipelineException>(() => renderTarget.TryBeginDraw());
        Assert.Equal("Begin", exception.Stage);
    }

    [Fact]
    public void Window_ForceRenderFrame_WhenGpuBusy_ArmsRetryWithoutUpdatingLastRenderTimestamp()
    {
        var window = new Window
        {
            Width = 300,
            Height = 200
        };

        SetPrivateField(window, "_dispatcher", Dispatcher.GetForCurrentThread());
        SetPrivateField(window, "<Handle>k__BackingField", new nint(0x2103));

        var native = new RenderTargetTestNative
        {
            BeginDrawResult = (int)JaliumResult.InvalidState
        };

        using var renderTarget = CreateRenderTarget(native, width: 300, height: 200, hwnd: new nint(0x2103));
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        window.ForceRenderFrame();

        Assert.Equal(0L, GetPrivateField<long>(window, "_lastRenderTicks"));
        // The retry is an ARMED deferred timer; RenderFlag_Scheduled is claimed only
        // when it fires. Claiming at arm time blocked every animation tick's
        // InvalidateWindow for the timer's ~15.6 ms resolution window after each
        // present — the present-cadence stutter fixed with the animation rewrite.
        Assert.NotNull(GetPrivateField<Timer?>(window, "_renderThrottleTimer"));

        GetPrivateField<Timer?>(window, "_renderThrottleTimer")?.Dispose();
    }

    [Fact]
    public void Window_InvalidateWindow_BanksDirtyUntilFrameReady()
    {
        var window = new Window
        {
            Width = 300,
            Height = 200
        };

        SetPrivateField(window, "_dispatcher", Dispatcher.GetForCurrentThread());
        SetPrivateField(window, "<Handle>k__BackingField", new nint(0x2104));
        SetPrivateField(window, "_nativeWindowHidden", false);

        EventHandler noop = static (_, _) => { };
        CompositionTarget.Rendering += noop;
        CompositionTarget.Subscribe();

        try
        {
            window.InvalidateWindow();

            Assert.False(HasRenderFlag(window, RenderFlag_Scheduled));
            Assert.True(HasRenderFlag(window, RenderFlag_DirtyBetween));

            InvokePrivateMethod(window, "OnFrameReady");

            Assert.True(HasRenderFlag(window, RenderFlag_Scheduled));
            Assert.False(HasRenderFlag(window, RenderFlag_DirtyBetween));
        }
        finally
        {
            CompositionTarget.Unsubscribe();
            CompositionTarget.Rendering -= noop;
            SetPrivateField(window, "<Handle>k__BackingField", nint.Zero);
            GetPrivateField<Timer?>(window, "_renderThrottleTimer")?.Dispose();
        }
    }

    [Fact]
    public void HiddenWindowBanksDamageAfterAScheduledCallbackAndResumesOnShow()
    {
        var window = new Window { Width = 300, Height = 200 };
        nint handle = new(0x2218);
        SetPrivateField(window, "_dispatcher", Dispatcher.GetForCurrentThread());
        SetPrivateField(window, "<Handle>k__BackingField", handle);
        SetPrivateField(window, "_nativeWindowHidden", false);
        var native = new RenderTargetTestNative { BeginDrawResult = (int)JaliumResult.InvalidState };
        using var renderTarget = CreateRenderTarget(native, 300, 200, handle);
        SetPrivateProperty(window, "RenderTarget", renderTarget);
        try
        {
            window.InvalidateWindow();
            InvokePrivateMethod(window, "OnFrameReady");
            Assert.True(HasRenderFlag(window, RenderFlag_Scheduled));

            SetPrivateField(window, "_nativeWindowHidden", true);
            InvokePrivateMethod(window, "ProcessRender");
            Assert.False(HasRenderFlag(window, RenderFlag_Scheduled));
            Assert.True(HasRenderFlag(window, RenderFlag_DirtyBetween));
            Assert.Equal(0, native.BeginDrawCalls);

            SetPrivateField(window, "_fullInvalidation", false);
            window.AddDirtyRect(new Rect(1, 1, 20, 20));
            window.AddDirtyRect(new Rect(30, 30, 20, 20));
            window.InvalidateWindow();
            InvokePrivateMethod(window, "OnFrameReady");
            Assert.False(HasRenderFlag(window, RenderFlag_Scheduled));
            Assert.True(HasRenderFlag(window, RenderFlag_DirtyBetween));
            Assert.True(GetPrivateField<bool>(window, "_fullInvalidation"));
            Assert.Empty(GetPrivateField<List<Rect>>(window, "_dirtyFreeRects"));

            SetPrivateField(window, "_nativeWindowHidden", false);
            InvokePrivateMethod(window, "OnFrameReady");
            Assert.True(HasRenderFlag(window, RenderFlag_Scheduled));
        }
        finally
        {
            SetPrivateField(window, "<Handle>k__BackingField", nint.Zero);
            SetPrivateField(window, "_renderState", 0);
            GetPrivateField<Timer?>(window, "_renderThrottleTimer")?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Window_AnimationInvalidationsAreScheduledInTheCurrentFrame(bool dirtyBeforeAnimation)
    {
        var window = new Window { Width = 300, Height = 200 };
        SetPrivateField(window, "_dispatcher", Dispatcher.GetForCurrentThread());
        SetPrivateField(window, "<Handle>k__BackingField", new nint(0x2104));
        SetPrivateField(window, "_nativeWindowHidden", false);
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(native, 300, 200, window.Handle);
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        bool ranAnimation = false;
        bool renderScheduledDuringAnimation = false;
        EventHandler tick = (_, _) =>
        {
            ranAnimation = true;
            window.InvalidateWindow();
            window.InvalidateWindow();
            renderScheduledDuringAnimation = HasRenderFlag(window, RenderFlag_Scheduled);
        };
        InvokePrivateMethod(window, "SetFrameStartingSubscription", true);
        CompositionTarget.Rendering += tick;
        try
        {
            if (dirtyBeforeAnimation)
                window.InvalidateWindow();

            typeof(CompositionTarget).GetMethod("RaiseRendering", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, null);

            Assert.True(ranAnimation);
            Assert.False(renderScheduledDuringAnimation);
            Assert.True(HasRenderFlag(window, RenderFlag_Scheduled));
            Assert.False(HasRenderFlag(window, RenderFlag_DirtyBetween));
        }
        finally
        {
            CompositionTarget.Rendering -= tick;
            InvokePrivateMethod(window, "SetFrameStartingSubscription", false);
            SetPrivateField(window, "<Handle>k__BackingField", nint.Zero);
        }
    }

    [Fact]
    public void Window_ForceRenderFrame_WhenGpuBusyAndCompositionTargetIsUncapped_SchedulesDeferredRetry()
    {
        var window = new Window
        {
            Width = 300,
            Height = 200
        };

        SetPrivateField(window, "_dispatcher", Dispatcher.GetForCurrentThread());
        SetPrivateField(window, "<Handle>k__BackingField", new nint(0x2105));

        var native = new RenderTargetTestNative
        {
            BeginDrawResult = (int)JaliumResult.InvalidState
        };

        using var renderTarget = CreateRenderTarget(native, width: 300, height: 200, hwnd: new nint(0x2105));
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        EventHandler noop = static (_, _) => { };
        CompositionTarget.Rendering += noop;
        CompositionTarget.Subscribe();

        try
        {
            window.ForceRenderFrame();

            // Deferred retry armed as a timer; the Scheduled flag must stay CLEAR
            // until the timer fires so that real invalidations (animation ticks)
            // arriving in the interim can schedule a render immediately instead
            // of being blocked behind the ~15.6 ms coarse timer.
            Assert.NotNull(GetPrivateField<Timer?>(window, "_renderThrottleTimer"));
            Assert.False(HasRenderFlag(window, RenderFlag_Scheduled));
            Assert.False(HasRenderFlag(window, RenderFlag_DirtyBetween));
        }
        finally
        {
            CompositionTarget.Unsubscribe();
            CompositionTarget.Rendering -= noop;
            GetPrivateField<Timer?>(window, "_renderThrottleTimer")?.Dispose();
        }
    }

    [Fact]
    public void Window_OnNativeDestroyed_ReleasesRenderResourcesAndIsIdempotent()
    {
        var window = new Window
        {
            Width = 300,
            Height = 200
        };

        var hwnd = new nint(0x2106);
        SetPrivateField(window, "_dispatcher", Dispatcher.GetForCurrentThread());
        SetPrivateField(window, "<Handle>k__BackingField", hwnd);
        SetPrivateField(window, "_renderState", RenderFlag_Scheduled | RenderFlag_DirtyBetween);

        var native = new RenderTargetTestNative();
        var renderTarget = CreateRenderTarget(native, width: 300, height: 200, hwnd);
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        var deferredTimer = new Timer(static _ => { }, null, Timeout.Infinite, Timeout.Infinite);
        SetPrivateField(window, "_renderThrottleTimer", deferredTimer);

        var closedCount = 0;
        window.Closed += (_, _) => closedCount++;

        InvokePrivateMethod(window, "OnNativeDestroyed", hwnd);

        Assert.Equal(nint.Zero, GetPrivateField<nint>(window, "<Handle>k__BackingField"));
        Assert.Null(window.RenderTarget);
        Assert.False(renderTarget.IsValid);
        Assert.Equal(1, native.DestroyCalls);
        Assert.Null(GetPrivateField<Timer?>(window, "_renderThrottleTimer"));
        Assert.False(deferredTimer.Change(1, Timeout.Infinite));
        Assert.False(HasRenderFlag(window, RenderFlag_Scheduled));
        Assert.False(HasRenderFlag(window, RenderFlag_DirtyBetween));
        Assert.Equal(1, closedCount);

        // A duplicate native teardown notification must not destroy resources or
        // raise the managed Closed event a second time.
        InvokePrivateMethod(window, "OnNativeDestroyed", hwnd);

        Assert.Equal(1, native.DestroyCalls);
        Assert.Equal(1, closedCount);
    }

    [Fact]
    public void Window_CloseReenteredFromOnRender_DefersTargetReleaseUntilFrameExit()
    {
        var window = new CloseOnRenderWindow
        {
            Width = 300,
            Height = 200
        };
        var hwnd = new nint(0x2107);
        SetPrivateField(window, "_dispatcher", Dispatcher.GetForCurrentThread());
        SetPrivateField(window, "<Handle>k__BackingField", hwnd);
        SetPrivateField(window, "_renderState", RenderFlag_Rendering);

        var native = new RenderTargetTestNative();
        var renderTarget = CreateRenderTarget(native, 300, 200, hwnd);
        SetPrivateProperty(window, "RenderTarget", renderTarget);
        var generation = GetPrivateField<int>(window, "_renderLifecycleGeneration");

        window.InvokeOnRender(renderTarget);

        Assert.True(GetPrivateField<bool>(window, "_managedTeardownPending"));
        Assert.False(GetPrivateField<bool>(window, "_managedTeardownCompleted"));
        Assert.NotEqual(generation, GetPrivateField<int>(window, "_renderLifecycleGeneration"));
        Assert.True(renderTarget.IsValid);
        Assert.Equal(0, native.DestroyCalls);
        Assert.False(InvokePrivateMethod<bool>(
            window, "IsRenderLifecycleCurrent", generation, renderTarget));

        // Model RenderFrame's finally boundary: release Rendering, then drain
        // the deferred close. Native resources may only be destroyed now.
        SetPrivateField(window, "_renderState", 0);
        InvokePrivateMethod(window, "CompletePendingManagedTeardown");

        Assert.True(GetPrivateField<bool>(window, "_managedTeardownCompleted"));
        Assert.Null(window.RenderTarget);
        Assert.False(renderTarget.IsValid);
        Assert.Equal(1, native.DestroyCalls);
    }

    [Fact]
    public void Window_CloseReenteredFromMeasure_DefersTargetReleaseUntilLayoutReturns()
    {
        var window = new Window { Width = 300, Height = 200 };
        var hwnd = new nint(0x2108);
        SetPrivateField(window, "_dispatcher", Dispatcher.GetForCurrentThread());
        SetPrivateField(window, "<Handle>k__BackingField", hwnd);
        SetPrivateField(window, "_renderState", RenderFlag_Rendering);

        var native = new RenderTargetTestNative();
        var renderTarget = CreateRenderTarget(native, 300, 200, hwnd);
        SetPrivateProperty(window, "RenderTarget", renderTarget);
        var element = new CloseOnMeasureElement(window);

        element.Measure(new Size(100, 100));

        Assert.True(element.CloseCalled);
        Assert.True(GetPrivateField<bool>(window, "_managedTeardownPending"));
        Assert.True(renderTarget.IsValid);
        Assert.Equal(0, native.DestroyCalls);

        SetPrivateField(window, "_renderState", 0);
        InvokePrivateMethod(window, "CompletePendingManagedTeardown");

        Assert.Null(window.RenderTarget);
        Assert.Equal(1, native.DestroyCalls);
    }

    [Fact]
    public void Window_RenderThreadJoinTimeout_DefersTargetReleaseUntilThreadActuallyExits()
    {
        using var releaseThread = new ManualResetEventSlim(false);
        var stalledThread = new Thread(() => releaseThread.Wait()) { IsBackground = true };
        stalledThread.Start();

        var window = new Window { Width = 300, Height = 200 };
        var hwnd = new nint(0x2109);
        SetPrivateField(window, "_dispatcher", Dispatcher.GetForCurrentThread());
        SetPrivateField(window, "<Handle>k__BackingField", hwnd);
        SetPrivateField(window, "_renderThread", stalledThread);
        SetPrivateField(window, "_rtActive", true);

        var native = new RenderTargetTestNative();
        var renderTarget = CreateRenderTarget(native, 300, 200, hwnd);
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        try
        {
            InvokePrivateMethod(window, "OnNativeDestroyed", hwnd);

            Assert.Same(stalledThread, GetPrivateField<Thread?>(window, "_renderThread"));
            Assert.Same(renderTarget, window.RenderTarget);
            Assert.True(renderTarget.IsValid);
            Assert.Equal(0, native.DestroyCalls);
        }
        finally
        {
            releaseThread.Set();
        }

        Assert.True(SpinWait.SpinUntil(
            () => native.DestroyCalls == 1,
            TimeSpan.FromSeconds(5)));
        Assert.Null(GetPrivateField<Thread?>(window, "_renderThread"));
        Assert.Null(window.RenderTarget);
        Assert.False(renderTarget.IsValid);
    }

    [Fact]
    public void OleDropTarget_RevokeAfterNativeDestroy_ReleasesManagedWindowRoot()
    {
        using var registration = RegisterSyntheticOleStateAndRevoke(new nint(0x2110));

        // CSS work can temporarily own this Window independently of OLE. Drain
        // that transient owner before checking the registration lifetime.
        Styling.CssEvaluationScheduler.FlushIfPending(Dispatcher.CurrentDispatcher);
        ForceFinalizers();

        Assert.False(registration.WeakWindow.TryGetTarget(out _));
    }

    [Fact]
    public void ReleaseDrawingContextBeforeRenderTargetDisposal_UnsubscribesStaticEvictionHandler()
    {
        var weakContext = CreateAndReleaseWindowDrawingContext();

        ForceFinalizers();

        Assert.False(weakContext.TryGetTarget(out _));
    }

    [Fact]
    public void Window_ResolveRenderTargetContext_PrefersTargetOwner()
    {
        using var ownerContext = new RenderContext(RenderBackend.Software);
        var native = new RenderTargetTestNative();
        using var renderTarget = new RenderTarget(
            backend: ownerContext.Backend,
            contextHandle: ownerContext.Handle,
            surface: NativeSurfaceDescriptor.ForWindowsHwnd(new nint(0x2112)),
            width: 96,
            height: 64,
            useComposition: false,
            native: native,
            ownerContext: ownerContext);
        var window = new Window { Width = 96, Height = 64 };

        var resolved = InvokePrivateMethod<RenderContext>(
            window,
            "ResolveRenderTargetContext",
            renderTarget);

        Assert.Same(ownerContext, resolved);
    }

    [Fact]
    public void RenderThreadCapture_WithStaleLifecycle_DoesNotTouchTarget()
    {
        using var ownerContext = new RenderContext(RenderBackend.Software);
        var native = new RenderTargetTestNative();
        using var renderTarget = new RenderTarget(
            backend: ownerContext.Backend,
            contextHandle: ownerContext.Handle,
            surface: NativeSurfaceDescriptor.ForWindowsHwnd(new nint(0x2113)),
            width: 96,
            height: 64,
            useComposition: false,
            native: native,
            ownerContext: ownerContext);
        var window = new Window { Width = 96, Height = 64 };
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        var captureType = typeof(Window).GetNestedType("FrameCapture", BindingFlags.NonPublic);
        Assert.NotNull(captureType);
        var capture = Activator.CreateInstance(captureType!, nonPublic: true);
        Assert.NotNull(capture);
        captureType!.GetField("Drawing", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(capture, RecordedDrawing.Empty);
        captureType.GetField("Target", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(capture, renderTarget);
        captureType.GetField("OwnerContext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(capture, ownerContext);
        captureType.GetField("ContextGeneration", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(capture, ownerContext.Generation);
        captureType.GetField("LifecycleGeneration", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(capture, 0);

        SetPrivateField(window, "_renderLifecycleGeneration", 1);
        InvokePrivateMethod(window, "PresentCaptureOnRenderThreadCore", capture);

        Assert.Equal(0, native.BeginDrawCalls);
    }

    [Fact]
    public void RenderThreadLiveResize_CommitsNativeViewportOnWorkerCapture()
    {
        MediaRenderCacheHost.Bootstrap();
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(
            native,
            300,
            200,
            new nint(0x2116));
        var window = new Window { Width = 300, Height = 200 };
        SetPrivateProperty(window, "RenderTarget", renderTarget);
        SetPrivateField(window, "_rtActive", true);

        InvokePrivateMethod(window, "TryResizeRenderTarget", 360, 240, "WorkerResizeTest");

        Assert.Equal(0, native.ResizeCalls);
        Assert.True(GetPrivateField<bool>(window, "_hasPendingResize"));
        long resizeVersion = GetPrivateField<long>(window, "_pendingResizeVersion");

        var captureType = typeof(Window).GetNestedType("FrameCapture", BindingFlags.NonPublic);
        Assert.NotNull(captureType);
        var capture = Activator.CreateInstance(captureType!, nonPublic: true);
        Assert.NotNull(capture);
        captureType!.GetField("Drawing", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(capture, RecordedDrawing.Empty);
        captureType.GetField("Target", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(capture, renderTarget);
        captureType.GetField("ContextGeneration", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(capture, renderTarget.OwnerContextGeneration);
        captureType.GetField("LifecycleGeneration", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(capture, GetPrivateField<int>(window, "_renderLifecycleGeneration"));
        captureType.GetField("PhysicalWidth", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(capture, 360);
        captureType.GetField("PhysicalHeight", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(capture, 240);
        captureType.GetField("ResizeVersion", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(capture, resizeVersion);

        InvokePrivateMethod(window, "PresentCaptureOnRenderThreadCore", capture);

        Assert.Equal(new[] { (360, 240) }, native.ResizeSizes);
        Assert.Equal(360, renderTarget.Width);
        Assert.Equal(240, renderTarget.Height);
        Assert.Equal(resizeVersion, GetPrivateField<long>(window, "_rtCommittedResizeVersion"));

        InvokePrivateMethod(window, "AcknowledgeCommittedRenderThreadResize");
        Assert.False(GetPrivateField<bool>(window, "_hasPendingResize"));

        SetPrivateField(window, "_rtActive", false);
    }

    [Fact]
    public void D3D12RenderWorker_UsesWindowCompositionPolicy()
    {
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(
            native,
            300,
            200,
            new nint(0x2117));
        var window = new Window { Width = 300, Height = 200 };
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        Assert.False(InvokePrivateMethod<bool>(window, "ShouldUseCompositionRenderTarget"));
        window.AllowsTransparency = true;
        Assert.True(InvokePrivateMethod<bool>(window, "ShouldUseCompositionRenderTarget"));
    }

    [Fact]
    public void D3D12CompositionTarget_PreservesCompositionTargetPolicy()
    {
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(
            native,
            300,
            200,
            new nint(0x2118),
            useComposition: true);
        var window = new Window { Width = 300, Height = 200 };
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        Assert.True(InvokePrivateMethod<bool>(window, "ShouldUseCompositionRenderTarget"));
    }

    [Fact]
    public void RenderThreadPublish_WhenWorkerOwnershipIsGone_PreservesDirtyState()
    {
        MediaRenderCacheHost.Bootstrap();
        using var ownerContext = new RenderContext(RenderBackend.Software);
        using var renderTarget = new RenderTarget(
            backend: ownerContext.Backend,
            contextHandle: ownerContext.Handle,
            surface: NativeSurfaceDescriptor.ForWindowsHwnd(new nint(0x2114)),
            width: 96,
            height: 64,
            useComposition: false,
            native: new RenderTargetTestNative(),
            ownerContext: ownerContext);
        var window = new Window { Width = 96, Height = 64 };
        SetPrivateProperty(window, "RenderTarget", renderTarget);
        SetPrivateField(window, "_fullInvalidation", true);
        SetPrivateField(window, "_rtActive", false);
        SetPrivateField(window, "_renderThread", null);

        InvokePrivateMethod(
            window,
            "PublishFrameToRenderThread",
            GetPrivateField<int>(window, "_renderLifecycleGeneration"),
            renderTarget);

        Assert.True(GetPrivateField<bool>(window, "_fullInvalidation"));
        Assert.Null(GetPrivateField<object?>(window, "_rtPendingFrame"));
    }

    [Fact]
    public void Window_RenderThreadPublish_DoesNotEndWorkerOwnedDrawSession()
    {
        MediaRenderCacheHost.Bootstrap();
        using var ownerContext = new RenderContext(RenderBackend.Software);
        var native = new RenderTargetTestNative();
        using var renderTarget = new RenderTarget(
            backend: ownerContext.Backend,
            contextHandle: ownerContext.Handle,
            surface: NativeSurfaceDescriptor.ForWindowsHwnd(new nint(0x2115)),
            width: 96,
            height: 64,
            useComposition: false,
            native: native,
            ownerContext: ownerContext);
        var window = new Window { Width = 96, Height = 64 };
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        // Model the exact publish/finally race deterministically: the worker
        // already owns an open native draw session when the UI-side RenderFrame
        // reaches its finally block after publishing a capture.
        Assert.True(renderTarget.TryBeginDraw());
        var workerMarker = new Thread(static () => { });
        SetPrivateField(window, "_rtActive", true);
        SetPrivateField(window, "_rtCaptureScheduler", new Jalium.UI.Rendering.RenderCaptureScheduler());
        SetPrivateField(window, "_renderThread", workerMarker);
        SetPrivateField(window, "_fullInvalidation", true);

        try
        {
            window.ForceRenderFrame();

            Assert.Equal(0, native.EndDrawCalls);
            Assert.True(renderTarget.IsDrawing);
            Assert.NotNull(GetPrivateField<object?>(window, "_rtPendingFrame"));
        }
        finally
        {
            SetPrivateField(window, "_rtActive", false);
            SetPrivateField(window, "_renderThread", null);
            InvokePrivateMethod(window, "ClearPendingRenderThreadCapture");
            _ = renderTarget.TryEndDraw();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Window_D3D12HwndLiveResize_CoalescesResizeBuffersAtFrameBoundary(bool isSizingAtFrameBoundary)
    {
        var window = new Window { Width = 300, Height = 200 };
        SetPrivateField(window, "_dispatcher", Dispatcher.GetForCurrentThread());
        SetPrivateField(window, "<Handle>k__BackingField", new nint(0x2120));
        SetPrivateField(window, "_nativeWindowHidden", false);
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(native, 300, 200, new nint(0x2120));
        SetPrivateProperty(window, "RenderTarget", renderTarget);
        SetPrivateField(window, "_isSizing", true);

        try
        {
            InvokePrivateMethod(window, "OnSizeChanged", 320, 220);
            InvokePrivateMethod(window, "OnSizeChanged", 360, 240);

            Assert.Equal(0, native.ResizeCalls);
            Assert.Empty(native.ResizeSizes);
            Assert.True(GetPrivateField<bool>(window, "_hasPendingResize"));
            Assert.Equal(360, GetPrivateField<int>(window, "_pendingResizeWidth"));
            Assert.Equal(240, GetPrivateField<int>(window, "_pendingResizeHeight"));
            Assert.Equal(360, window.Width);
            Assert.Equal(240, window.Height);

            // These assertions happen while _isSizing is still true: the latest
            // WM_SIZE must already be eligible for a frame before EXITSIZEMOVE.
            Assert.True(HasRenderFlag(window, RenderFlag_DirtyBetween));
            InvokePrivateMethod(window, "OnFrameReady");
            Assert.True(HasRenderFlag(window, RenderFlag_Scheduled));
            Assert.False(HasRenderFlag(window, RenderFlag_DirtyBetween));

            // HWND swap chains resize their buffers at the safe frame boundary.
            // Multiple WM_SIZE notifications collapse to the latest dimensions.
            SetPrivateField(window, "_isSizing", isSizingAtFrameBoundary);
            InvokePrivateMethod(window, "FlushPendingRenderTargetResize");

            Assert.Equal(1, native.ResizeCalls);
            Assert.Equal(new[] { (360, 240) }, native.ResizeSizes);
            Assert.False(GetPrivateField<bool>(window, "_hasPendingResize"));
        }
        finally
        {
            SetPrivateField(window, "<Handle>k__BackingField", nint.Zero);
            SetPrivateField(window, "_renderState", 0);
        }
    }

    [Fact]
    public void Window_ResizeToCurrentTargetSize_DoesNotCallNativeResize()
    {
        var window = new Window { Width = 300, Height = 200 };
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(native, 300, 200, new nint(0x2121));
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        InvokePrivateMethod(window, "TryResizeRenderTarget", 300, 200, "SameSizeTest");

        Assert.Equal(0, native.ResizeCalls);
        Assert.False(GetPrivateField<bool>(window, "_hasPendingResize"));
    }

    [Fact]
    public void Window_SameSizeNotification_DoesNotInvalidateLayout()
    {
        var window = new Window { Width = 300, Height = 200 };
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(native, 300, 200, new nint(0x2123));
        SetPrivateProperty(window, "RenderTarget", renderTarget);
        window.Measure(new Size(300, 200));
        Assert.True(window.IsMeasureValid);

        InvokePrivateMethod(window, "OnSizeChanged", 300, 200);

        Assert.True(window.IsMeasureValid);
        Assert.Equal(0, native.ResizeCalls);
    }

    [Fact]
    public void Window_ExitSizeMove_UsesAuthoritativePhysicalSizeAtFractionalDpi()
    {
        var window = new Window { Width = 300, Height = 200 };
        SetPrivateField(window, "_dpiScale", 1.75);
        SetPrivateField(window, "_isSizing", true);

        // 115 physical pixels is a lossy DIP round-trip at 175%:
        // (115 / 1.75) * 1.75 evaluates just below 115 on binary floating point.
        InvokePrivateMethod(window, "OnSizeChanged", 115, 201);

        // Model the frame boundary having already committed this notification,
        // so EXITSIZEMOVE takes the non-pending branch.
        SetPrivateField(window, "_hasPendingResize", false);
        var finalSize = InvokePrivateMethod<(int Width, int Height)>(
            window, "GetFinalPhysicalResizeSize");

        Assert.Equal((115, 201), finalSize);
    }

    [Fact]
    public void Window_ReentrantResize_KeepsLatestRequestForNextSafePoint()
    {
        var window = new Window { Width = 300, Height = 200 };
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(native, 300, 200, new nint(0x2122));
        SetPrivateProperty(window, "RenderTarget", renderTarget);
        native.OnResize = (_, _) =>
        {
            native.OnResize = null;
            InvokePrivateMethod(window, "TryResizeRenderTarget", 360, 240, "ReentrantTest");
        };

        InvokePrivateMethod(window, "TryResizeRenderTarget", 320, 220, "InitialTest");

        Assert.Equal(new[] { (320, 220) }, native.ResizeSizes);
        Assert.True(GetPrivateField<bool>(window, "_hasPendingResize"));

        InvokePrivateMethod(window, "FlushPendingRenderTargetResize");

        Assert.Equal(new[] { (320, 220), (360, 240) }, native.ResizeSizes);
        Assert.False(GetPrivateField<bool>(window, "_hasPendingResize"));
    }

    [Fact]
    public void Window_OpenDrawSession_DefersResizeWithoutEndingForeignSession()
    {
        var window = new Window { Width = 300, Height = 200 };
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(native, 300, 200, new nint(0x2124));
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        var began = false;
        var ownerThread = new Thread(() => began = renderTarget.TryBeginDraw());
        ownerThread.Start();
        Assert.True(ownerThread.Join(TimeSpan.FromSeconds(5)));
        Assert.True(began);
        try
        {
            InvokePrivateMethod(window, "TryResizeRenderTarget", 320, 220, "OpenSessionTest");
            InvokePrivateMethod(window, "FlushPendingRenderTargetResize");

            Assert.Equal(0, native.ResizeCalls);
            Assert.Equal(0, native.EndDrawCalls);
            Assert.True(renderTarget.IsDrawing);
            Assert.True(GetPrivateField<bool>(window, "_hasPendingResize"));
        }
        finally
        {
            _ = renderTarget.TryEndDraw();
        }

        InvokePrivateMethod(window, "FlushPendingRenderTargetResize");

        Assert.Equal(new[] { (320, 220) }, native.ResizeSizes);
        Assert.False(GetPrivateField<bool>(window, "_hasPendingResize"));
    }

    [Fact]
    public void Window_SameThreadDrawSession_ClosesBeforeResizeCommit()
    {
        var window = new Window { Width = 300, Height = 200 };
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(native, 300, 200, new nint(0x2126));
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        Assert.True(renderTarget.TryBeginDraw());
        InvokePrivateMethod(window, "TryResizeRenderTarget", 330, 225, "OwnedSessionTest");
        Assert.True(GetPrivateField<bool>(window, "_hasPendingResize"));

        InvokePrivateMethod(window, "FlushPendingRenderTargetResize");

        Assert.Equal(1, native.EndDrawCalls);
        Assert.Equal(new[] { (330, 225) }, native.ResizeSizes);
        Assert.False(renderTarget.IsDrawing);
        Assert.False(GetPrivateField<bool>(window, "_hasPendingResize"));
    }

    [Fact]
    public void Window_NativeBusyResize_RemainsPendingUntilCommit()
    {
        var window = new Window { Width = 300, Height = 200 };
        var native = new RenderTargetTestNative
        {
            ResizeResult = (int)JaliumResult.Busy
        };
        using var renderTarget = CreateRenderTarget(native, 300, 200, new nint(0x2125));
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        InvokePrivateMethod(window, "TryResizeRenderTarget", 340, 230, "BusyTest");

        Assert.Equal(1, native.ResizeCalls);
        Assert.True(GetPrivateField<bool>(window, "_hasPendingResize"));

        native.ResizeResult = (int)JaliumResult.Ok;
        InvokePrivateMethod(window, "FlushPendingRenderTargetResize");

        Assert.Equal(new[] { (340, 230), (340, 230) }, native.ResizeSizes);
        Assert.False(GetPrivateField<bool>(window, "_hasPendingResize"));
    }

    [Fact]
    public void Window_ReentrantResize_EarlyFrameExitSchedulesPendingRequest()
    {
        var window = new Window { Width = 300, Height = 200 };
        SetPrivateField(window, "_dispatcher", Dispatcher.GetForCurrentThread());
        SetPrivateField(window, "<Handle>k__BackingField", new nint(0x2127));
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(native, 300, 200, new nint(0x2127));
        SetPrivateProperty(window, "RenderTarget", renderTarget);
        SetPrivateField(window, "_isSizing", true);

        try
        {
            // Queue the first WM_SIZE, then model the frame-clock operation that
            // consumed its DirtyBetween/Scheduled flags and entered RenderFrame.
            SetPrivateField(window, "_renderState", RenderFlag_Rendering);
            InvokePrivateMethod(window, "OnSizeChanged", 320, 220);
            SetPrivateField(window, "_renderState", 0);

            native.OnResize = (_, _) =>
            {
                native.OnResize = null;

                // ResizeBuffers can pump a sent WM_SIZE. Because RenderFrame owns
                // RenderFlag_Rendering, this newer size can only set Requested.
                InvokePrivateMethod(window, "OnSizeChanged", 360, 240);

                // Force the post-flush target-validation early return. Every real
                // early exit must still turn Requested into another frame.
                SetPrivateProperty(window, "RenderTarget", null);
            };

            window.ForceRenderFrame();

            Assert.Equal(new[] { (320, 220) }, native.ResizeSizes);
            Assert.True(GetPrivateField<bool>(window, "_hasPendingResize"));
            Assert.Equal(360, GetPrivateField<int>(window, "_pendingResizeWidth"));
            Assert.Equal(240, GetPrivateField<int>(window, "_pendingResizeHeight"));
            Assert.False(HasRenderFlag(window, RenderFlag_Rendering));
            Assert.False(HasRenderFlag(window, RenderFlag_Requested));
            Assert.True(HasRenderFlag(window, RenderFlag_DirtyBetween));
        }
        finally
        {
            SetPrivateField(window, "<Handle>k__BackingField", nint.Zero);
            SetPrivateField(window, "_renderState", 0);
        }
    }

    [Fact]
    public void Window_FullLayout_ElidesOnlyUiThreadArrangeRectsWithinScope()
    {
        var window = new Window { Width = 300, Height = 200 };
        PrepareWindowForLayout(window);
        var probe = new DirtyRectDuringMeasureElement(window);
        window.Content = probe;

        InvokePrivateMethod(window, "UpdateLayoutForRender");

        var dirtyRects = GetPrivateField<List<Rect>>(window, "_dirtyFreeRects");
        Assert.DoesNotContain(DirtyRectDuringMeasureElement.UiThreadRect, dirtyRects);
        Assert.Contains(DirtyRectDuringMeasureElement.BackgroundRect, dirtyRects);

        window.AddDirtyRect(DirtyRectDuringMeasureElement.AfterLayoutRect);

        Assert.Contains(DirtyRectDuringMeasureElement.AfterLayoutRect, dirtyRects);
        Assert.False(GetPrivateField<bool>(window, "_elideUiThreadDirtyRectsDuringFullLayout"));
    }

    [Fact]
    public void Window_FullLayout_ElidesOnlyUiThreadDirtyElementsWithinScope()
    {
        var window = new Window { Width = 300, Height = 200 };
        PrepareWindowForLayout(window);
        var probe = new DirtyElementDuringMeasureElement(window);
        window.Content = probe;

        InvokePrivateMethod(window, "UpdateLayoutForRender");

        var dirtyElements = (IDictionary)GetPrivateField<object>(window, "_dirtyElements");
        Assert.False(dirtyElements.Contains(probe.UiThreadElement));
        Assert.True(dirtyElements.Contains(probe.BackgroundElement));

        var afterLayoutElement = new FrameworkElement();
        window.AddDirtyElement(afterLayoutElement);

        Assert.True(dirtyElements.Contains(afterLayoutElement));
        Assert.False(GetPrivateField<bool>(window, "_elideUiThreadDirtyRectsDuringFullLayout"));
    }

    [Fact]
    public void Window_FailedFrameMergesCapturedAndNewDirtyBounds()
    {
        var window = new Window();
        var element = new FrameworkElement();
        element.Measure(new Size(80, 80));
        element.Arrange(new Rect(10, 15, 40, 30));
        var originalBounds = element.GetDirtyRenderBounds();
        var lastPainted = new Rect(5, 8, 40, 30);
        var capturedRect = new Rect(2, 4, 6, 8);
        var newRect = new Rect(3, 5, 7, 9);
        element.LastDirtyBounds = lastPainted;
        window.AddDirtyElement(element, capturedRect);
        InvokePrivateMethod(window, "SwapDirtyForFrame");

        element.Arrange(new Rect(20, 25, 40, 30));
        element.LastDirtyBounds = element.GetDirtyRenderBounds();
        window.AddDirtyElement(element, newRect);
        InvokePrivateMethod(window, "MergeBackFrameDirty");

        var dirtyElements = GetPrivateField<IDictionary>(window, "_dirtyElements");
        var entry = Assert.IsAssignableFrom<object>(dirtyElements[element]);
        Assert.Equal(originalBounds, GetPrivateField<Rect>(entry, "PreLayoutBounds"));
        Assert.Equal(lastPainted, GetPrivateField<Rect>(entry, "PrevPaintedBounds"));
        Assert.Equal(new[] { newRect, capturedRect }, GetPrivateField<List<Rect>>(entry, "PreciseLocalRects"));
        Assert.Empty(GetPrivateField<IDictionary>(window, "_frameDirtyElements"));

        window.AddDirtyElement(element);
        window.AddDirtyElement(element, newRect);
        entry = Assert.IsAssignableFrom<object>(dirtyElements[element]);
        Assert.Null(GetPrivateField<List<Rect>?>(entry, "PreciseLocalRects"));
        Assert.Equal(lastPainted, GetPrivateField<Rect>(entry, "PrevPaintedBounds"));
    }

    [Fact]
    public void Window_FullLayout_AlwaysClearsDirtyRectElisionAfterLayoutFailure()
    {
        var window = new Window
        {
            Width = 300,
            Height = 200,
            Content = new ThrowOnMeasureElement()
        };

        PrepareWindowForLayout(window);

        var exception = Assert.Throws<TargetInvocationException>(
            () => InvokePrivateMethod(window, "UpdateLayoutForRender"));
        Assert.IsType<InvalidOperationException>(exception.InnerException);
        Assert.False(GetPrivateField<bool>(window, "_elideUiThreadDirtyRectsDuringFullLayout"));

        var lateRect = new Rect(5, 6, 7, 8);
        window.AddDirtyRect(lateRect);
        Assert.Contains(lateRect, GetPrivateField<List<Rect>>(window, "_dirtyFreeRects"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Window_RealizedRowDisplacementRepaintsVisibleOldAndNewBounds(bool clipToBounds)
    {
        var panel = new VirtualizingStackPanel { ClipToBounds = clipToBounds };
        var row = new Border();
        panel.Children.Add(row);
        var size = new Size(320, 240);
        var window = new Window { Width = size.Width, Height = size.Height, Content = panel };
        PrepareWindowForLayout(window);
        window.Measure(size);
        window.Arrange(new Rect(size));
        panel.Measure(new Size(160, 80));
        panel.Arrange(new Rect(35, 100, 160, 80));
        row.Measure(new Size(160, 24));
        row.Arrange(new Rect(0, -12, 160, 24));
        Assert.Same(window, row.GetWindowHostOrNull());

        var viewport = panel.GetDirtyRenderBounds();
        var before = row.GetDirtyRenderBounds();
        Assert.True(before.Top < viewport.Top && before.Bottom > viewport.Top);
        var visibleBefore = clipToBounds ? Rect.Intersect(before, viewport) : before;
        var dirtyElements = GetPrivateField<IDictionary>(window, "_dirtyElements");
        var freeRects = GetPrivateField<List<Rect>>(window, "_dirtyFreeRects");
        window.AddDirtyElement(row);
        InvokePrivateMethod(window, "ComputeDirtyRegions", dirtyElements, freeRects);
        Assert.Equal(visibleBefore, row.LastDirtyBounds);
        dirtyElements.Clear();
        freeRects.Clear();

        row.InvalidateArrange();
        row.Arrange(new Rect(0, 8, 160, 24));
        var after = row.GetDirtyRenderBounds();
        Assert.Equal(visibleBefore, Assert.Single(freeRects));
        var final = InvokePrivateMethod<DirtyRegionAggregator>(
            window, "ComputeDirtyRegions", dirtyElements, freeRects);
        Assert.Equal(Rect.Union(visibleBefore, after), final.GetBoundingBox());
        Assert.Equal(after, row.LastDirtyBounds);

        dirtyElements.Clear();
        freeRects.Clear();
        row.InvalidateArrange();
        row.Arrange(new Rect(0, -32, 160, 24));
        var outside = row.GetDirtyRenderBounds();
        var visibleOutside = clipToBounds ? Rect.Intersect(outside, viewport) : outside;
        Assert.Equal(after, Assert.Single(freeRects));
        final = InvokePrivateMethod<DirtyRegionAggregator>(
            window, "ComputeDirtyRegions", dirtyElements, freeRects);
        Assert.Equal(Rect.Union(after, visibleOutside), final.GetBoundingBox());
        Assert.Equal(visibleOutside, row.LastDirtyBounds);
    }

    [Fact]
    public void Window_ViewportDamageCoversResizedRowAndItsChildren()
    {
        var child = new Border();
        var row = new Border { Child = child };
        var viewport = new VirtualizingStackPanel { ClipToBounds = true };
        viewport.Children.Add(row);
        var size = new Size(320, 240);
        var window = new Window { Width = size.Width, Height = size.Height, Content = viewport };
        window.Measure(size);
        window.Arrange(new Rect(size));
        viewport.Arrange(new Rect(35, 65, 160, 80));
        row.Arrange(new Rect(0, -12, 160, 30));
        var before = child.GetDirtyRenderBounds();
        var rects = GetPrivateField<List<Rect>>(window, "_dirtyFreeRects");
        rects.Clear();

        var damage = Assert.IsType<UIElement.LayoutViewportDamage>(viewport.InvalidateArrangedChildrenViewport());
        row.ArrangeInViewport(new Rect(0, 9, 145, 42), damage);

        Assert.Equal(new Size(145, 42), child.RenderSize);
        Assert.NotEqual(before, child.GetDirtyRenderBounds());
        Assert.Equal(viewport.GetScreenBounds(), Assert.Single(rects));

        var dirtyElements = GetPrivateField<IDictionary>(window, "_dirtyElements");
        dirtyElements.Clear();
        rects.Clear();
        child.RenderTransform = new TranslateTransform(80, 0);
        var entry = Assert.IsAssignableFrom<object>(dirtyElements[child]);
        Assert.Equal(viewport.GetScreenBounds(), GetPrivateField<Rect>(entry, "PrevPaintedBounds"));

        rects.Clear();
        row.Arrange(new Rect(0, 20, 140, 48));
        Assert.NotEmpty(rects);
    }

    [Fact]
    public void Window_BackBufferConvergence_IsOnlyRequiredForPartialD3D12Targets()
    {
        Assert.True(Window.RequiresBackBufferConvergence(RenderBackend.D3D12, supportsPartialPresentation: true));
        Assert.False(Window.RequiresBackBufferConvergence(RenderBackend.D3D12, supportsPartialPresentation: false));
        Assert.False(Window.RequiresBackBufferConvergence(RenderBackend.Vulkan, supportsPartialPresentation: true));
        Assert.False(Window.RequiresBackBufferConvergence(RenderBackend.Software, supportsPartialPresentation: true));
    }

    [Theory]
    [InlineData(4, 8, 32)]
    [InlineData(6, 12, 32)]
    [InlineData(16, 32, 48)]
    [InlineData(33, 50, 50)]
    public void Window_BackBufferConvergence_UsesScrollCadenceAndKeepsLiveResizeImmediate(
        int frameIntervalMs, int expectedNormalDelay, int expectedScrollDelay)
    {
        Assert.Equal(expectedNormalDelay, Window.ComputeBackBufferConvergenceDelayMs(frameIntervalMs, isSizing: false));
        Assert.Equal(expectedScrollDelay, Window.ComputeBackBufferConvergenceDelayMs(frameIntervalMs, isSizing: false, scrollFrame: true));
        Assert.Equal(1, Window.ComputeBackBufferConvergenceDelayMs(frameIntervalMs, isSizing: true, scrollFrame: true));
    }

    [Fact]
    public void Window_LiveResize_ArmsConvergenceWithoutAQuietPeriodDeadline()
    {
        var window = new Window { Width = 300, Height = 200 };
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(native, 300, 200, new nint(0x212F));
        SetPrivateProperty(window, "RenderTarget", renderTarget);
        SetPrivateField(window, "_isSizing", true);

        InvokePrivateMethod(window, "HandlePresentedFrameFlush", false, false);

        Assert.Equal(1, GetPrivateField<int>(window, "_partialPresentsToFlush"));
        Assert.Equal(1, Window.ComputeBackBufferConvergenceDelayMs(CompositionTarget.FrameIntervalMs, isSizing: true));
    }

    [Fact]
    public void Window_ConvergenceFrameClockWakeBeforeDeadline_KeepsFlushArmed()
    {
        var window = new Window { Width = 300, Height = 200 };
        window.Measure(new Size(300, 200));
        window.Arrange(new Rect(0, 0, 300, 200));
        var native = new RenderTargetTestNative { BeginDrawResult = (int)JaliumResult.InvalidState };
        using var renderTarget = CreateRenderTarget(native, 300, 200, new nint(0x2132));
        SetPrivateProperty(window, "RenderTarget", renderTarget);
        SetPrivateField(window, "_fullInvalidation", false);
        GetPrivateField<IDictionary>(window, "_dirtyElements").Clear();
        GetPrivateField<List<Rect>>(window, "_dirtyFreeRects").Clear();
        InvokePrivateMethod(window, "HandlePresentedFrameFlush", false, false);

        long future = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency;
        SetPrivateField(window, "_backBufferConvergenceDeadline", future);
        InvokePrivateMethod(window, "RenderFrame");

        Assert.Equal(1, GetPrivateField<int>(window, "_partialPresentsToFlush"));
        Assert.Equal(0, native.BeginDrawCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Window_ScrollActivity_PostsEarlyOnlyAfterADisplayInterval(bool recentFrame, bool thumbDrag)
    {
        var window = new Window { Width = 300, Height = 200 };
        var hwnd = new nint(0x2134);
        using var renderTarget = CreateRenderTarget(new RenderTargetTestNative(), 300, 200, hwnd);
        SetPrivateField(window, "_dispatcher", Dispatcher.GetForCurrentThread());
        SetPrivateField(window, "<Handle>k__BackingField", hwnd);
        SetPrivateField(window, "_nativeWindowHidden", false);
        SetPrivateProperty(window, "RenderTarget", renderTarget);
        if (recentFrame)
        {
            // Keep the test inside the interval even if the test thread is interrupted.
            long futureStart = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency;
            SetPrivateField(window, "_lastRenderFrameStart", futureStart);
        }

        try
        {
            if (thumbDrag)
            {
                var viewer = new ScrollViewer();
                var target = new WeakReference<ScrollViewer>(viewer);
                window.QueueScrollDragCommit(target);
                window.QueueScrollDragCommit(target);
                Assert.Single(GetPrivateField<Queue<WeakReference<ScrollViewer>>>(window, "_scrollDragCommits"));
            }
            else
            {
                window.NoteScrollOffsetChanged();
                window.NoteScrollOffsetChanged();
                Assert.NotEqual(0, GetPrivateField<long>(window, "_lastScrollOffsetChange"));
            }

            Assert.Equal(!recentFrame, HasRenderFlag(window, RenderFlag_Scheduled));
            Assert.Equal(recentFrame, HasRenderFlag(window, RenderFlag_DirtyBetween));
        }
        finally
        {
            SetPrivateField(window, "<Handle>k__BackingField", nint.Zero);
            SetPrivateProperty(window, "RenderTarget", null);
        }
    }

    [Fact]
    public void Window_ScrollOffsetChange_RequestsMetalFrameWithoutAScrollBarInvalidation()
    {
        var window = new Window { Width = 300, Height = 200 };
        var handle = new nint(0x2134);
        using var renderTarget = new RenderTarget(RenderBackend.Metal, new nint(0x1234),
            NativeSurfaceDescriptor.ForMacOSView(handle), 300, 200, false, new RenderTargetTestNative());
        SetPrivateField(window, "<Handle>k__BackingField", handle);
        SetPrivateField(window, "_nativeWindowHidden", false);
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        try
        {
            window.NoteScrollOffsetChanged();

            Assert.True(HasRenderFlag(window, RenderFlag_DirtyBetween));
            Assert.False(HasRenderFlag(window, RenderFlag_Scheduled));
        }
        finally
        {
            SetPrivateField(window, "<Handle>k__BackingField", nint.Zero);
            SetPrivateProperty(window, "RenderTarget", null);
        }
    }

    [Fact]
    public void Window_ThumbDrag_AppliesLatestContentOffsetBeforeDrawing()
    {
        ScrollBarTemplateTestHelper.Register();
        try
        {
            var content = new Border { Height = 1200 };
            var viewer = new ScrollViewer
            {
                Content = content,
                VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var size = new Size(300, 200);
            var window = new Window { Width = size.Width, Height = size.Height, Content = viewer };
            PrepareWindowForLayout(window);
            window.Measure(size);
            window.Arrange(new Rect(size));
            var bar = GetPrivateField<ScrollBar>(viewer, "_verticalScrollBar");
            Assert.True(viewer.ScrollableHeight >= 300);
            double initialTop = ((Visual)content).TransformToAncestor(viewer).Transform(new Point(0, 0)).Y;
            var hwnd = new nint(0x2133);
            var native = new RenderTargetTestNative
            {
                BeginDrawResult = (int)JaliumResult.InvalidState,
                OnBeginDraw = () =>
                {
                    Assert.Equal(300, viewer.VerticalOffset, 3);
                    var top = ((Visual)content).TransformToAncestor(viewer).Transform(new Point(0, 0)).Y;
                    Assert.Equal(initialTop - 300, top, 3);
                }
            };
            using var renderTarget = CreateRenderTarget(native, 300, 200, hwnd);
            SetPrivateProperty(window, "RenderTarget", renderTarget);
            SetPrivateField(window, "<Handle>k__BackingField", hwnd);
            try
            {
                bar.RaiseEvent(new ScrollEventArgs(ScrollBar.ScrollEvent, ScrollEventType.ThumbTrack, 100) { Source = bar });
                bar.RaiseEvent(new ScrollEventArgs(ScrollBar.ScrollEvent, ScrollEventType.ThumbTrack, 300) { Source = bar });
                Assert.Equal(0, viewer.VerticalOffset, 3);

                window.ForceRenderFrame();

                Assert.Equal(1, native.BeginDrawCalls);
            }
            finally
            {
                SetPrivateField(window, "<Handle>k__BackingField", nint.Zero);
                SetPrivateProperty(window, "RenderTarget", null);
            }
        }
        finally
        {
            ScrollBarTemplateTestHelper.Reset();
        }
    }

    [RequiresBackendFact(RenderBackend.Software)]
    public void Window_OnlyReplaysInvalidationsThatSurviveTheFrameSnapshot()
    {
        using var context = RenderContext.CreateRasterizerContext();
        using var renderTarget = context.CreateOffscreenRenderTarget(300, 200);
        var element = new InvalidateOnMeasureElement();
        var window = new InvalidateOnRenderWindow { Width = 300, Height = 200, Content = element };
        PrepareWindowForLayout(window);
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        try
        {
            window.ForceRenderFrame();
            SetPrivateField(window, "<Handle>k__BackingField", new nint(0x2135));

            element.InvalidateMeasure();
            SetPrivateField(window, "_renderState", 0);
            int measuresBefore = element.MeasureCount;
            window.ForceRenderFrame();
            Assert.True(element.MeasureCount > measuresBefore);
            Assert.False(HasRenderFlag(window, RenderFlag_DirtyBetween));

            element.InvalidateMeasure();
            SetPrivateField(window, "_renderState", 0);
            window.DuringRender = element.InvalidateVisual;
            window.ForceRenderFrame();
            Assert.True(HasRenderFlag(window, RenderFlag_DirtyBetween));
            Assert.Contains(element, GetPrivateField<IDictionary>(window, "_dirtyElements").Keys.Cast<object>());
        }
        finally
        {
            SetPrivateField(window, "<Handle>k__BackingField", nint.Zero);
            InvokePrivateMethod(window, "ReleaseDrawingContextBeforeRenderTargetDisposal", true);
            SetPrivateProperty(window, "RenderTarget", null);
        }
    }

    [Fact]
    public void Window_FinalConvergenceFlush_ClearsStaleDirtyHistory()
    {
        var window = new Window { Width = 300, Height = 200 };
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(native, 300, 200, new nint(0x2130));
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        var history = window.DirtyHistoryForTests;
        history[0] = [new Rect(0, 0, 300, 200)];
        history[1] = [new Rect(20, 30, 40, 50)];
        SetPrivateField(window, "_dirtyHistoryIndex", 1);
        SetPrivateField(window, "_partialPresentsToFlush", 1);

        InvokePrivateMethod(window, "HandlePresentedFrameFlush", true, false);

        Assert.Equal(0, GetPrivateField<int>(window, "_partialPresentsToFlush"));
        Assert.Equal(0, window.DirtyHistoryIndexForTests);
        Assert.All(history, Assert.Null);
    }

    [Fact]
    public void Window_IntermediateConvergenceFlush_RetainsHistoryForRemainingBuffer()
    {
        var window = new Window { Width = 300, Height = 200 };
        var native = new RenderTargetTestNative();
        using var renderTarget = CreateRenderTarget(native, 300, 200, new nint(0x2131));
        SetPrivateProperty(window, "RenderTarget", renderTarget);

        var fullWindow = new[] { new Rect(0, 0, 300, 200) };
        var history = window.DirtyHistoryForTests;
        history[0] = fullWindow;
        SetPrivateField(window, "_partialPresentsToFlush", 2);

        InvokePrivateMethod(window, "HandlePresentedFrameFlush", true, false);

        Assert.Equal(1, GetPrivateField<int>(window, "_partialPresentsToFlush"));
        Assert.Same(fullWindow, history[0]);
    }

    private static RenderTarget CreateRenderTarget(
        RenderTargetTestNative native,
        int width,
        int height,
        nint hwnd,
        bool useComposition = false)
    {
        return new RenderTarget(
            backend: RenderBackend.D3D12,
            contextHandle: new nint(0x1234),
            surface: NativeSurfaceDescriptor.ForWindowsHwnd(hwnd, composition: useComposition),
            width: width,
            height: height,
            useComposition: useComposition,
            native: native);
    }

    private static bool HasRenderFlag(Window window, int flag)
    {
        var state = GetPrivateField<int>(window, "_renderState");
        return (state & flag) != 0;
    }

    private static T GetPrivateField<T>(object instance, string fieldName)
    {
        var field = FindInstanceField(instance.GetType(), fieldName);
        Assert.NotNull(field);
        return (T)field!.GetValue(instance)!;
    }

    private static void SetPrivateField(object instance, string fieldName, object? value)
    {
        var field = FindInstanceField(instance.GetType(), fieldName);
        Assert.NotNull(field);
        field!.SetValue(instance, value);
    }

    private static void InvokePrivateMethod(object instance, string methodName, params object?[]? arguments)
    {
        var method = FindInstanceMethod(instance.GetType(), methodName, arguments);
        Assert.NotNull(method);
        method!.Invoke(instance, arguments);
    }

    private static T InvokePrivateMethod<T>(object instance, string methodName, params object?[]? arguments)
    {
        var method = FindInstanceMethod(instance.GetType(), methodName, arguments);
        Assert.NotNull(method);
        return (T)method!.Invoke(instance, arguments)!;
    }

    private static FieldInfo? FindInstanceField(Type type, string fieldName)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            var field = current.GetField(
                fieldName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (field is not null)
            {
                return field;
            }
        }

        return null;
    }

    private static MethodInfo? FindInstanceMethod(Type type, string methodName, object?[]? arguments)
    {
        arguments ??= Array.Empty<object?>();
        for (var current = type; current is not null; current = current.BaseType)
        {
            var method = current.GetMethods(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .FirstOrDefault(candidate =>
                {
                    if (candidate.Name != methodName)
                    {
                        return false;
                    }

                    var parameters = candidate.GetParameters();
                    if (parameters.Length != arguments.Length)
                    {
                        return false;
                    }

                    for (int i = 0; i < parameters.Length; i++)
                    {
                        if (arguments[i] != null && !parameters[i].ParameterType.IsInstanceOfType(arguments[i]))
                        {
                            return false;
                        }
                    }

                    return true;
                });
            if (method is not null)
            {
                return method;
            }
        }

        return null;
    }

    private static PropertyInfo? FindInstanceProperty(Type type, string propertyName)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            var property = current.GetProperty(
                propertyName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (property is not null)
            {
                return property;
            }
        }

        return null;
    }

    private static void SetPrivateProperty(object instance, string propertyName, object? value)
    {
        var property = FindInstanceProperty(instance.GetType(), propertyName);
        Assert.NotNull(property);
        property!.SetValue(instance, value);
    }

    private static void PrepareWindowForLayout(Window window)
    {
        // macOS windows start Collapsed. These isolated layout contracts need
        // the display visibility, without requesting a native Show operation.
        if (OperatingSystem.IsMacOS())
        {
            InvokePrivateMethod(window, "SetMacOSVisibilityForDisplay", Visibility.Visible);
        }
        Assert.Equal(Visibility.Visible, window.Visibility);
        Assert.Equal(nint.Zero, window.Handle);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SyntheticOleRegistration RegisterSyntheticOleStateAndRevoke(nint hwnd)
    {
        var stateType = typeof(Window).Assembly.GetType("Jalium.UI.OleDropTarget+DropTargetState");
        Assert.NotNull(stateType);
        var state = Activator.CreateInstance(stateType!, nonPublic: true);
        Assert.NotNull(state);

        const BindingFlags instanceFields =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var windowField = stateType!.GetField("Window", instanceFields);
        var selfHandleField = stateType.GetField("SelfHandle", instanceFields);
        var comObjectField = stateType.GetField("ComObject", instanceFields);
        var hwndField = stateType.GetField("Hwnd", instanceFields);
        var refCountField = stateType.GetField("RefCount", instanceFields);
        var destroyedField = stateType.GetField("Destroyed", instanceFields);
        var registeredField = stateType.GetField("Registered", instanceFields);
        Assert.NotNull(windowField);
        Assert.NotNull(selfHandleField);
        Assert.NotNull(comObjectField);
        Assert.NotNull(hwndField);
        Assert.NotNull(refCountField);
        Assert.NotNull(destroyedField);
        Assert.NotNull(registeredField);

        var window = new Window();
        // Exercise the real queue without enabling process-wide CSS styles.
        Styling.CssEvaluationScheduler.InvalidateElement(window);
        var weakWindow = new WeakReference<Window>(window);

        // Full-suite CSS tests leave the process-wide engine active. In that state,
        // Window construction queues attached subtree roots on this Dispatcher, and
        // those roots keep their Window alive until the next dispatcher turn. Queue
        // the same work explicitly so the native-destroy lifecycle is covered when
        // this test runs by itself too.
        Jalium.UI.Styling.CssEvaluationScheduler.InvalidateSubtree(window.OverlayLayer);
        Assert.True(Jalium.UI.Styling.CssEvaluationScheduler.HasPending(window.Dispatcher));

        var selfHandle = GCHandle.Alloc(state);
        var comObject = Marshal.AllocHGlobal(nint.Size * 2);

        // Model the ownership after a successful RegisterDragDrop call: _states owns
        // one reference and OLE owns one COM reference. Native HWND destruction can
        // release those references in either order, so managed revocation must sever
        // the Window root while the native reference still keeps the COM block alive.
        windowField!.SetValue(state, window);
        selfHandleField!.SetValue(state, selfHandle);
        comObjectField!.SetValue(state, comObject);
        hwndField!.SetValue(state, hwnd);
        refCountField!.SetValue(state, 2);
        registeredField!.SetValue(state, true);
        Marshal.WriteIntPtr(comObject, 0, nint.Zero);
        Marshal.WriteIntPtr(comObject, nint.Size, GCHandle.ToIntPtr(selfHandle));

        var statesField = typeof(OleDropTarget).GetField(
            "_states", BindingFlags.Static | BindingFlags.NonPublic);
        var statesGateField = typeof(OleDropTarget).GetField(
            "_statesGate", BindingFlags.Static | BindingFlags.NonPublic);
        var releaseStateReference = typeof(OleDropTarget).GetMethod(
            "ReleaseStateReference", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(statesField);
        Assert.NotNull(statesGateField);
        Assert.NotNull(releaseStateReference);
        var states = (IDictionary)statesField!.GetValue(null)!;
        var statesGate = statesGateField!.GetValue(null)!;
        lock (statesGate)
        {
            states.Add(hwnd, state);
        }

        SetPrivateField(window, "<Handle>k__BackingField", hwnd);
        SetPrivateField(window, "_dropTargetRegistrationStarted", true);
        InvokePrivateMethod(window, "OnNativeDestroyed", hwnd);
        window.Dispatcher.ProcessQueue();
        // Layout and counter invalidations can post a second dispatcher turn.
        // Drain those turns too, retaining a bounded assertion against livelocks.
        for (int turn = 0; turn < 16 &&
             Styling.CssEvaluationScheduler.HasPending(window.Dispatcher); turn++)
        {
            Styling.CssEvaluationScheduler.FlushIfPending(window.Dispatcher);
            window.Dispatcher.ProcessQueue();
        }
        Assert.False(Jalium.UI.Styling.CssEvaluationScheduler.HasPending(window.Dispatcher));

        lock (statesGate)
        {
            Assert.False(states.Contains(hwnd));
        }
        Assert.True(GetPrivateField<bool>(window, "_managedTeardownCompleted"));
        Assert.True(GetPrivateField<bool>(window, "_dropTargetWindowClosing"));
        Assert.False(GetPrivateField<bool>(window, "_dropTargetRegistrationStarted"));
        Assert.Equal(nint.Zero, window.Handle);
        Assert.Null(windowField.GetValue(state));
        Assert.False((bool)registeredField.GetValue(state)!);
        Assert.Equal(1, (int)refCountField.GetValue(state)!);
        Assert.Equal(0, (int)destroyedField!.GetValue(state)!);
        Assert.True(((GCHandle)selfHandleField.GetValue(state)!).IsAllocated);
        Assert.Equal(comObject, (nint)comObjectField.GetValue(state)!);

        // A real apartment lease is deliberately not fabricated here: it is
        // apartment-affine and is covered by the dedicated STA registration tests.
        // The outstanding COM reference is released by Dispose after the weak-root
        // assertion, exactly as OLE would release it after native destruction.
        return new SyntheticOleRegistration(
            weakWindow,
            state,
            releaseStateReference!,
            refCountField,
            destroyedField,
            selfHandleField,
            comObjectField);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<RenderTargetDrawingContext> CreateAndReleaseWindowDrawingContext()
    {
        using var ownerContext = new RenderContext(RenderBackend.Software);
        using var renderTarget = new RenderTarget(
            backend: ownerContext.Backend,
            contextHandle: ownerContext.Handle,
            surface: NativeSurfaceDescriptor.ForWindowsHwnd(new nint(0x2111)),
            width: 64,
            height: 64,
            useComposition: false,
            native: new RenderTargetTestNative(),
            ownerContext: ownerContext);
        var window = new Window();
        var drawingContext = new RenderTargetDrawingContext(renderTarget, ownerContext);
        var weakContext = new WeakReference<RenderTargetDrawingContext>(drawingContext);

        SetPrivateField(window, "_drawingContext", drawingContext);
        InvokePrivateMethod(window, "ReleaseDrawingContextBeforeRenderTargetDisposal", true);
        Assert.Null(GetPrivateField<RenderTargetDrawingContext?>(window, "_drawingContext"));

        return weakContext;
    }

    private static void ForceFinalizers()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private sealed class SyntheticOleRegistration : IDisposable
    {
        private object? _state;
        private readonly MethodInfo _releaseStateReference;
        private readonly FieldInfo _refCountField;
        private readonly FieldInfo _destroyedField;
        private readonly FieldInfo _selfHandleField;
        private readonly FieldInfo _comObjectField;

        public SyntheticOleRegistration(
            WeakReference<Window> weakWindow,
            object state,
            MethodInfo releaseStateReference,
            FieldInfo refCountField,
            FieldInfo destroyedField,
            FieldInfo selfHandleField,
            FieldInfo comObjectField)
        {
            WeakWindow = weakWindow;
            _state = state;
            _releaseStateReference = releaseStateReference;
            _refCountField = refCountField;
            _destroyedField = destroyedField;
            _selfHandleField = selfHandleField;
            _comObjectField = comObjectField;
        }

        public WeakReference<Window> WeakWindow { get; }

        public void Dispose()
        {
            var state = Interlocked.Exchange(ref _state, null);
            if (state is null)
            {
                return;
            }

            var remaining = (uint)_releaseStateReference.Invoke(null, [state])!;
            Assert.Equal(0u, remaining);
            Assert.Equal(0, (int)_refCountField.GetValue(state)!);
            Assert.Equal(1, (int)_destroyedField.GetValue(state)!);
            Assert.False(((GCHandle)_selfHandleField.GetValue(state)!).IsAllocated);
            Assert.Equal(nint.Zero, (nint)_comObjectField.GetValue(state)!);
        }
    }

    private sealed class CloseOnRenderWindow : Window
    {
        public void InvokeOnRender(RenderTarget renderTarget) => OnRender(renderTarget);

        protected override void OnRender(RenderTarget renderTarget) => Close();
    }

    private sealed class InvalidateOnRenderWindow : Window
    {
        internal Action? DuringRender { get; set; }

        protected override void OnRender(RenderTarget renderTarget) => DuringRender?.Invoke();
    }

    private sealed class InvalidateOnMeasureElement : FrameworkElement
    {
        internal int MeasureCount { get; private set; }

        protected override Size MeasureOverride(Size availableSize)
        {
            MeasureCount++;
            InvalidateVisual();
            return new Size(40, 40);
        }
    }

    private sealed class CloseOnMeasureElement : FrameworkElement
    {
        private readonly Window _window;

        public CloseOnMeasureElement(Window window) => _window = window;

        public bool CloseCalled { get; private set; }

        protected override Size MeasureOverride(Size availableSize)
        {
            CloseCalled = true;
            _window.Close();
            return new Size(1, 1);
        }
    }

    private sealed class DirtyRectDuringMeasureElement : FrameworkElement
    {
        internal static readonly Rect UiThreadRect = new(10, 20, 30, 40);
        internal static readonly Rect BackgroundRect = new(50, 60, 70, 80);
        internal static readonly Rect AfterLayoutRect = new(90, 100, 110, 120);

        private readonly Window _window;

        public DirtyRectDuringMeasureElement(Window window) => _window = window;

        protected override Size MeasureOverride(Size availableSize)
        {
            _window.AddDirtyRect(UiThreadRect);
            var backgroundThread = new Thread(() => _window.AddDirtyRect(BackgroundRect))
            {
                IsBackground = true,
                Name = "WindowRenderSchedulingTests.DirtyRect",
            };
            backgroundThread.Start();
            if (!backgroundThread.Join(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Background dirty-rect thread did not exit.");
            }
            return new Size(100, 100);
        }
    }

    private sealed class DirtyElementDuringMeasureElement : FrameworkElement
    {
        private readonly Window _window;

        public DirtyElementDuringMeasureElement(Window window) => _window = window;

        public FrameworkElement UiThreadElement { get; } = new();

        public FrameworkElement BackgroundElement { get; } = new();

        protected override Size MeasureOverride(Size availableSize)
        {
            _window.AddDirtyElement(UiThreadElement, new Rect(1, 2, 3, 4));
            var backgroundThread = new Thread(() => _window.AddDirtyElement(BackgroundElement))
            {
                IsBackground = true,
                Name = "WindowRenderSchedulingTests.DirtyElement",
            };
            backgroundThread.Start();
            if (!backgroundThread.Join(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Background dirty-element thread did not exit.");
            }
            return new Size(100, 100);
        }
    }

    private sealed class ThrowOnMeasureElement : FrameworkElement
    {
        protected override Size MeasureOverride(Size availableSize) =>
            throw new InvalidOperationException("Synthetic layout failure");
    }
}
