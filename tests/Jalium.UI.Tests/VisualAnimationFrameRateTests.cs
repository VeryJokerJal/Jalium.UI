using System.Diagnostics;
using System.Reflection;
using Jalium.UI;
using Jalium.UI.Animation;
using Jalium.UI.Controls;
using Jalium.UI.Media.Animation;
using Jalium.UI.Threading;

namespace Jalium.UI.Tests;

[Collection("Application")]
public class VisualAnimationFrameRateTests
{
    [Theory]
    [InlineData(60)]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(165)]
    [InlineData(240)]
    [InlineData(360)]
    [InlineData(480)]
    public void TimelineProgress_UsesElapsedTimeAtEveryDisplayCadence(int refreshRate)
    {
        var animation = new DoubleAnimation
        {
            From = 0,
            To = 100,
            Duration = new Duration(TimeSpan.FromSeconds(1))
        };
        var clock = animation.CreateClock();
        long start = Stopwatch.Frequency;
        clock.BeginAt(start);

        for (int frame = 1; frame <= refreshRate / 2; frame++)
            clock.Tick(start + (long)(frame * (double)Stopwatch.Frequency / refreshRate));
        clock.Tick(start + Stopwatch.Frequency / 2);
        Assert.Equal(50d, (double)clock.GetCurrentValue(0d, 100d), precision: 6);

        for (int frame = refreshRate / 2 + 1; frame <= refreshRate; frame++)
            clock.Tick(start + (long)(frame * (double)Stopwatch.Frequency / refreshRate));
        Assert.Equal(100d, (double)clock.GetCurrentValue(0d, 100d), precision: 6);
        Assert.False(clock.IsRunning);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(165)]
    [InlineData(240)]
    [InlineData(360)]
    [InlineData(480)]
    public void ToastFade_ProgressAndDurationDoNotDependOnFrameCount(int refreshRate)
    {
        var toast = new ToastNotificationItem { IsOpen = true, IsAutoDismissEnabled = false };
        try
        {
            Invoke(toast, "StartFadeIn");
            AdvanceFrames(toast, refreshRate, 0, 100);
            Assert.Equal(0.5, toast.Opacity, precision: 6);
            Assert.True(GetFadeTimer(toast)?.IsEnabled);

            AdvanceFrames(toast, refreshRate, 100, 200);
            Assert.Equal(1d, toast.Opacity);
            Assert.Null(GetFadeTimer(toast));

            Invoke(toast, "StartFadeOut");
            AdvanceFrames(toast, refreshRate, 0, 80);
            Assert.Equal(0.5, toast.Opacity, precision: 6);
            Assert.True(toast.IsOpen);

            AdvanceFrames(toast, refreshRate, 80, 160);
            Assert.Equal(0d, toast.Opacity);
            Assert.False(toast.IsOpen);
            Assert.Null(GetFadeTimer(toast));
        }
        finally { Invoke(toast, "StopFadeTimer"); }
    }

    [Fact]
    public void ToastFade_InterruptedFadeOutContinuesFromCurrentOpacity()
    {
        var toast = new ToastNotificationItem { IsOpen = true, IsAutoDismissEnabled = false };
        try
        {
            Invoke(toast, "StartFadeIn");
            Invoke(toast, "AdvanceFadeAnimation", 50d);
            Assert.Equal(0.25, toast.Opacity, precision: 6);

            Invoke(toast, "StartFadeOut");
            Invoke(toast, "AdvanceFadeAnimation", 20d);
            Assert.Equal(0.125, toast.Opacity, precision: 6);
            Invoke(toast, "AdvanceFadeAnimation", 40d);
            Assert.Equal(0d, toast.Opacity);
            Assert.False(toast.IsOpen);
            Assert.Null(GetFadeTimer(toast));
        }
        finally { Invoke(toast, "StopFadeTimer"); }
    }

    [Fact]
    public void ToastFade_LongFrameGapCompletesInOneCallback()
    {
        var toast = new ToastNotificationItem { IsOpen = true, IsAutoDismissEnabled = false };
        try
        {
            Invoke(toast, "StartFadeOut");
            Invoke(toast, "AdvanceFadeAnimation", 5000d);
            Invoke(toast, "AdvanceFadeAnimation", 5001d);

            Assert.False(toast.IsOpen);
            Assert.Equal(0d, toast.Opacity);
            Assert.Null(GetFadeTimer(toast));
        }
        finally { Invoke(toast, "StopFadeTimer"); }
    }

    [Fact]
    public void Editor_RepeatedStartsInTheSameFrame_DoNotInventElapsedTime()
    {
        var editor = new EditControl
        {
            ShowMinimap = false, IsScrollInertiaEnabled = true, ScrollInertiaDurationMs = 3000
        };
        editor.LoadText(string.Join('\n', Enumerable.Range(1, 500).Select(index => $"line {index}")));
        editor.Arrange(new Rect(0, 0, 260, 140));
        editor.UpdateScrollBarsForTesting(new Size(260, 140));
        long start = Stopwatch.GetTimestamp();
        try
        {
            RunFrame(start, editor.ScrollPageDown);
            Assert.True(editor.IsScrollAnimatingForTesting);
            Assert.Equal(0d, editor.VerticalOffsetForTesting);

            RunFrame(start, () =>
            {
                for (int input = 0; input < 8; input++) editor.ScrollPageDown();
            });
            Assert.Equal(0d, editor.VerticalOffsetForTesting);

            RunFrame(start + Stopwatch.Frequency / 240,
                () => Invoke(editor, "OnScrollAnimationTick", null!, EventArgs.Empty));
            Assert.True(editor.VerticalOffsetForTesting > 0);
            Assert.True(editor.IsScrollAnimatingForTesting);
        }
        finally { Invoke(editor, "CancelScrollAnimation"); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SpringFrames_PreserveFractionalTimeAndBoundSuspension(bool liquidGlass)
    {
        UIElement control = liquidGlass ? new Border() : new ToggleSwitch();
        string startMethod = liquidGlass ? "StartLgSpringTimer" : "StartSpringAnimation";
        string tickMethod = liquidGlass ? "OnLgSpringTick" : "OnSpringTick";
        string stopMethod = liquidGlass ? "StopLgSpringTimer" : "StopSpringAnimation";
        var axis = control.GetType().GetField(liquidGlass ? "_lgSpringX" : "_positionSpring",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var subscribed = control.GetType().GetField(liquidGlass ? "_lgSpringSubscribed" : "_springSubscribed",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        double origin = liquidGlass ? 1d : 0d;
        double target = liquidGlass ? 1.1 : 1d;
        axis.SetValue(control, new SpringAxis { Position = origin, Target = target });
        long start = Stopwatch.GetTimestamp();
        try
        {
            RunFrame(start, () =>
            {
                Invoke(control, startMethod);
                Invoke(control, tickMethod, null!, EventArgs.Empty);
            });
            Assert.Equal(origin, ((SpringAxis)axis.GetValue(control)!).Position);

            RunFrame(start + Math.Max(1, Stopwatch.Frequency / 4000),
                () => Invoke(control, tickMethod, null!, EventArgs.Empty));
            double afterFractionalFrame = ((SpringAxis)axis.GetValue(control)!).Position;
            Assert.InRange(afterFractionalFrame, origin + 1e-9, target - 1e-9);

            RunFrame(start + Stopwatch.Frequency * 10,
                () => Invoke(control, tickMethod, null!, EventArgs.Empty));
            var resumed = (SpringAxis)axis.GetValue(control)!;
            Assert.True(double.IsFinite(resumed.Position));
            Assert.True(double.IsFinite(resumed.Velocity));
            Assert.True((bool)subscribed.GetValue(control)!);
            Assert.NotEqual(target, resumed.Position);
        }
        finally { Invoke(control, stopMethod); }
    }

    private static void RunFrame(long timestamp, Action action)
    {
        var driver = new FrameAction(action);
        var subscription = new AnimationTickSubscription(driver, weak: false);
        AnimationManager.Register(subscription);
        try
        {
            AnimationManager.ProcessFrame(timestamp);
            Assert.True(driver.WasCalled);
            Assert.Null(driver.Error);
        }
        finally { AnimationManager.Unregister(subscription); }
    }

    private sealed class FrameAction(Action action) : IFrameAnimatable
    {
        internal bool WasCalled;
        internal Exception? Error;

        public bool OnAnimationFrame(long frameTimestamp)
        {
            WasCalled = true;
            try { action(); }
            catch (Exception error) { Error = error; }
            return false;
        }
    }

    private static void AdvanceFrames(ToastNotificationItem toast, int refreshRate,
        double fromMilliseconds, double toMilliseconds)
    {
        for (double elapsed = fromMilliseconds; elapsed < toMilliseconds;)
        {
            elapsed = Math.Min(toMilliseconds, elapsed + 1000d / refreshRate);
            Invoke(toast, "AdvanceFadeAnimation", elapsed);
        }
    }

    private static DispatcherTimer? GetFadeTimer(ToastNotificationItem toast) =>
        (DispatcherTimer?)typeof(ToastNotificationItem)
            .GetField("_fadeTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(toast);

    private static void Invoke(object target, string methodName, params object[] args) =>
        target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(target, args);
}
