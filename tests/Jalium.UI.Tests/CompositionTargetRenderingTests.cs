using System.Reflection;
using Jalium.UI;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

[Collection("Application")]
public class CompositionTargetRenderingTests
{
    [Fact]
    public void PowerSaveMode_CombinesWithThermalAndDisplayLimitsWithoutSchedulingFrames()
    {
        using var scope = new CompositionTargetTestScope();
        int originalRate = CompositionTarget.RefreshRate;
        try
        {
            CompositionTarget.UpdateRefreshRate(120);
            CompositionTarget.SetPowerFrameRateLimit(null, true);
            Assert.Equal(30, CompositionTarget.TargetFrameRate);
            CompositionTarget.SetPowerFrameRateLimit(60, true);
            Assert.Equal(30, CompositionTarget.TargetFrameRate);
            CompositionTarget.SetPowerFrameRateLimit(20, true);
            Assert.Equal(20, CompositionTarget.TargetFrameRate);
            CompositionTarget.SetPowerFrameRateLimit(20, false);
            Assert.Equal(20, CompositionTarget.TargetFrameRate);
            CompositionTarget.UpdateRefreshRate(24);
            CompositionTarget.SetPowerFrameRateLimit(null, true);
            Assert.Equal(24, CompositionTarget.TargetFrameRate);
            CompositionTarget.UpdateRefreshRate(90);
            Assert.Equal(30, CompositionTarget.TargetFrameRate);
            CompositionTarget.SetPowerFrameRateLimit(null, false);
            Assert.Equal(90, CompositionTarget.TargetFrameRate);
            Assert.Equal(0, (int)CompositionTargetTestScope.Field("_frameRequested").GetValue(null)!);
        }
        finally
        {
            CompositionTarget.SetPowerFrameRateLimit(null, false);
            CompositionTarget.UpdateRefreshRate(originalRate);
        }
    }

    [Fact]
    public void ThermalLimit_ChangesCadenceWithoutLosingTheDisplayRateOrRequestingWork()
    {
        using var scope = new CompositionTargetTestScope();
        int originalRate = CompositionTarget.RefreshRate;
        try
        {
            Assert.True(CompositionTarget.UpdateRefreshRate(120));
            CompositionTarget.SetPowerFrameRateLimit(30, false);
            Assert.Equal(120, CompositionTarget.RefreshRate);
            Assert.Equal(30, CompositionTarget.TargetFrameRate);
            Assert.Equal(33, CompositionTarget.FrameIntervalMs);
            Assert.Equal(333_334, CompositionTarget.FrameIntervalTicks);

            Assert.True(CompositionTarget.UpdateRefreshRate(24));
            Assert.Equal(24, CompositionTarget.TargetFrameRate);
            CompositionTarget.SetPowerFrameRateLimit(15, false);
            Assert.Equal(666_667, CompositionTarget.FrameIntervalTicks);
            CompositionTarget.SetPowerFrameRateLimit(null, false);
            Assert.Equal(24, CompositionTarget.TargetFrameRate);
            Assert.Equal(416_667, CompositionTarget.FrameIntervalTicks);
            Assert.Equal(0, (int)CompositionTargetTestScope.Field("_frameRequested").GetValue(null)!);
        }
        finally
        {
            CompositionTarget.SetPowerFrameRateLimit(null, false);
            CompositionTarget.UpdateRefreshRate(originalRate);
        }
    }

    [Fact]
    public void UpdateRefreshRate_InvalidDriverSentinel_PreservesLastKnownGoodRate()
    {
        var originalRate = CompositionTarget.RefreshRate;

        try
        {
            Assert.True(CompositionTarget.UpdateRefreshRate(144));
            Assert.Equal(144, CompositionTarget.RefreshRate);
            Assert.Equal(6, CompositionTarget.FrameIntervalMs);
            Assert.Equal(69_445, CompositionTarget.FrameIntervalTicks);

            // EnumDisplaySettings can report 0 or 1 for "default hardware
            // rate", especially while hybrid graphics changes display
            // ownership during a window move/resize. Neither is a literal Hz
            // value and neither may poison the process-wide frame clock.
            Assert.False(CompositionTarget.UpdateRefreshRate(1));
            Assert.Equal(144, CompositionTarget.RefreshRate);
            Assert.Equal(6, CompositionTarget.FrameIntervalMs);
            Assert.Equal(69_445, CompositionTarget.FrameIntervalTicks);

            Assert.False(CompositionTarget.UpdateRefreshRate(0));
            Assert.Equal(144, CompositionTarget.RefreshRate);

            Assert.False(CompositionTarget.UpdateRefreshRate(1001));
            Assert.Equal(144, CompositionTarget.RefreshRate);
        }
        finally
        {
            CompositionTarget.UpdateRefreshRate(originalRate);
        }
    }

    [Fact]
    public void Rendering_WhenOneSubscriberThrows_StillInvokesRemainingSubscribers()
    {
        int callCount = 0;
        EventHandler throwing = (_, _) => throw new InvalidOperationException("Injected test failure.");
        EventHandler healthy = (_, _) => callCount++;

        CompositionTarget.Rendering += throwing;
        CompositionTarget.Rendering += healthy;

        try
        {
            var raiseRendering = typeof(CompositionTarget).GetMethod(
                "RaiseRendering",
                BindingFlags.NonPublic | BindingFlags.Static);

            Assert.NotNull(raiseRendering);
            raiseRendering!.Invoke(null, null);
        }
        finally
        {
            CompositionTarget.Rendering -= healthy;
            CompositionTarget.Rendering -= throwing;
        }

        Assert.Equal(1, callCount);
    }
}
