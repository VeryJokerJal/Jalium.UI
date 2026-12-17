using System.Reflection;
using System.Runtime.ExceptionServices;
using Jalium.UI.Media;
using Jalium.UI.Threading;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class CompositionTargetDispatcherLifetimeTests
{
    [Fact]
    public void RestartOnThemeOwnerThread_ResolvesDeferredResourcesWithAFreshQueue()
    {
        using var scope = new CompositionTargetTestScope();
        var worker = new DispatcherWorker(old =>
        {
            Dispatcher.SetAsMainThread();
            var resources = new ResourceDictionary();
            resources.AddDeferredResource("style", static (_, _) => new Style());
            int staleCalls = 0;
            var pending = old.InvokeAsync(() => { staleCalls++; });
            Dispatcher? duringShutdown = null;
            old.ShutdownFinished += (_, _) => duringShutdown = Dispatcher.CurrentDispatcher;

            old.CoreDispatcher.DisposeForHostRestart();
            Assert.Same(old, duringShutdown);
            Assert.Equal(DispatcherOperationStatus.Aborted, pending.Status);
            Assert.Null(Dispatcher.FromThread(Thread.CurrentThread));
            Assert.Null(Dispatcher.MainDispatcher);

            Dispatcher.SetAsMainThread();
            var next = Dispatcher.CurrentDispatcher;
            try
            {
                Assert.NotSame(old, next);
                Assert.Same(next, Dispatcher.MainDispatcher);
                Assert.Same(next, Assert.IsType<Style>(resources["style"]).Dispatcher);
                var late = old.InvokeAsync(() => { staleCalls++; });
                int handled = 0;
                next.BeginInvoke(() => handled++);
                next.ProcessQueue();
                Assert.Equal(DispatcherOperationStatus.Aborted, late.Status);
                Assert.Equal(0, staleCalls);
                Assert.Equal(1, handled);
            }
            finally
            {
                next.CoreDispatcher.DisposeForHostRestart();
            }
        });
        worker.Finish();
    }

    [Fact]
    public void RestartReleasesThreadSlotEvenWhenShutdownObserverThrows()
    {
        using var scope = new CompositionTargetTestScope();
        var worker = new DispatcherWorker(old =>
        {
            Dispatcher.SetAsMainThread();
            old.ShutdownFinished += (_, _) => throw new InvalidOperationException("test shutdown");
            var error = Assert.Throws<InvalidOperationException>(old.CoreDispatcher.DisposeForHostRestart);
            Assert.Equal("test shutdown", error.Message);
            Assert.Null(Dispatcher.FromThread(Thread.CurrentThread));
            Assert.Null(Dispatcher.MainDispatcher);
            var next = Dispatcher.CurrentDispatcher;
            try
            {
                Assert.NotSame(old, next);
                Assert.False(next.HasShutdownStarted);
            }
            finally
            {
                next.CoreDispatcher.DisposeForHostRestart();
            }
        });
        worker.Finish();
    }

    [Fact]
    public void PauseDropsAlreadyPostedFramesAndResumePreservesDamage()
    {
        using var scope = new CompositionTargetTestScope();
        var dispatcher = Dispatcher.CurrentDispatcher;
        Dispatcher.SetAsMainThread();
        int frames = 0;
        Action onFrame = () => frames++;
        CompositionTarget.FrameStarting += onFrame;
        try
        {
            CompositionTarget.RequestImmediateFrame();
            Assert.Equal(1, PostedFrame());
            CompositionTarget.SuspendRendering();
            dispatcher.ProcessQueue();
            Assert.Equal(0, frames);
            Assert.Equal(0, PostedFrame());

            var deadline = CompositionTargetTestScope.Field("_keepAliveUntilTick");
            deadline.SetValue(null, 0L);
            CompositionTarget.RequestImmediateFrame();
            Assert.Equal(0, PostedFrame());
            Assert.Equal(1, (int)CompositionTargetTestScope.Field("_frameRequested").GetValue(null)!);

            CompositionTarget.ResumeRendering();
            typeof(CompositionTarget).GetMethod("OnFrameTick", BindingFlags.NonPublic | BindingFlags.Static)!
                .CreateDelegate<Action<object?>>()(null);
            dispatcher.ProcessQueue();
            Assert.Equal(1, frames);
            Assert.Equal(0, PostedFrame());
        }
        finally
        {
            CompositionTarget.FrameStarting -= onFrame;
        }
    }

    [Fact]
    public void PauseStopsTheClockEvenWithAnActiveSubscriberAndAVisibleWindow()
    {
        using var scope = new CompositionTargetTestScope();
        var running = CompositionTargetTestScope.Field("_timerRunning");
        int before = RenderableWindows();
        EventHandler rendering = static (_, _) => { };
        CompositionTarget.Rendering += rendering;
        CompositionTarget.Subscribe();
        CompositionTarget.NotifyRenderableWindowAdded();
        try
        {
            Assert.True((bool)running.GetValue(null)!);
            for (int i = 0; i < 5; i++)
            {
                CompositionTarget.SuspendRendering();
                CompositionTarget.SuspendRendering();
                Assert.False((bool)running.GetValue(null)!);
                Assert.True(CompositionTarget.IsActive);
                Assert.Equal(before + 1, RenderableWindows());
                CompositionTarget.ResumeRendering();
                CompositionTarget.ResumeRendering();
                Assert.True((bool)running.GetValue(null)!);
            }
        }
        finally
        {
            CompositionTarget.NotifyRenderableWindowRemoved();
            CompositionTarget.Rendering -= rendering;
            CompositionTarget.Unsubscribe();
        }
    }

    [Fact]
    public void DisposingADispatcherAfterPostingAFrameReleasesTheAbortedRequest()
    {
        using var scope = new CompositionTargetTestScope();
        int frames = 0;
        Action onFrame = () => Interlocked.Increment(ref frames);
        CompositionTarget.FrameStarting += onFrame;
        try
        {
            var old = new DispatcherWorker(dispatcher =>
            {
                Dispatcher.SetAsMainThread();
                DispatcherOperation? operation = null;
                DispatcherHookEventHandler posted = (_, args) => operation = args.Operation;
                dispatcher.Hooks.OperationPosted += posted;
                CompositionTarget.RequestImmediateFrame();
                dispatcher.Hooks.OperationPosted -= posted;
                Assert.NotNull(operation);
                Assert.Equal(DispatcherOperationStatus.Pending, operation.Status);
                Assert.Equal(1, PostedFrame());

                // Stop new timer posts without executing the queued callback.
                // Dispose must release the request through its asynchronous abort.
                CompositionTarget.SuspendRendering();
                dispatcher.CoreDispatcher.Dispose();
                Assert.Equal(DispatcherOperationStatus.Aborted, operation.Status);
                Assert.Equal(0, PostedFrame());
            });
            old.Finish();

            var replacement = new DispatcherWorker(dispatcher =>
            {
                Dispatcher.SetAsMainThread();
                CompositionTarget.ResumeRendering();
                CompositionTarget.RequestImmediateFrame();
                dispatcher.ProcessQueue();
                Assert.Equal(1, frames);
            });
            replacement.Finish();
        }
        finally { CompositionTarget.FrameStarting -= onFrame; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetiringAnOldQueuedFrameDoesNotExecuteOrReleaseTheReplacementFrame(bool abortOld)
    {
        using var scope = new CompositionTargetTestScope();
        using var posted = new ManualResetEventSlim();
        using var retire = new ManualResetEventSlim();
        int frames = 0;
        int windows = RenderableWindows();
        Action onFrame = () => Interlocked.Increment(ref frames);
        CompositionTarget.FrameStarting += onFrame;
        var old = new DispatcherWorker(dispatcher =>
        {
            Dispatcher.SetAsMainThread();
            CompositionTarget.RequestImmediateFrame();
            CompositionTarget.SuspendRendering();
            posted.Set();
            Assert.True(retire.Wait(TimeSpan.FromSeconds(5)), "The replacement dispatcher did not publish its frame.");
            if (abortOld) dispatcher.CoreDispatcher.Dispose();
            else dispatcher.ProcessQueue();
        });
        var replacement = Dispatcher.CurrentDispatcher;
        try
        {
            Assert.True(posted.Wait(TimeSpan.FromSeconds(5)), "The old dispatcher did not queue a frame.");
            Dispatcher.SetAsMainThread();
            CompositionTarget.ResumeRendering();
            CompositionTarget.RequestImmediateFrame();
            CompositionTarget.SuspendRendering();
            retire.Set();
            old.Finish();

            Assert.Equal(windows, RenderableWindows());
            Assert.Equal(0, frames);
            Assert.Equal(1, PostedFrame());
            CompositionTarget.ResumeRendering();
            // This request must coalesce with the replacement's pending frame,
            // even after the former dispatcher pumps or aborts its old operation.
            CompositionTarget.RequestImmediateFrame();
            replacement.ProcessQueue();
            Assert.Equal(1, frames);
        }
        finally
        {
            retire.Set();
            old.Finish();
            CompositionTarget.FrameStarting -= onFrame;
            replacement.ProcessQueue();
        }
    }

    [Fact]
    public void CompletingAnOldRunningFrameDoesNotReleaseTheReplacementFrame()
    {
        using var scope = new CompositionTargetTestScope();
        using var entered = new ManualResetEventSlim();
        using var finishOldFrame = new ManualResetEventSlim();
        int oldThread = 0;
        int oldFrames = 0;
        int newFrames = 0;
        int oldFrameTimedOut = 0;
        Action onFrame = () =>
        {
            if (Environment.CurrentManagedThreadId == oldThread)
            {
                Interlocked.Increment(ref oldFrames);
                entered.Set();
                if (!finishOldFrame.Wait(TimeSpan.FromSeconds(5)))
                    Interlocked.Exchange(ref oldFrameTimedOut, 1);
            }
            else Interlocked.Increment(ref newFrames);
        };
        CompositionTarget.FrameStarting += onFrame;
        var old = new DispatcherWorker(dispatcher =>
        {
            oldThread = Environment.CurrentManagedThreadId;
            Dispatcher.SetAsMainThread();
            CompositionTarget.RequestImmediateFrame();
            dispatcher.ProcessQueue();
        });
        var replacement = Dispatcher.CurrentDispatcher;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)), "The old dispatcher did not start its frame.");
            Dispatcher.SetAsMainThread();
            CompositionTarget.RequestImmediateFrame();
            CompositionTarget.SuspendRendering();
            finishOldFrame.Set();
            old.Finish();

            Assert.Equal(0, oldFrameTimedOut);
            Assert.Equal(1, oldFrames);
            Assert.Equal(0, newFrames);
            Assert.Equal(1, PostedFrame());
            CompositionTarget.ResumeRendering();
            CompositionTarget.RequestImmediateFrame();
            replacement.ProcessQueue();
            Assert.Equal(1, newFrames);
        }
        finally
        {
            finishOldFrame.Set();
            old.Finish();
            CompositionTarget.FrameStarting -= onFrame;
            replacement.ProcessQueue();
        }
    }

    private static int PostedFrame() => (int)CompositionTargetTestScope.Field("_framePosted").GetValue(null)!;
    private static int RenderableWindows() => (int)CompositionTargetTestScope.Field("_renderableWindowCount").GetValue(null)!;

    internal sealed class DispatcherWorker
    {
        private readonly Thread _thread;
        private ExceptionDispatchInfo? _failure;

        internal DispatcherWorker(Action<Dispatcher> action)
        {
            _thread = new Thread(() =>
            {
                Dispatcher? dispatcher = null;
                try
                {
                    dispatcher = Dispatcher.CurrentDispatcher;
                    action(dispatcher);
                }
                catch (Exception error) { _failure = ExceptionDispatchInfo.Capture(error); }
                finally
                {
                    try { dispatcher?.CoreDispatcher.Dispose(); }
                    catch (Exception error) { _failure ??= ExceptionDispatchInfo.Capture(error); }
                }
            }) { IsBackground = true };
            if (OperatingSystem.IsWindows()) _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        internal void Finish()
        {
            Assert.True(_thread.Join(TimeSpan.FromSeconds(6)), "The frame dispatcher worker did not exit.");
            _failure?.Throw();
        }
    }
}

// These scheduler tests explicitly require no Rendering subscribers. Removing
// only the numeric subscriber count leaves live animation callbacks behind.
// Preserve those delegates through the normal event APIs and restore logical
// requests by posting real work, never by resurrecting an obsolete queue latch.
internal sealed class CompositionTargetTestScope : IDisposable
{
    private readonly bool _suspended;
    private readonly int _subscribers;
    private readonly long _keepAlive;
    private readonly int _requested;
    private readonly bool _hadPendingFrame;
    private readonly object? _mainDispatcher;
    private readonly Action? _starting;
    private readonly Action? _ready;
    private readonly EventHandler? _rendering;
    private readonly FieldInfo _mainField;

    internal CompositionTargetTestScope()
    {
        Dispatcher.CurrentDispatcher.ProcessQueue();
        _suspended = CompositionTarget.IsRenderingSuspended;
        CompositionTarget.SuspendRendering();
        _mainField = typeof(Dispatcher).Assembly.GetType("Jalium.UI.Threading.DispatcherCore")!
            .GetField("_mainDispatcher", BindingFlags.Static | BindingFlags.NonPublic)!;
        _mainDispatcher = _mainField.GetValue(null);
        _subscribers = (int)Field("_subscriberCount").GetValue(null)!;
        _keepAlive = (long)Field("_keepAliveUntilTick").GetValue(null)!;
        _requested = (int)Field("_frameRequested").GetValue(null)!;
        _hadPendingFrame = (int)Field("_framePosted").GetValue(null)! != 0;
        _starting = (Action?)Field("FrameStarting").GetValue(null);
        _ready = (Action?)Field("FrameReady").GetValue(null);
        _rendering = (EventHandler?)Field("Rendering").GetValue(null);
        RemoveHandlers();
        Field("_subscriberCount").SetValue(null, 0);
        Field("_keepAliveUntilTick").SetValue(null, 0L);
        Field("_frameRequested").SetValue(null, 0);
        CompositionTarget.ResumeRendering();
    }

    public void Dispose()
    {
        CompositionTarget.SuspendRendering();
        RemoveHandlers();
        foreach (var handler in Delegate.EnumerateInvocationList(_starting)) CompositionTarget.FrameStarting += handler;
        foreach (var handler in Delegate.EnumerateInvocationList(_ready)) CompositionTarget.FrameReady += handler;
        foreach (var handler in Delegate.EnumerateInvocationList(_rendering)) CompositionTarget.Rendering += handler;
        Field("_subscriberCount").SetValue(null, _subscribers);
        Field("_keepAliveUntilTick").SetValue(null, _keepAlive);
        Field("_frameRequested").SetValue(null, _requested);
        _mainField.SetValue(null, _mainDispatcher);
        if (!_suspended) CompositionTarget.ResumeRendering();
        if (_requested != 0 || _hadPendingFrame) CompositionTarget.RequestImmediateFrame();
    }

    private static void RemoveHandlers()
    {
        foreach (var handler in Delegate.EnumerateInvocationList((Action?)Field("FrameStarting").GetValue(null)))
            CompositionTarget.FrameStarting -= handler;
        foreach (var handler in Delegate.EnumerateInvocationList((Action?)Field("FrameReady").GetValue(null)))
            CompositionTarget.FrameReady -= handler;
        foreach (var handler in Delegate.EnumerateInvocationList((EventHandler?)Field("Rendering").GetValue(null)))
            CompositionTarget.Rendering -= handler;
    }

    internal static FieldInfo Field(string name) => typeof(CompositionTarget)
        .GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!;
}
