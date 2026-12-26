using System.Diagnostics;
using Jalium.UI.Media;
using Jalium.UI.Threading;

namespace Jalium.UI.Tests;

public sealed class FrameCadenceTests
{
    [Theory]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(165)]
    [InlineData(240)]
    [InlineData(360)]
    [InlineData(1000)]
    public void LateWakeupsKeepTheDisplayPhaseInsteadOfAccumulatingDelay(int refreshRate)
    {
        // Deliberately not divisible by any display rate. Repeatedly rounding a
        // relative interval must not drift away from this two-second grid.
        const long frequency = 10_000_003;
        const long origin = 1_234_567_890_123;
        var cadence = new FrameCadence();
        long now = origin;
        long deadline = origin;

        for (int frame = 1; frame <= refreshRate * 2; frame++)
        {
            deadline = cadence.GetNextDeadline(now, frequency, refreshRate);
            double elapsedFrames = (deadline - origin) * (double)refreshRate / frequency;
            Assert.InRange(elapsedFrames, frame, frame + (double)refreshRate / frequency);

            // Simulate a varying scheduler/UI handoff delay after each wake.
            // The following deadline must still use the original display phase.
            now = deadline + (frame % 3) * (frequency / refreshRate / 20);
        }

        Assert.Equal(origin + 2 * frequency, deadline);
    }

    [Fact]
    public void RecheckingAnUnexpiredDeadlineDoesNotPostponeIt()
    {
        var cadence = new FrameCadence();
        long deadline = cadence.GetNextDeadline(10_000, 1_000_000, 144);

        Assert.Equal(deadline, cadence.GetNextDeadline(10_000, 1_000_000, 144));
        Assert.Equal(deadline, cadence.GetNextDeadline(deadline - 1, 1_000_000, 144));
        Assert.True(cadence.GetNextDeadline(deadline, 1_000_000, 144) > deadline);
    }

    [Theory]
    [InlineData(12, 20)]
    [InlineData(15, 20)]
    [InlineData(16, 30)]
    [InlineData(57, 70)]
    [InlineData(1_000_007, 1_000_020)]
    public void MissedFramesSkipExpiredOrTooCloseDeadlinesWithoutCatchUpBursts(long now, long expected)
    {
        var cadence = new FrameCadence();
        Assert.Equal(10, cadence.GetNextDeadline(0, 1000, 100));

        long deadline = cadence.GetNextDeadline(now, 1000, 100);

        Assert.Equal(expected, deadline);
        Assert.InRange(deadline - now, 5, 15);
        Assert.Equal(deadline, cadence.GetNextDeadline(now, 1000, 100));
        Assert.Equal(deadline + 10, cadence.GetNextDeadline(deadline, 1000, 100));
    }

    [Fact]
    public void ChangingRefreshRateStartsAtTheNewPeriodWithoutAnOldDeadline()
    {
        var cadence = new FrameCadence();
        Assert.Equal(110, cadence.GetNextDeadline(100, 1000, 100));

        Assert.Equal(107, cadence.GetNextDeadline(102, 1000, 200));
        Assert.Equal(127, cadence.GetNextDeadline(107, 1000, 50));
    }

    [Fact]
    public void ChangingClockFrequencyReanchorsTheSchedule()
    {
        var cadence = new FrameCadence();
        Assert.Equal(110, cadence.GetNextDeadline(100, 1000, 100));

        Assert.Equal(122, cadence.GetNextDeadline(102, 2000, 100));
    }

    [Fact]
    public void ResetAfterAnIdlePeriodStartsOneFullIntervalFromTheResumeTime()
    {
        var cadence = new FrameCadence();
        Assert.Equal(10, cadence.GetNextDeadline(0, 1000, 100));
        cadence.Reset();

        Assert.Equal(1_000_017, cadence.GetNextDeadline(1_000_007, 1000, 100));
    }

    [Fact]
    public void AClockEarlierThanTheOriginalAnchorStartsANewSchedule()
    {
        var cadence = new FrameCadence();
        Assert.Equal(110, cadence.GetNextDeadline(100, 1000, 100));

        Assert.Equal(15, cadence.GetNextDeadline(5, 1000, 100));
    }

    [Fact]
    public void LongRunningTimestampsKeepFractionalPeriodPrecision()
    {
        const long origin = 90_000_000_000_000_000;
        const long frequency = 1_000_000_000;
        var cadence = new FrameCadence();
        long now = origin;

        for (int frame = 0; frame < 165; frame++)
            now = cadence.GetNextDeadline(now, frequency, 165);

        Assert.Equal(origin + frequency, now);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(165)]
    [InlineData(240)]
    [InlineData(480)]
    public void InputDrainingLeavesAFrameBudgetAtHighRefreshRates(int refreshRate)
    {
        long normal = DispatcherCore.GetInputDrainBudgetTicks(refreshRate, backlogged: false);
        long backlogged = DispatcherCore.GetInputDrainBudgetTicks(refreshRate, backlogged: true);

        Assert.True(normal > 0);
        Assert.True(backlogged >= normal);
        Assert.True(normal <= Stopwatch.Frequency * .006 + 1);
        Assert.True(backlogged <= Stopwatch.Frequency * .016 + 1);
        Assert.True(normal <= (double)Stopwatch.Frequency / refreshRate / 2 + 1);
        Assert.True(backlogged <= (double)Stopwatch.Frequency / refreshRate + 1);
    }

    [Theory]
    [InlineData(false, 6)]
    [InlineData(true, 16)]
    public void InputDrainingAt60HzPreservesTheExistingFairnessBudget(bool backlogged, int milliseconds)
    {
        long ticks = DispatcherCore.GetInputDrainBudgetTicks(60, backlogged);
        Assert.InRange(ticks, Stopwatch.Frequency * milliseconds / 1000 - 1,
            Stopwatch.Frequency * milliseconds / 1000 + 1);
    }
}
