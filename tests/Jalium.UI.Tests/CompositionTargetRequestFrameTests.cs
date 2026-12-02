using System.Reflection;
using Jalium.UI.Core.Platform;
using Jalium.UI.Media;
using Jalium.UI.Threading;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class CompositionTargetRequestFrameTests
{
    [Fact]
    public void RequestFrame_DispatchesOnlyPendingWorkAndPreservesRequestsMadeDuringAFrame()
    {
        var dispatcher = Dispatcher.GetForCurrentThread();
        dispatcher.ProcessQueue();

        var compositionType = typeof(CompositionTarget);
        var keepAliveField = GetStaticField(compositionType, "_keepAliveUntilTick");
        var subscriberCountField = GetStaticField(compositionType, "_subscriberCount");
        var framePostedField = GetStaticField(compositionType, "_framePosted");
        var frameRequestedField = GetStaticField(compositionType, "_frameRequested");
        var suspendedField = GetStaticField(compositionType, "_suspended");
        var tick = compositionType.GetMethod("OnFrameTick", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Action<object?>>();

        var dispatcherCoreType = compositionType.Assembly.GetType("Jalium.UI.Threading.DispatcherCore")
            ?? throw new InvalidOperationException("DispatcherCore type not found.");
        var mainDispatcherField = GetStaticField(dispatcherCoreType, "_mainDispatcher");

        var previousKeepAlive = keepAliveField.GetValue(null);
        var previousSubscriberCount = subscriberCountField.GetValue(null);
        var previousFramePosted = framePostedField.GetValue(null);
        var previousFrameRequested = frameRequestedField.GetValue(null);
        var previousSuspended = suspendedField.GetValue(null);
        var previousMainDispatcher = mainDispatcherField.GetValue(null);
        var frameStarts = 0;
        Action handler = () =>
        {
            if (++frameStarts == 2)
                CompositionTarget.RequestFrame();
        };

        try
        {
            Dispatcher.SetAsMainThread();
            keepAliveField.SetValue(null, 0L);
            subscriberCountField.SetValue(null, 0);
            framePostedField.SetValue(null, 0);
            frameRequestedField.SetValue(null, 0);
            suspendedField.SetValue(null, false);
            CompositionTarget.FrameStarting += handler;

            CompositionTarget.RequestFrame();

            Assert.Equal(0, frameStarts);
            dispatcher.ProcessQueue();
            Assert.Equal(1, frameStarts);

            tick(null);
            dispatcher.ProcessQueue();
            Assert.Equal(1, frameStarts);

            // The keep-alive deadline is still active, so another invalidation joins the
            // refresh-paced loop instead of posting a second immediate frame.
            CompositionTarget.RequestFrame();
            dispatcher.ProcessQueue();
            Assert.Equal(1, frameStarts);

            CompositionTarget.RequestImmediateFrame();

            Assert.Equal(1, frameStarts);
            dispatcher.ProcessQueue();
            Assert.Equal(2, frameStarts);

            tick(null);
            dispatcher.ProcessQueue();
            Assert.Equal(3, frameStarts);

            tick(null);
            dispatcher.ProcessQueue();
            Assert.Equal(3, frameStarts);
        }
        finally
        {
            CompositionTarget.FrameStarting -= handler;
            dispatcher.ProcessQueue();
            keepAliveField.SetValue(null, previousKeepAlive);
            subscriberCountField.SetValue(null, previousSubscriberCount);
            framePostedField.SetValue(null, previousFramePosted);
            frameRequestedField.SetValue(null, previousFrameRequested);
            suspendedField.SetValue(null, previousSuspended);
            mainDispatcherField.SetValue(null, previousMainDispatcher);
        }
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, true)]
    public void MacOSDisplayTickRendersInTheFrameTurnWhenTheQueueDrains(
        bool hasPendingWork, bool processingDisabled, bool backgroundThread, bool enqueuesDuringFrame)
    {
        var dispatcher = Dispatcher.GetForCurrentThread();
        dispatcher.ProcessQueue();
        var compositionType = typeof(CompositionTarget);
        var mainDispatcherField = GetStaticField(dispatcher.CoreDispatcher.GetType(), "_mainDispatcher");
        var previousMainDispatcher = mainDispatcherField.GetValue(null);
        var tick = compositionType.GetMethod("OnMacOSFrameTick", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Action>();
        (string Name, object Value)[] state =
        [
            ("_timerRunning", true),
            ("_keepAliveUntilTick", long.MaxValue),
            ("_subscriberCount", 0),
            ("_framePosted", 0),
            ("_frameRequested", 1),
            ("_suspended", false),
        ];
        var fields = state.Select(entry => GetStaticField(compositionType, entry.Name)).ToArray();
        var previousValues = fields.Select(field => field.GetValue(null)).ToArray();
        var order = new List<string>();
        Action onFrameStarting = () =>
        {
            order.Add("frame");
            if (enqueuesDuringFrame)
                dispatcher.BeginInvokeCritical(() => order.Add("before render"));
        };
        Action onFrameReady = () => CompositionTarget.ScheduleRenderForFrame(dispatcher, () => order.Add("render"));

        try
        {
            Dispatcher.SetAsMainThread();
            for (int i = 0; i < fields.Length; i++)
                fields[i].SetValue(null, state[i].Value);
            CompositionTarget.FrameStarting += onFrameStarting;
            CompositionTarget.FrameReady += onFrameReady;

            if (hasPendingWork)
                dispatcher.BeginInvokeCritical(() => order.Add("pending"));

            if (processingDisabled)
            {
                using var disabled = dispatcher.DisableProcessing();
                tick();
                dispatcher.ProcessQueue();
                Assert.Empty(order);
            }
            else if (backgroundThread)
            {
                var worker = new Thread(() => tick());
                worker.Start();
                worker.Join();
            }
            else
            {
                tick();
            }

            bool queuedFrame = hasPendingWork || processingDisabled || backgroundThread;
            if (queuedFrame)
            {
                Assert.Empty(order);
            }
            else if (enqueuesDuringFrame)
            {
                Assert.Equal(["frame"], order);
            }
            else
            {
                Assert.Equal(["frame", "render"], order);
            }

            dispatcher.ProcessQueue();
            if (queuedFrame && enqueuesDuringFrame)
            {
                Assert.Equal(["pending", "frame"], order);
                dispatcher.ProcessQueue();
            }

            string[] expected = (hasPendingWork, enqueuesDuringFrame) switch
            {
                (true, true) => ["pending", "frame", "before render", "render"],
                (true, false) => ["pending", "frame", "render"],
                (false, true) => ["frame", "before render", "render"],
                _ => ["frame", "render"],
            };
            Assert.Equal(expected, order);
            dispatcher.ProcessQueue();
            Assert.Equal(expected, order);
        }
        finally
        {
            CompositionTarget.FrameStarting -= onFrameStarting;
            CompositionTarget.FrameReady -= onFrameReady;
            dispatcher.ProcessQueue();
            for (int i = 0; i < fields.Length; i++)
                fields[i].SetValue(null, previousValues[i]);
            mainDispatcherField.SetValue(null, previousMainDispatcher);
        }
    }

    [Fact]
    public void InlineWindowRenderFailureIsRaisedByTheDispatcher()
    {
        var dispatcher = Dispatcher.GetForCurrentThread();
        dispatcher.ProcessQueue();
        var failure = new InvalidOperationException("Frame rendering failed");

        Assert.True(dispatcher.CoreDispatcher.TryInvokeIdleCallback(
            () => throw failure, deferCriticalFailure: true));

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(dispatcher.ProcessQueue));
    }

    [Fact]
    public void MacOSDisplayChange_RearmsAtTheSameRateAndCoalescesNotifications()
    {
        var dispatcher = Dispatcher.GetForCurrentThread();
        dispatcher.ProcessQueue();
        var compositionType = typeof(CompositionTarget);
        var mainDispatcherField = GetStaticField(dispatcher.CoreDispatcher.GetType(), "_mainDispatcher");
        var previousMainDispatcher = mainDispatcherField.GetValue(null);
        var updateTimer = compositionType.GetMethod("UpdateMacOSFrameTimer", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Action>();
        var timer = new RecordingFrameTimer();
        (string Name, object? Value)[] state =
        [
            ("_timerRunning", true),
            ("_keepAliveUntilTick", long.MaxValue),
            ("_subscriberCount", 0),
            ("_refreshRate", 120),
            ("_macOSFrameTimerRate", 120),
            ("_macOSFrameTimer", timer),
            ("_frameTimer", null),
            ("_macOSFrameTimerDisplayChanged", false),
            ("_macOSFrameTimerUpdateQueued", false),
        ];
        var fields = state.Select(entry => GetStaticField(compositionType, entry.Name)).ToArray();
        var previousValues = fields.Select(field => field.GetValue(null)).ToArray();

        try
        {
            Dispatcher.SetAsMainThread();
            for (int i = 0; i < fields.Length; i++)
                fields[i].SetValue(null, state[i].Value);

            updateTimer();
            Assert.Empty(timer.Intervals);

            CompositionTarget.NotifyMacOSFrameTimerDisplayChanged();
            CompositionTarget.NotifyMacOSFrameTimerDisplayChanged();
            Assert.Empty(timer.Intervals);
            dispatcher.ProcessQueue();
            Assert.Equal([8333L], timer.Intervals);

            updateTimer();
            Assert.Equal([8333L], timer.Intervals);

            // A window can change the display while a queued stop is
            // overtaken by a new window restarting the clock.
            var running = GetStaticField(compositionType, "_timerRunning");
            running.SetValue(null, false);
            CompositionTarget.NotifyMacOSFrameTimerDisplayChanged();
            dispatcher.ProcessQueue();
            running.SetValue(null, true);
            updateTimer();
            Assert.Equal([8333L, 8333L], timer.Intervals);

            GetStaticField(compositionType, "_keepAliveUntilTick").SetValue(null, 0L);
            CompositionTarget.NotifyMacOSFrameTimerDisplayChanged();
            dispatcher.ProcessQueue();
            Assert.Equal([8333L, 8333L], timer.Intervals);
            Assert.Equal(1, timer.Disarms);
        }
        finally
        {
            dispatcher.ProcessQueue();
            for (int i = 0; i < fields.Length; i++)
                fields[i].SetValue(null, previousValues[i]);
            mainDispatcherField.SetValue(null, previousMainDispatcher);
        }
    }

    private sealed class RecordingFrameTimer : IFrameTimer
    {
        public List<long> Intervals { get; } = [];
        public int Disarms { get; private set; }
        public void Arm(long intervalMicroseconds) => throw new InvalidOperationException();
        public void ArmRepeating(long intervalMicroseconds) => Intervals.Add(intervalMicroseconds);
        public void Disarm() => Disarms++;
        public bool Wait(uint timeoutMs) => throw new InvalidOperationException();
        public void Dispose() { }
    }

    private static FieldInfo GetStaticField(Type type, string name) =>
        type.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException($"{type.FullName}.{name} field not found.");
}
