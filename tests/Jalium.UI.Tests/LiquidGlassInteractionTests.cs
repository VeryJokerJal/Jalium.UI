using System.Reflection;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;

namespace Jalium.UI.Tests;

public class LiquidGlassInteractionTests
{
    [Fact]
    public void LiquidGlassBorder_UnloadReleasesHandlersAndStopsPressedSpring_ReloadTracksAgain()
    {
        UIElement.ForceReleaseMouseCapture();
        var glass = CreateInteractiveLiquidGlassHost(out var child);
        try
        {
            for (int i = 0; i < 3; ++i)
            {
                glass.SetLoadedState(true);
                Assert.True(GetPrivateField<bool>(glass, "_lgEventsWired"));
                child.RaiseEvent(CreateMouseDown(new Point(12, 10)));
                Assert.True(GetPrivateField<bool>(glass, "_lgSpringSubscribed"));
                glass.SetLoadedState(false);
                Assert.False(GetPrivateField<bool>(glass, "_lgEventsWired"));
                Assert.False(GetPrivateField<bool>(glass, "_lgSpringSubscribed"));
                Assert.False(GetPrivateField<bool>(glass, "_lgPressed"));
                Assert.False(glass.IsMouseCaptured);
            }

            glass.LiquidGlass = false;
            glass.SetLoadedState(true);
            Assert.False(GetPrivateField<bool>(glass, "_lgEventsWired"));
            glass.LiquidGlass = true;
            Assert.True(GetPrivateField<bool>(glass, "_lgEventsWired"));
            glass.LiquidGlass = false;
            Assert.False(GetPrivateField<bool>(glass, "_lgEventsWired"));
        }
        finally
        {
            glass.LiquidGlass = false;
            glass.LiquidGlassInteractive = false;
            glass.SetLoadedState(false);
            UIElement.ForceReleaseMouseCapture();
        }
    }

    [Fact]
    public void LiquidGlassBorder_ShouldStartPress_WhenChildHandlesMouseDown()
    {
        UIElement.ForceReleaseMouseCapture();

        try
        {
            var glass = CreateInteractiveLiquidGlassHost(out var child);
            child.AddHandler(UIElement.MouseDownEvent, new RoutedEventHandler((_, e) => e.Handled = true));

            WireLiquidGlassTracking(glass);

            child.RaiseEvent(CreateMouseDown(new Point(12, 10)));

            Assert.True(glass.IsMouseCaptured);
            Assert.True(GetPrivateField<bool>(glass, "_lgPressed"));
        }
        finally
        {
            UIElement.ForceReleaseMouseCapture();
        }
    }

    [Fact]
    public void LiquidGlassBorder_ShouldTrackDrag_WhenChildHandlesMouseMove()
    {
        UIElement.ForceReleaseMouseCapture();

        try
        {
            var glass = CreateInteractiveLiquidGlassHost(out var child);
            child.AddHandler(UIElement.MouseDownEvent, new RoutedEventHandler((_, e) => e.Handled = true));
            child.AddHandler(UIElement.MouseMoveEvent, new RoutedEventHandler((_, e) => e.Handled = true));

            WireLiquidGlassTracking(glass);

            child.RaiseEvent(CreateMouseDown(new Point(10, 10)));
            child.RaiseEvent(CreateMouseMove(new Point(34, 18), MouseButtonState.Pressed));

            var light = GetPrivateField<Point>(glass, "_lgLightLocal");
            Assert.Equal(34, light.X);
            Assert.Equal(18, light.Y);
        }
        finally
        {
            UIElement.ForceReleaseMouseCapture();
        }
    }

    [Fact]
    public void LiquidGlassBorder_DraggedDirtyBounds_ShouldCoverDeformedNativeQuad()
    {
        UIElement.ForceReleaseMouseCapture();

        try
        {
            var glass = CreateInteractiveLiquidGlassHost(out var child, width: 252, height: 46);
            child.AddHandler(UIElement.MouseDownEvent, new RoutedEventHandler((_, e) => e.Handled = true));

            WireLiquidGlassTracking(glass);

            var pressPoint = new Point(126, 23);
            child.RaiseEvent(CreateMouseDown(pressPoint));
            InvokeWindowMouseMove(glass, new Point(126, 123), MouseButtonState.Pressed);

            double width = glass.RenderSize.Width;
            double height = glass.RenderSize.Height;
            var deformedGlassRect = glass.ComputeLiquidGlassRect(new Rect(glass.RenderSize));
            Assert.True(deformedGlassRect.Bottom > height);
            var expectedInkBounds = glass.MapLocalRectToScreen(new Rect(
                deformedGlassRect.X - 32,
                deformedGlassRect.Y - 32,
                deformedGlassRect.Width + 64,
                deformedGlassRect.Height + 64));

            var dirtyBounds = glass.GetDirtyRenderBounds();
            Assert.True(dirtyBounds.Left <= expectedInkBounds.Left);
            Assert.True(dirtyBounds.Top <= expectedInkBounds.Top);
            Assert.True(dirtyBounds.Right >= expectedInkBounds.Right);
            Assert.True(dirtyBounds.Bottom >= expectedInkBounds.Bottom);
        }
        finally
        {
            UIElement.ForceReleaseMouseCapture();
        }
    }

    [Fact]
    public void LiquidGlassBorder_ShouldKeepTrackingHover_JustOutsideBounds()
    {
        var glass = CreateLiquidGlassHost();
        WireLiquidGlassTracking(glass);

        InvokeWindowMouseMove(glass, new Point(184, 18));

        var light = GetPrivateField<Point>(glass, "_lgLightLocal");
        Assert.True(GetPrivateField<bool>(glass, "_lgMouseOver"));
        Assert.Equal(184, light.X);
        Assert.Equal(18, light.Y);
    }

    [Fact]
    public void LiquidGlassBorder_ShouldStopTrackingHover_WhenFarOutsideInfluenceRange()
    {
        var glass = CreateLiquidGlassHost();
        WireLiquidGlassTracking(glass);

        InvokeWindowMouseMove(glass, new Point(80, 18));
        InvokeWindowMouseMove(glass, new Point(320, 18));

        Assert.False(GetPrivateField<bool>(glass, "_lgMouseOver"));
    }

    private static Border CreateInteractiveLiquidGlassHost(
        out Border child,
        double width = 160,
        double height = 56)
    {
        child = new Border
        {
            Width = width,
            Height = height
        };

        var glass = new Border
        {
            Width = width,
            Height = height,
            LiquidGlass = true,
            LiquidGlassInteractive = true,
            Child = child
        };

        var window = new Window
        {
            TitleBarStyle = WindowTitleBarStyle.Native,
            Width = width,
            Height = height,
            Content = glass
        };

        MakeVisibleForLayout(window);
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        return glass;
    }

    private static Border CreateLiquidGlassHost()
    {
        var glass = new Border
        {
            Width = 160,
            Height = 56,
            LiquidGlass = true
        };

        var window = new Window
        {
            TitleBarStyle = WindowTitleBarStyle.Native,
            Width = 160,
            Height = 56,
            Content = glass
        };

        MakeVisibleForLayout(window);
        window.Measure(new Size(160, 56));
        window.Arrange(new Rect(0, 0, 160, 56));
        return glass;
    }

    private static void MakeVisibleForLayout(Window window)
    {
        // The unshown macOS host starts collapsed. Exercise the same measured
        // geometry and input eligibility as on the other headless test hosts.
        if (OperatingSystem.IsMacOS())
            typeof(Window).GetMethod("SetMacOSVisibilityForDisplay", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [Visibility.Visible]);
    }

    private static void WireLiquidGlassTracking(Border glass)
    {
        var method = typeof(Border).GetMethod("TryWireLgWindowTracking", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        Assert.True((bool)method!.Invoke(glass, [])!);
    }

    private static void InvokeWindowMouseMove(Border glass, Point position, MouseButtonState leftButton = MouseButtonState.Released)
    {
        var method = typeof(Border).GetMethod("OnLgWindowMouseMove", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(glass, [glass, CreateMouseMove(position, leftButton)]);
    }

    private static MouseButtonEventArgs CreateMouseDown(Point position)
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
            timestamp: 1);
    }

    private static MouseEventArgs CreateMouseMove(Point position, MouseButtonState leftButton)
    {
        return new MouseEventArgs(
            UIElement.MouseMoveEvent,
            position,
            leftButton,
            MouseButtonState.Released,
            MouseButtonState.Released,
            MouseButtonState.Released,
            MouseButtonState.Released,
            ModifierKeys.None,
            timestamp: 2);
    }

    private static T GetPrivateField<T>(object instance, string fieldName)
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<T>(field!.GetValue(instance));
    }
}
