using System.Reflection;
using Jalium.UI.Core.Platform;
using Jalium.UI.Media;
using Jalium.UI.Threading;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class HighRefreshFrameSchedulingTests
{
    [Theory]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(165)]
    [InlineData(240)]
    [InlineData(360)]
    [InlineData(1000)]
    public void FrameIntervalPreservesTheSubMillisecondDisplayPeriod(int refreshRate)
    {
        using var scope = new CompositionTargetTestScope();
        int originalRate = CompositionTarget.RefreshRate;
        int originalLimit = (int)Field("_powerFrameRateLimit").GetValue(null)!;
        try
        {
            CompositionTarget.SetPowerFrameRateLimit(null, false);
            Assert.True(CompositionTarget.UpdateRefreshRate(refreshRate));

            double exactTicks = (double)TimeSpan.TicksPerSecond / refreshRate;
            Assert.InRange(CompositionTarget.FrameInterval.Ticks - exactTicks, 0, 1);
            Assert.Equal(CompositionTarget.FrameIntervalTicks, CompositionTarget.FrameInterval.Ticks);
        }
        finally
        {
            Field("_powerFrameRateLimit").SetValue(null, originalLimit);
            CompositionTarget.UpdateRefreshRate(originalRate);
        }
    }

    [Fact]
    public void VisibleWindowsUseTheHighestRateAndRetireOnlyTheirOwnRegistration()
    {
        using var scope = new CompositionTargetTestScope();
        int originalRate = CompositionTarget.RefreshRate;
        var slowWindow = new object();
        var fastWindow = new object();
        try
        {
            Assert.True(CompositionTarget.UpdateWindowRefreshRate(slowWindow, 60));
            Assert.Equal(60, CompositionTarget.RefreshRate);
            Assert.True(CompositionTarget.UpdateWindowRefreshRate(fastWindow, 165));
            Assert.Equal(165, CompositionTarget.RefreshRate);

            // Moving or repainting the low-refresh window must not impose its
            // cadence on the already visible high-refresh window.
            Assert.True(CompositionTarget.UpdateWindowRefreshRate(slowWindow, 60));
            Assert.Equal(165, CompositionTarget.RefreshRate);
            Assert.False(CompositionTarget.UpdateWindowRefreshRate(fastWindow, 1));
            Assert.False(CompositionTarget.UpdateWindowRefreshRate(fastWindow, 1001));
            Assert.Equal(165, CompositionTarget.RefreshRate);

            CompositionTarget.RemoveWindowRefreshRate(fastWindow);
            Assert.Equal(60, CompositionTarget.RefreshRate);
            CompositionTarget.RemoveWindowRefreshRate(fastWindow);
            Assert.Equal(60, CompositionTarget.RefreshRate);
            CompositionTarget.RemoveWindowRefreshRate(slowWindow);
            Assert.Equal(60, CompositionTarget.RefreshRate);
        }
        finally
        {
            CompositionTarget.RemoveWindowRefreshRate(fastWindow);
            CompositionTarget.RemoveWindowRefreshRate(slowWindow);
            CompositionTarget.UpdateRefreshRate(originalRate);
        }
    }

    [Fact]
    public void MacOSDisplayLinkFollowsPowerPolicyAndRemainsParkedWhenIdle()
    {
        using var scope = new CompositionTargetTestScope();
        var dispatcher = Dispatcher.GetForCurrentThread();
        dispatcher.ProcessQueue();
        var mainDispatcherField = dispatcher.CoreDispatcher.GetType()
            .GetField("_mainDispatcher", BindingFlags.NonPublic | BindingFlags.Static)!;
        var originalMainDispatcher = mainDispatcherField.GetValue(null);
        var updateTimer = typeof(CompositionTarget)
            .GetMethod("UpdateMacOSFrameTimer", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Action>();
        var timer = new RecordingFrameTimer();
        (string Name, object? Value)[] state =
        [
            ("_timerRunning", true),
            ("_keepAliveUntilTick", long.MaxValue),
            ("_subscriberCount", 0),
            ("_refreshRate", 165),
            ("_powerFrameRateLimit", int.MaxValue),
            ("_macOSFrameTimerRate", 0),
            ("_macOSFrameTimer", timer),
            ("_frameTimer", null),
            ("_macOSFrameTimerDisplayChanged", false),
            ("_macOSFrameTimerUpdateQueued", false),
        ];
        var fields = state.Select(entry => Field(entry.Name)).ToArray();
        var originalValues = fields.Select(field => field.GetValue(null)).ToArray();
        try
        {
            Dispatcher.SetAsMainThread();
            for (int index = 0; index < fields.Length; index++)
                fields[index].SetValue(null, state[index].Value);

            updateTimer();
            Assert.Equal([6061L], timer.Intervals);

            CompositionTarget.SetPowerFrameRateLimit(30, false);
            dispatcher.ProcessQueue();
            if (!OperatingSystem.IsMacOS())
                updateTimer();
            Assert.Equal([6061L, 33333L], timer.Intervals);

            CompositionTarget.SetPowerFrameRateLimit(null, false);
            dispatcher.ProcessQueue();
            if (!OperatingSystem.IsMacOS())
                updateTimer();
            Assert.Equal([6061L, 33333L, 6061L], timer.Intervals);

            Field("_keepAliveUntilTick").SetValue(null, 0L);
            updateTimer();
            Assert.Equal(1, timer.Disarms);

            // A policy/display change alone must not start rendering an idle
            // window. A later dirty frame will use the newest policy.
            CompositionTarget.SetPowerFrameRateLimit(null, true);
            CompositionTarget.UpdateRefreshRate(240);
            dispatcher.ProcessQueue();
            updateTimer();
            Assert.Equal([6061L, 33333L, 6061L], timer.Intervals);
            Assert.Equal(1, timer.Disarms);

            Field("_keepAliveUntilTick").SetValue(null, long.MaxValue);
            updateTimer();
            Assert.Equal([6061L, 33333L, 6061L, 33333L], timer.Intervals);
        }
        finally
        {
            dispatcher.ProcessQueue();
            for (int index = 0; index < fields.Length; index++)
                fields[index].SetValue(null, originalValues[index]);
            mainDispatcherField.SetValue(null, originalMainDispatcher);
        }
    }

    private sealed class RecordingFrameTimer : IFrameTimer
    {
        internal List<long> Intervals { get; } = [];
        internal int Disarms { get; private set; }
        public void Arm(long intervalMicroseconds) => throw new InvalidOperationException();
        public void ArmRepeating(long intervalMicroseconds) => Intervals.Add(intervalMicroseconds);
        public void Disarm() => Disarms++;
        public bool Wait(uint timeoutMs) => throw new InvalidOperationException();
        public void Dispose() { }
    }

    private static FieldInfo Field(string name) =>
        typeof(CompositionTarget).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException($"CompositionTarget.{name} field not found.");
}
