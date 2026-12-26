using System.Reflection;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Threading;

namespace Jalium.UI.Tests;

public class ScrollViewerInertiaTests : IDisposable
{
    public ScrollViewerInertiaTests() => ScrollBarTemplateTestHelper.Register();
    public void Dispose() => ScrollBarTemplateTestHelper.Reset();
    [Fact]
    public void ScrollViewerInertia_DefaultSettings_ShouldBeEnabled()
    {
        var viewer = new ScrollViewer();
        Assert.True(viewer.IsScrollInertiaEnabled);
        Assert.Equal(300.0, viewer.ScrollInertiaDurationMs);
    }

    [Fact]
    public void ScrollViewerPanning_DefaultParameters_ShouldMatchWpfCompatibilityValues()
    {
        var viewer = new ScrollViewer();
        Assert.Equal(0.001, viewer.PanningDeceleration, precision: 6);
        Assert.Equal(1.0, viewer.PanningRatio, precision: 6);
    }

    [Fact]
    public void ScrollViewerInertia_FrameRateIndependent_ShouldMatchAcrossFps()
    {
        double offset60Fps = SimulateSmoothTickProgress(frameMs: 16, totalMs: 300);
        double offset20Fps = SimulateSmoothTickProgress(frameMs: 50, totalMs: 300);

        Assert.InRange(Math.Abs(offset60Fps - offset20Fps), 0, 3.0);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(165)]
    [InlineData(240)]
    [InlineData(360)]
    [InlineData(480)]
    public void SmoothScroll_DisplayRefreshRate_DoesNotAccelerateTheTail(int refreshRate)
    {
        foreach (var (start, target, totalMs) in new[]
        {
            (0d, 160d, 300d),
            (160d, 0d, 300d),
            (100d, 110d, 100d),
            (110d, 100d, 100d),
        })
        {
            double reference = SimulateSmoothTickProgress(1000d / 60, totalMs, target, start);
            double actual = SimulateSmoothTickProgress(1000d / refreshRate, totalMs, target, start);
            Assert.InRange(Math.Abs(reference - actual), 0, 1.0);
        }
    }

    [Fact]
    public void SmoothScroll_SubPixelFrames_AccumulateWithoutStoppingOrSpeedingUp()
    {
        var viewer = CreateConfiguredViewer(initialVerticalOffset: 100);
        viewer.ScrollInertiaDurationMs = 3000;
        SetPrivateField(viewer, "_smoothTargetY", 110d);
        SetPrivateField(viewer, "_isSmoothScrolling", true);

        InvokePrivateMethod(viewer, "AdvanceSmoothScrollByMilliseconds", 1000d / 240);
        Assert.Equal(100d, viewer.VerticalOffset);
        Assert.True(GetPrivateField<bool>(viewer, "_isSmoothScrolling"));

        for (int frame = 1; frame < 4; frame++)
            InvokePrivateMethod(viewer, "AdvanceSmoothScrollByMilliseconds", 1000d / 240);

        Assert.Equal(101d, viewer.VerticalOffset);
        Assert.True(GetPrivateField<bool>(viewer, "_isSmoothScrolling"));
    }

    [Fact]
    public void SmoothScroll_LongFrameGap_UsesTheBoundedResumeStep()
    {
        double reference = SimulateSmoothTickProgress(100d, 100d);
        double resumed = SimulateSmoothTickProgress(5000d, 5000d);

        Assert.Equal(reference, resumed);
        Assert.InRange(resumed, 1d, 599d);
    }

    [Fact]
    public void ScrollViewerInertia_DurationZero_ShouldSnapToImmediateWheelPath()
    {
        var viewer = CreateConfiguredViewer();
        viewer.IsScrollInertiaEnabled = true;
        viewer.ScrollInertiaDurationMs = 0;

        var wheel = CreateMouseWheel(new Point(8, 8), -120, ModifierKeys.None, timestamp: 1);
        viewer.RaiseEvent(wheel);

        Assert.False(GetPrivateField<bool>(viewer, "_isSmoothScrolling"));
        Assert.True(viewer.VerticalOffset > 0);
    }

    [Fact]
    public void ScrollViewer_VerticalSmoothWheel_ShouldPreserveHorizontalOffset()
    {
        var viewer = CreateConfiguredViewer(
            initialVerticalOffset: 100,
            extentHeight: 2000,
            viewportHeight: 100,
            extentWidth: 1000,
            viewportWidth: 100);
        viewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        viewer.ScrollToHorizontalOffset(350.25);

        viewer.RaiseEvent(CreateMouseWheel(
            new Point(8, 8),
            -120,
            ModifierKeys.None,
            timestamp: 1));

        Assert.True(GetPrivateField<bool>(viewer, "_isSmoothScrolling"));
        Assert.Equal(TimeSpan.Zero, GetPrivateField<DispatcherTimer>(viewer, "_smoothScrollTimer").Interval);
        InvokePrivateMethod(viewer, "AdvanceSmoothScrollByMilliseconds", 16L);

        Assert.Equal(350.25, viewer.HorizontalOffset, precision: 3);
        Assert.True(viewer.VerticalOffset > 100);
    }

    [Theory]
    [InlineData(2000.0, 160.0)]
    [InlineData(260.4, 160.4)]
    public void SmoothScroll_HighRefreshFrames_ReachesTarget(double extentHeight, double target)
    {
        var viewer = CreateConfiguredViewer(initialVerticalOffset: 0, extentHeight: extentHeight);
        SetPrivateField(viewer, "_smoothTargetY", target);
        SetPrivateField(viewer, "_smoothTargetX", 0.0);
        SetPrivateField(viewer, "_isSmoothScrolling", true);

        for (var frame = 0;
             frame < 512 && GetPrivateField<bool>(viewer, "_isSmoothScrolling");
             frame++)
        {
            InvokePrivateMethod(viewer, "AdvanceSmoothScrollByMilliseconds", 1000.0 / 240);
        }

        Assert.False(GetPrivateField<bool>(viewer, "_isSmoothScrolling"));
        Assert.Equal(target, viewer.VerticalOffset, precision: 3);
    }

    [Fact]
    public void ScrollViewer_WheelOverScrollBarTrack_ShouldMatchContentWheelDistance()
    {
        var contentViewer = CreateConfiguredViewer(initialVerticalOffset: 100);
        contentViewer.IsScrollInertiaEnabled = false;
        InvokePrivateMethod(contentViewer, "UpdateScrollBarMetrics");

        contentViewer.RaiseEvent(CreateMouseWheel(new Point(8, 8), -120, ModifierKeys.None, timestamp: 1));
        double contentOffset = contentViewer.VerticalOffset;

        var scrollBarViewer = CreateConfiguredViewer(initialVerticalOffset: 100);
        scrollBarViewer.IsScrollInertiaEnabled = false;
        InvokePrivateMethod(scrollBarViewer, "UpdateScrollBarMetrics");

        var verticalBar = GetPrivateField<ScrollBar>(scrollBarViewer, "_verticalScrollBar");
        verticalBar.RaiseEvent(CreateMouseWheel(new Point(6, 6), -120, ModifierKeys.None, timestamp: 2));

        Assert.Equal(contentOffset, scrollBarViewer.VerticalOffset, precision: 3);
    }

    [Fact]
    public void ScrollViewer_DisablingInertia_ShouldSnapPendingSmoothScrollImmediately()
    {
        var viewer = CreateConfiguredViewer(initialVerticalOffset: 100);
        viewer.IsScrollInertiaEnabled = true;
        viewer.ScrollInertiaDurationMs = 300;

        SetPrivateField(viewer, "_smoothTargetY", 420.0);
        SetPrivateField(viewer, "_smoothTargetX", 0.0);
        SetPrivateField(viewer, "_isSmoothScrolling", true);

        viewer.IsScrollInertiaEnabled = false;

        Assert.False(GetPrivateField<bool>(viewer, "_isSmoothScrolling"));
        Assert.Equal(420.0, viewer.VerticalOffset, precision: 3);
    }

    [Fact]
    public void ScrollViewer_NonWheelInputs_ShouldRemainImmediate()
    {
        var viewer = CreateConfiguredViewer(initialVerticalOffset: 100);
        SetPrivateField(viewer, "_smoothTargetY", 900.0);
        SetPrivateField(viewer, "_isSmoothScrolling", true);

        var key = new KeyEventArgs(UIElement.KeyDownEvent, Key.PageDown, ModifierKeys.None, isDown: true, isRepeat: false, timestamp: 2);
        viewer.RaiseEvent(key);

        Assert.True(key.Handled);
        Assert.False(GetPrivateField<bool>(viewer, "_isSmoothScrolling"));
        Assert.Equal(200.0, viewer.VerticalOffset, precision: 3);
    }

    [Fact]
    public void ScrollViewer_DraggingThumb_ShouldRemainImmediate()
    {
        var viewer = CreateConfiguredViewer(
            initialVerticalOffset: 100,
            extentHeight: 1000,
            viewportHeight: 100,
            extentWidth: 100,
            viewportWidth: 100,
            width: 200,
            height: 120);

        viewer.IsScrollInertiaEnabled = true;
        viewer.ScrollInertiaDurationMs = 3000;
        SetPrivateField(viewer, "_smoothTargetY", 800.0);
        SetPrivateField(viewer, "_isSmoothScrolling", true);
        SetPrivateField(viewer, "_verticalScrollBarShown", true);

        var trackHeight = viewer.RenderSize.Height - 32; // minus 2 * ScrollButtonSize
        var thumbHeight = Math.Max(20, (viewer.ViewportHeight / viewer.ExtentHeight) * trackHeight);
        var thumbTop = 16 + (viewer.VerticalOffset / viewer.ScrollableHeight) * (trackHeight - thumbHeight);

        var start = new Point(viewer.RenderSize.Width - 8, thumbTop + 1);
        var end = new Point(start.X, start.Y + 30);

        viewer.RaiseEvent(CreateMouseDown(start, timestamp: 3));
        viewer.RaiseEvent(CreateMouseMove(end, MouseButtonState.Pressed, timestamp: 4));

        var scrollRange = trackHeight - thumbHeight;
        // Thumb dragging commits its precise proportional offset immediately.
        // Device-pixel quantization applies to animated smooth-scroll frames.
        var expected = 100 + ((end.Y - start.Y) / scrollRange) * viewer.ScrollableHeight;

        Assert.False(GetPrivateField<bool>(viewer, "_isSmoothScrolling"));
        Assert.Equal(expected, viewer.VerticalOffset, precision: 3);
    }

    [Fact]
    public void ScrollViewer_ThumbTrackDrag_ShouldCoalesceContentApplyToOnePerFrame()
    {
        var viewer = CreateConfiguredViewer(
            initialVerticalOffset: 0,
            extentHeight: 2000,
            viewportHeight: 100,
            extentWidth: 100,
            viewportWidth: 100,
            width: 200,
            height: 120);

        var verticalBar = GetPrivateField<ScrollBar>(viewer, "_verticalScrollBar");

        // Several ThumbTrack events in the same frame (what a fast drag on a high-poll mouse
        // produces). None of them may move the content synchronously — the expensive realize
        // is coalesced to one apply per frame, mirroring the wheel's smooth-scroll pacing.
        verticalBar.RaiseEvent(new ScrollEventArgs(ScrollBar.ScrollEvent, ScrollEventType.ThumbTrack, 300.0) { Source = verticalBar });
        verticalBar.RaiseEvent(new ScrollEventArgs(ScrollBar.ScrollEvent, ScrollEventType.ThumbTrack, 600.0) { Source = verticalBar });
        verticalBar.RaiseEvent(new ScrollEventArgs(ScrollBar.ScrollEvent, ScrollEventType.ThumbTrack, 900.0) { Source = verticalBar });

        Assert.Equal(0.0, viewer.VerticalOffset, precision: 3);
        Assert.True(GetPrivateField<bool>(viewer, "_hasPendingDragVerticalScroll"));
        Assert.Equal(900.0, GetPrivateField<double>(viewer, "_pendingDragVerticalOffset"), precision: 3);

        // The per-frame tick applies only the most recent thumb position, exactly once.
        bool applied = InvokePrivateMethodReturningBool(viewer, "FlushPendingDragScroll");

        Assert.True(applied);
        Assert.Equal(900.0, viewer.VerticalOffset, precision: 3);
        Assert.False(GetPrivateField<bool>(viewer, "_hasPendingDragVerticalScroll"));
    }

    [Fact]
    public void ScrollViewer_ThumbTrackEndScroll_ShouldApplyFinalPositionImmediately()
    {
        var viewer = CreateConfiguredViewer(
            initialVerticalOffset: 0,
            extentHeight: 2000,
            viewportHeight: 100,
            extentWidth: 100,
            viewportWidth: 100,
            width: 200,
            height: 120);

        var verticalBar = GetPrivateField<ScrollBar>(viewer, "_verticalScrollBar");

        // A drag in progress is coalesced (no synchronous content move)...
        verticalBar.RaiseEvent(new ScrollEventArgs(ScrollBar.ScrollEvent, ScrollEventType.ThumbTrack, 500.0) { Source = verticalBar });
        Assert.Equal(0.0, viewer.VerticalOffset, precision: 3);

        // ...but releasing the thumb must land the final position immediately, without waiting
        // for a frame tick, and must clear any pending coalesced value.
        verticalBar.RaiseEvent(new ScrollEventArgs(ScrollBar.ScrollEvent, ScrollEventType.EndScroll, 750.0) { Source = verticalBar });

        Assert.Equal(750.0, viewer.VerticalOffset, precision: 3);
        Assert.False(GetPrivateField<bool>(viewer, "_hasPendingDragVerticalScroll"));
    }

    [Fact]
    public void ScrollViewer_ThumbTrackEndScroll_WithStaleAppliedValue_CommitsPendingPointerPosition()
    {
        var viewer = CreateConfiguredViewer(
            initialVerticalOffset: 0,
            extentHeight: 2000,
            viewportHeight: 100,
            extentWidth: 100,
            viewportWidth: 100,
            width: 200,
            height: 120);

        var verticalBar = GetPrivateField<ScrollBar>(viewer, "_verticalScrollBar");
        verticalBar.RaiseEvent(new ScrollEventArgs(ScrollBar.ScrollEvent, ScrollEventType.ThumbTrack, 500.0) { Source = verticalBar });

        // A layout metrics refresh used to write the still-applied content offset back into the
        // ScrollBar immediately before release. The pending ThumbTrack value is the actual pointer
        // position and must win only for this stale EndScroll shape.
        verticalBar.RaiseEvent(new ScrollEventArgs(ScrollBar.ScrollEvent, ScrollEventType.EndScroll, 0.0) { Source = verticalBar });

        Assert.Equal(500.0, viewer.VerticalOffset, precision: 3);
        Assert.False(GetPrivateField<bool>(viewer, "_hasPendingDragVerticalScroll"));
    }

    [Fact]
    public void ScrollViewer_PageClick_ShouldApplyImmediately()
    {
        var viewer = CreateConfiguredViewer(
            initialVerticalOffset: 0,
            extentHeight: 2000,
            viewportHeight: 100,
            extentWidth: 100,
            viewportWidth: 100,
            width: 200,
            height: 120);

        var verticalBar = GetPrivateField<ScrollBar>(viewer, "_verticalScrollBar");

        // A page-down click (LargeIncrement) is a discrete interaction, not a drag — it must
        // apply immediately rather than being deferred to a frame tick.
        verticalBar.RaiseEvent(new ScrollEventArgs(ScrollBar.ScrollEvent, ScrollEventType.LargeIncrement, 100.0) { Source = verticalBar });

        Assert.Equal(100.0, viewer.VerticalOffset, precision: 3);
        Assert.False(GetPrivateField<bool>(viewer, "_hasPendingDragVerticalScroll"));
    }

    private static double SimulateSmoothTickProgress(double frameMs, double totalMs,
        double target = 600, double initialOffset = 0)
    {
        var viewer = CreateConfiguredViewer(initialVerticalOffset: initialOffset);
        viewer.ScrollInertiaDurationMs = 300;

        SetPrivateField(viewer, "_smoothTargetY", target);
        SetPrivateField(viewer, "_smoothTargetX", 0.0);
        SetPrivateField(viewer, "_isSmoothScrolling", true);

        var tickMethod = typeof(ScrollViewer).GetMethod("AdvanceSmoothScrollByMilliseconds", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(tickMethod);

        int steps = (int)Math.Ceiling(totalMs / frameMs);
        for (int i = 0; i < steps; i++)
        {
            if (!GetPrivateField<bool>(viewer, "_isSmoothScrolling"))
                break;

            double elapsedMs = Math.Min(frameMs, totalMs - i * frameMs);
            tickMethod!.Invoke(viewer, new object?[] { elapsedMs });
        }

        return viewer.VerticalOffset;
    }

    private static ScrollViewer CreateConfiguredViewer(
        double initialVerticalOffset = 0,
        double extentHeight = 2000,
        double viewportHeight = 100,
        double extentWidth = 200,
        double viewportWidth = 100,
        double width = 240,
        double height = 140)
    {
        var viewer = new ScrollViewer { IsOverlayScrollBarEnabled = false };
        viewer.UpdateDefaultStyle(); viewer.ApplyTemplate();
        GetPrivateField<ScrollBar>(viewer, "_verticalScrollBar").UseMacOSScrollBarBehavior = false;
        GetPrivateField<ScrollBar>(viewer, "_horizontalScrollBar").UseMacOSScrollBarBehavior = false;
        viewer.Arrange(new Rect(0, 0, width, height));

        SetPrivateField(viewer, "_extentHeight", extentHeight);
        SetPrivateField(viewer, "_viewportHeight", viewportHeight);
        SetPrivateField(viewer, "_extentWidth", extentWidth);
        SetPrivateField(viewer, "_viewportWidth", viewportWidth);
        SetPrivateField(viewer, "_verticalOffset", initialVerticalOffset);
        SetPrivateField(viewer, "_horizontalOffset", 0.0);
        SetPrivateField(viewer, "_requestedVerticalOffset", initialVerticalOffset);
        SetPrivateField(viewer, "_requestedHorizontalOffset", 0.0);
        SetPrivateField(viewer, "_smoothTargetX", 0.0);
        SetPrivateField(viewer, "_smoothTargetY", initialVerticalOffset);

        return viewer;
    }

    private static MouseButtonEventArgs CreateMouseDown(Point position, int timestamp)
    {
        return new MouseButtonEventArgs(
            UIElement.MouseDownEvent,
            position,
            MouseButton.Left,
            MouseButtonState.Pressed,
            clickCount: 1,
            leftButton: MouseButtonState.Pressed,
            middleButton: MouseButtonState.Released,
            rightButton: MouseButtonState.Released,
            xButton1: MouseButtonState.Released,
            xButton2: MouseButtonState.Released,
            modifiers: ModifierKeys.None,
            timestamp: timestamp);
    }

    private static MouseEventArgs CreateMouseMove(Point position, MouseButtonState leftButton, int timestamp)
    {
        return new MouseEventArgs(
            UIElement.MouseMoveEvent,
            position,
            leftButton,
            middleButton: MouseButtonState.Released,
            rightButton: MouseButtonState.Released,
            xButton1: MouseButtonState.Released,
            xButton2: MouseButtonState.Released,
            modifiers: ModifierKeys.None,
            timestamp);
    }

    private static MouseWheelEventArgs CreateMouseWheel(Point position, int delta, ModifierKeys modifiers, int timestamp)
    {
        return new MouseWheelEventArgs(
            UIElement.MouseWheelEvent,
            position,
            delta,
            leftButton: MouseButtonState.Released,
            middleButton: MouseButtonState.Released,
            rightButton: MouseButtonState.Released,
            xButton1: MouseButtonState.Released,
            xButton2: MouseButtonState.Released,
            modifiers: modifiers,
            timestamp: timestamp);
    }

    private static void SetPrivateField(ScrollViewer viewer, string fieldName, object value)
    {
        var field = typeof(ScrollViewer).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(viewer, value);
    }

    private static T GetPrivateField<T>(ScrollViewer viewer, string fieldName)
    {
        var field = typeof(ScrollViewer).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var value = field!.GetValue(viewer);
        Assert.NotNull(value);
        return (T)value!;
    }

    private static void InvokePrivateMethod(
        ScrollViewer viewer,
        string methodName,
        params object?[]? arguments)
    {
        var method = typeof(ScrollViewer).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(viewer, arguments);
    }

    private static bool InvokePrivateMethodReturningBool(ScrollViewer viewer, string methodName)
    {
        var method = typeof(ScrollViewer).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var result = method!.Invoke(viewer, null);
        Assert.NotNull(result);
        return (bool)result!;
    }
}
