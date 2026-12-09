using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

[Collection("macOS Window globals")]
public sealed class MacOSWindowWheelButtonTests
{
    [Theory]
    [InlineData(0x80000000u, 0u, true)]
    [InlineData(0x80000001u, 1u, true)]
    [InlineData(0x80000002u, 2u, true)]
    [InlineData(0x80000004u, 4u, true)]
    [InlineData(0x80000008u, 8u, true)]
    [InlineData(0x80000010u, 16u, true)]
    [InlineData(0xffffffffu, 31u, true)]
    [InlineData(0u, 0u, false)]
    public void NativeWheelDecoderRetainsSnapshotWithoutChangingEventLayout(uint snapshot, uint mask, bool available)
    {
        var nativeType = typeof(NativePlatformWindow).GetNestedType("NativePlatformEvent", BindingFlags.NonPublic)!;
        Assert.Equal(72, Marshal.SizeOf(nativeType));
        Assert.Equal(16, Marshal.OffsetOf(nativeType, "Data0").ToInt32());
        Assert.Equal(48, Marshal.OffsetOf(nativeType, "Data8").ToInt32());
        // Feed the real callback the complete public ABI, including its unused
        // union tail. No AppKit window or constructor is needed to decode it.
        var window = (NativePlatformWindow)RuntimeHelpers.GetUninitializedObject(typeof(NativePlatformWindow));
        PlatformEvent? received = null;
        typeof(NativePlatformWindow).GetField("_eventHandler", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, (Action<PlatformEvent>)(evt => received = evt));
        var handle = GCHandle.Alloc(window);
        nint packet = Marshal.AllocHGlobal(72);
        try
        {
            Marshal.Copy(new byte[72], 0, packet, 72);
            Marshal.WriteInt32(packet, (int)PlatformEventType.MouseWheel);
            float[] values = [100, 120, .125f, -.25f];
            Marshal.Copy(values, 0, packet + 16, values.Length);
            Marshal.WriteInt32(packet, 32, 5); // Shift + Alt
            Marshal.WriteInt32(packet, 36, 1);
            Marshal.WriteInt32(packet, 40, (int)MouseWheelPhase.Changed);
            Marshal.WriteInt32(packet, 44, (int)MouseWheelPhase.Began);
            Marshal.WriteInt32(packet, 48, unchecked((int)snapshot));
            typeof(NativePlatformWindow).GetMethod("OnNativeEventStatic", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [packet, GCHandle.ToIntPtr(handle)]);
            var actual = Assert.IsType<PlatformEvent>(received);
            Assert.Equal(mask, actual.MouseButtons);
            Assert.Equal(available, actual.HasMouseButtonStates);
            Assert.Equal(100, actual.MouseX);
            Assert.Equal(120, actual.MouseY);
            Assert.Equal(.125f, actual.WheelDeltaX);
            Assert.Equal(-.25f, actual.WheelDeltaY);
            Assert.Equal(5, actual.Modifiers);
            Assert.True(actual.WheelHasPreciseScrollingDeltas);
            Assert.Equal(MouseWheelPhase.Changed, actual.WheelPhase);
            Assert.Equal(MouseWheelPhase.Began, actual.WheelMomentumPhase);
        }
        finally { Marshal.FreeHGlobal(packet); handle.Free(); }
    }

    [Theory]
    [InlineData(1u, false)]
    [InlineData(2u, false)]
    [InlineData(4u, false)]
    [InlineData(8u, false)]
    [InlineData(16u, false)]
    [InlineData(31u, false)]
    [InlineData(31u, true)]
    public void NativeWheelRetainsAllButtonsInPreviewBubblePointerAndGlobalState(uint mask, bool capture)
    {
        using var fixture = new WheelFixture();
        if (capture) Assert.True(fixture.Target.CaptureMouse());
        var seen = new List<string>();
        fixture.Window.PreviewMouseWheel += (_, e) => { AssertMask(mask, e); seen.Add("preview"); };
        fixture.Target.MouseWheel += (_, e) =>
        {
            AssertMask(mask, e);
            Assert.Equal(15, e.HorizontalDelta);
            Assert.Equal(-30, e.VerticalDelta);
            Assert.True(e.HasPreciseScrollingDeltas);
            Assert.Equal(MouseWheelPhase.Changed, e.Phase);
            Assert.Equal(MouseWheelPhase.None, e.MomentumPhase);
            seen.Add("bubble");
        };
        fixture.Target.AddHandler(PointerEvents.PointerWheelChangedEvent, new PointerWheelChangedEventHandler((_, e) =>
        {
            var p = e.Pointer.Properties;
            Assert.Equal((mask & 1) != 0, p.IsLeftButtonPressed);
            Assert.Equal((mask & 2) != 0, p.IsRightButtonPressed);
            Assert.Equal((mask & 4) != 0, p.IsMiddleButtonPressed);
            Assert.Equal((mask & 8) != 0, p.IsXButton1Pressed);
            Assert.Equal((mask & 16) != 0, p.IsXButton2Pressed);
            seen.Add("pointer");
        }));
        fixture.Send(mask, true, capture ? 400 : 50);
        Assert.Equal(["preview", "bubble", "pointer"], seen);
        AssertGlobalMask(mask);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContinuingPreciseWheelDoesNotArrangeTheHostedThumbBetweenSamples(bool useLayoutRounding)
    {
        ScrollBarTemplateTestHelper.Register();
        var page = new StackPanel();
        var firstRow = new Border { Height = 64, Background = Brushes.White };
        var secondRow = new Border { Height = 2336, Background = Brushes.LightGray };
        page.Children.Add(firstRow);
        page.Children.Add(secondRow);
        var viewer = new ScrollViewer
        {
            Content = page,
            CanContentScroll = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsOverlayScrollBarEnabled = true,
            IsScrollBarAutoHideEnabled = false,
            IsScrollInertiaEnabled = false,
            UseLayoutRounding = useLayoutRounding,
        };
        using var fixture = new WheelFixture(viewer);
        var window = fixture.Window;
        var handle = typeof(Window).GetProperty(nameof(Window.Handle))!;
        try
        {
            window.UpdateLayout();
            var layout = ((ILayoutManagerHost)window).LayoutManager;
            var bar = Assert.IsType<ScrollBar>(viewer.FindName("PART_VerticalScrollBar"));
            var track = Assert.IsType<Track>(bar.Track);
            var thumb = Assert.IsType<Thumb>(track.Thumb);
            double initialY = thumb.VisualBounds.Y;

            typeof(Window).GetField("_isFirstLayout", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, false);
            handle.SetValue(window, (nint)11);
            var input = new WindowInputDispatcher(window);
            void Send(MouseWheelPhase phase) => input.HandleMouseWheel(new Point(50, 50),
                0, -9, true, MouseButtonStates.AllReleased, ModifierKeys.None, 1, phase);

            Send(MouseWheelPhase.Began);
            Assert.Same(firstRow, Mouse.DirectlyOver);
            long beforeSamples = layout.Generation;
            for (int i = 0; i < 7; i++)
                Send(MouseWheelPhase.Changed);

            Assert.Equal(beforeSamples, layout.Generation);
            Assert.Same(useLayoutRounding ? firstRow : secondRow, Mouse.DirectlyOver);
            Assert.Equal(28.8, viewer.VerticalOffset, precision: 3);
            Assert.Equal(viewer.VerticalOffset, bar.Value);
            Assert.True(layout.HasPendingLayout);
            Assert.Equal(useLayoutRounding, layout.HasPendingLayoutOutsideCurrentSlots);
            Assert.False(layout.HasPendingLayoutOutsideScrolling);
            Assert.True(bar.IsArrangeValid);
            Assert.Equal(initialY, thumb.VisualBounds.Y);

            window.UpdateLayout();
            Assert.True(thumb.VisualBounds.Y > initialY);

            Send(MouseWheelPhase.Changed);
            track.InvalidateArrange();
            Assert.True(layout.HasPendingLayoutOutsideCurrentSlots);
            long beforeFullArrange = layout.Generation;
            Send(MouseWheelPhase.Changed);
            Assert.True(layout.Generation > beforeFullArrange);

            long beforeNewGesture = layout.Generation;
            Send(MouseWheelPhase.Began);
            Assert.True(layout.Generation > beforeNewGesture);
        }
        finally
        {
            handle.SetValue(window, nint.Zero);
            ScrollBarTemplateTestHelper.Reset();
        }
    }

    [Fact]
    public void PreciseWheelMovesRealizedListRowsBeforeTheNextLayoutPass()
    {
        ScrollBarTemplateTestHelper.Register();
        var rows = Enumerable.Range(0, 1000).Select(i => new ListBoxItem
        {
            Height = 80,
            Content = i.ToString(),
        }).ToArray();
        var list = new ListBox { ItemsSource = rows };
        VirtualizingPanel.SetCacheLength(list, new VirtualizationCacheLength(0));
        using var fixture = new WheelFixture(list);
        var window = fixture.Window;
        var handle = typeof(Window).GetProperty(nameof(Window.Handle))!;
        try
        {
            var panel = Assert.IsType<VirtualizingStackPanel>(list.ItemsHostInternal);
            var viewer = Assert.IsType<ScrollViewer>(panel.ScrollOwner);
            viewer.IsOverlayScrollBarEnabled = true;
            viewer.IsScrollBarAutoHideEnabled = false;
            viewer.IsScrollInertiaEnabled = false;
            window.UpdateLayout();

            typeof(Window).GetField("_isFirstLayout", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, false);
            handle.SetValue(window, (nint)11);
            var input = new WindowInputDispatcher(window);
            var layout = ((ILayoutManagerHost)window).LayoutManager;
            var pointer = rows[1].TranslatePoint(new Point(50, -10), window);
            double secondRowTop = rows[1].VisualBounds.Top;
            long generation = layout.Generation;

            void Send(MouseWheelPhase phase) => input.HandleMouseWheel(pointer, 0, -9, true,
                MouseButtonStates.AllReleased, ModifierKeys.None, 1, phase);

            Send(MouseWheelPhase.Began);
            Assert.Same(rows[0], RowAt(Mouse.DirectlyOver as Visual));
            for (int i = 0; i < 7; i++)
                Send(MouseWheelPhase.Changed);

            Assert.Same(rows[1], RowAt(Mouse.DirectlyOver as Visual));
            Assert.Equal(28.8, viewer.VerticalOffset, precision: 3);
            Assert.Equal(secondRowTop - viewer.VerticalOffset, rows[1].VisualBounds.Top, precision: 6);
            Assert.Equal(generation, layout.Generation);
            Assert.True(panel.IsArrangeValid);
            Assert.True(viewer.IsArrangeValid);
            Assert.Same(rows[1], RowAt(((IInputDispatcherHost)window).HitTestElement(pointer, "mouse-down")));

            // Several input packets may arrive between two display frames, including
            // enough movement to require a fresh row outside the realized window.
            long beforeRealization = layout.Generation;
            for (int i = 0; i < 25; i++)
                Send(MouseWheelPhase.Changed);

            Assert.Equal(118.8, viewer.VerticalOffset, precision: 3);
            Assert.Equal(beforeRealization, layout.Generation);
            Assert.False(panel.IsMeasureValid);

            viewer.ScrollToVerticalOffset(90);
            Assert.False(panel.IsMeasureValid);
            _ = ((IInputDispatcherHost)window).HitTestElement(pointer, "mouse-down");
            Assert.True(layout.Generation > beforeRealization);
            Assert.Same(rows[3], list.ItemContainerGenerator.ContainerFromIndex(3));
            Assert.True(rows[3].VisualBounds.Top < panel.ViewportHeight);

            // An independent measure invalidation still takes effect before the next hit.
            long beforeExplicitInvalidation = layout.Generation;
            list.InvalidateMeasure();
            Send(MouseWheelPhase.Changed);
            Assert.True(layout.Generation > beforeExplicitInvalidation);
        }
        finally
        {
            handle.SetValue(window, nint.Zero);
            ScrollBarTemplateTestHelper.Reset();
        }

        static ListBoxItem? RowAt(Visual? hit)
        {
            for (; hit != null; hit = hit.VisualParent)
                if (hit is ListBoxItem row) return row;
            return null;
        }
    }

    [Fact]
    public void ContinuingPreciseWheelBatchesLayoutRoundedListRows()
    {
        ScrollBarTemplateTestHelper.Register();
        var rows = Enumerable.Range(0, 100).Select(i => new ListBoxItem
        {
            Height = 80,
            Content = i.ToString(),
        }).ToArray();
        var list = new ListBox { ItemsSource = rows };
        VirtualizingPanel.SetCacheLength(list, new VirtualizationCacheLength(0));
        using var fixture = new WheelFixture(list);
        var window = fixture.Window;
        var handle = typeof(Window).GetProperty(nameof(Window.Handle))!;
        try
        {
            var panel = Assert.IsType<VirtualizingStackPanel>(list.ItemsHostInternal);
            panel.UseLayoutRounding = true;
            var viewer = Assert.IsType<ScrollViewer>(panel.ScrollOwner);
            viewer.IsOverlayScrollBarEnabled = true;
            viewer.IsScrollBarAutoHideEnabled = false;
            viewer.IsScrollInertiaEnabled = false;
            window.UpdateLayout();

            typeof(Window).GetField("_isFirstLayout", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, false);
            handle.SetValue(window, (nint)11);
            var input = new WindowInputDispatcher(window);
            var layout = ((ILayoutManagerHost)window).LayoutManager;
            var point = rows[1].TranslatePoint(new Point(50, -10), window);
            double initialRowTop = rows[1].VisualBounds.Top;

            void Send(MouseWheelPhase phase) => input.HandleMouseWheel(point, 0, -9, true,
                MouseButtonStates.AllReleased, ModifierKeys.None, 1, phase);

            Send(MouseWheelPhase.Began);
            long beforeSamples = layout.Generation;
            for (int i = 0; i < 7; i++)
                Send(MouseWheelPhase.Changed);

            Assert.Equal(beforeSamples, layout.Generation);
            Assert.True(panel.IsMeasureValid);
            Assert.False(panel.IsArrangeValid);
            Assert.Equal(28.8, viewer.VerticalOffset, precision: 3);
            Assert.Equal(initialRowTop, rows[1].VisualBounds.Top);

            _ = ((IInputDispatcherHost)window).HitTestElement(point, "mouse-down");
            Assert.True(layout.Generation > beforeSamples);
            Assert.InRange(initialRowTop - rows[1].VisualBounds.Top, 28, 30);
        }
        finally
        {
            handle.SetValue(window, nint.Zero);
            ScrollBarTemplateTestHelper.Reset();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HostedTrackRangeChangesStayInTheCurrentSlot(bool changeViewport)
    {
        ScrollBarTemplateTestHelper.Register();
        var viewer = new ScrollViewer
        {
            Content = new Border { Height = 1200, Background = Brushes.White },
            CanContentScroll = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsScrollBarAutoHideEnabled = false,
        };
        using var fixture = new WheelFixture(viewer);
        try
        {
            var window = fixture.Window;
            window.UpdateLayout();
            var layout = ((ILayoutManagerHost)window).LayoutManager;
            var bar = Assert.IsType<ScrollBar>(viewer.FindName("PART_VerticalScrollBar"));
            var track = Assert.IsType<Track>(bar.Track);
            var thumb = Assert.IsType<Thumb>(track.Thumb);
            double initialThumbHeight = thumb.RenderSize.Height;

            if (changeViewport)
                bar.ViewportSize *= 2;
            else
                bar.Maximum *= 2;

            Assert.True(layout.HasPendingLayout);
            Assert.False(layout.HasPendingLayoutOutsideCurrentSlots);
            Assert.True(bar.IsArrangeValid);
            Assert.Equal(initialThumbHeight, thumb.RenderSize.Height);

            window.UpdateLayout();
            Assert.True(track.IsArrangeValid);
            if (changeViewport)
                Assert.True(thumb.RenderSize.Height > initialThumbHeight);
            else
                Assert.True(thumb.RenderSize.Height < initialThumbHeight);
        }
        finally
        {
            ScrollBarTemplateTestHelper.Reset();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContinuingPreciseWheelBatchesWrapPanelLayout(bool useAncestorScrollViewer)
    {
        ScrollBarTemplateTestHelper.Register();
        var itemsPanel = new ItemsPanelTemplate();
        itemsPanel.SetVisualTree(() => new VirtualizingWrapPanel
        {
            ItemWidth = 160,
            ItemHeight = 64,
            UseAncestorScrollViewer = useAncestorScrollViewer,
        });
        var list = new ListBox
        {
            ItemsPanel = itemsPanel,
            ItemsSource = Enumerable.Range(0, 100).Select(i => new ListBoxItem
            {
                Background = Brushes.White,
                Content = i.ToString(),
            }).ToArray(),
        };
        VirtualizingPanel.SetCacheLength(list, new VirtualizationCacheLength(0));
        var viewer = new ScrollViewer
        {
            CanContentScroll = !useAncestorScrollViewer,
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsOverlayScrollBarEnabled = true,
            IsScrollBarAutoHideEnabled = false,
            IsScrollInertiaEnabled = false,
        };
        var template = new ControlTemplate(typeof(ListBox));
        template.SetVisualTree(() =>
        {
            var presenter = new ItemsPresenter();
            if (useAncestorScrollViewer)
                return presenter;
            viewer.Content = presenter;
            return viewer;
        });
        list.Template = template;
        if (useAncestorScrollViewer)
            viewer.Content = list;

        using var fixture = new WheelFixture(useAncestorScrollViewer ? viewer : list);
        var window = fixture.Window;
        var handle = typeof(Window).GetProperty(nameof(Window.Handle))!;
        try
        {
            window.UpdateLayout();
            var panel = Assert.IsType<VirtualizingWrapPanel>(list.ItemsHostInternal);
            if (!useAncestorScrollViewer)
                Assert.Same(viewer, panel.ScrollOwner);
            var layout = ((ILayoutManagerHost)window).LayoutManager;
            typeof(Window).GetField("_isFirstLayout", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, false);
            handle.SetValue(window, (nint)11);
            var input = new WindowInputDispatcher(window);
            void Send(MouseWheelPhase phase) => input.HandleMouseWheel(new Point(50, 50), 0, -30, true,
                MouseButtonStates.AllReleased, ModifierKeys.None, 1, phase);

            Send(MouseWheelPhase.Began);
            long beforeSamples = layout.Generation;
            for (int i = 0; i < 15; i++)
                Send(MouseWheelPhase.Changed);

            Assert.Equal(192, viewer.VerticalOffset, precision: 3);
            Assert.Equal(beforeSamples, layout.Generation);
            Assert.True(layout.HasPendingLayout);
            Assert.False(layout.HasPendingLayoutOutsideScrolling);

            window.UpdateLayout();
            Assert.True(layout.Generation > beforeSamples);
            Assert.True(panel.IsArrangeValid);
            Assert.NotNull(list.ItemContainerGenerator.ContainerFromIndex(3));

            list.InvalidateMeasure();
            long beforeIndependentMeasure = layout.Generation;
            Send(MouseWheelPhase.Changed);
            Assert.True(layout.Generation > beforeIndependentMeasure);
        }
        finally
        {
            handle.SetValue(window, nint.Zero);
            ScrollBarTemplateTestHelper.Reset();
        }
    }

    [Fact]
    public void AvailableReleasedSnapshotClearsStalePressWithoutSynthesizingMouseUp()
    {
        using var fixture = new WheelFixture();
        Mouse.UpdateState(new Point(50, 50), fixture.Target, new MouseButtonStates
        { Left = MouseButtonState.Pressed, Right = MouseButtonState.Pressed, XButton2 = MouseButtonState.Pressed });
        int ups = 0;
        fixture.Target.MouseUp += (_, _) => ups++;
        fixture.Target.MouseWheel += (_, e) => AssertMask(0, e);
        fixture.Send(0, true);
        AssertGlobalMask(0);
        Assert.Equal(0, ups);
    }

    [Fact]
    public void LegacyWheelWithoutSnapshotPreservesLastKnownButtons()
    {
        using var fixture = new WheelFixture();
        Mouse.UpdateState(new Point(50, 50), fixture.Target, new MouseButtonStates
        { Middle = MouseButtonState.Pressed, XButton1 = MouseButtonState.Pressed });
        fixture.Target.MouseWheel += (_, e) => AssertMask(12, e);
        fixture.Send(31, false); // Ignore bits when the availability marker is absent.
        AssertGlobalMask(12);
    }

    private static void AssertMask(uint mask, MouseEventArgs e)
    {
        Assert.Equal(State(mask, 1), e.LeftButton);
        Assert.Equal(State(mask, 2), e.RightButton);
        Assert.Equal(State(mask, 4), e.MiddleButton);
        Assert.Equal(State(mask, 8), e.XButton1);
        Assert.Equal(State(mask, 16), e.XButton2);
        AssertGlobalMask(mask);
    }

    private static MouseButtonState State(uint mask, uint bit) =>
        (mask & bit) != 0 ? MouseButtonState.Pressed : MouseButtonState.Released;

    private static void AssertGlobalMask(uint mask)
    {
        Assert.Equal(State(mask, 1), Mouse.LeftButton);
        Assert.Equal(State(mask, 2), Mouse.RightButton);
        Assert.Equal(State(mask, 4), Mouse.MiddleButton);
        Assert.Equal(State(mask, 8), Mouse.XButton1);
        Assert.Equal(State(mask, 16), Mouse.XButton2);
    }

    private sealed class WheelFixture : IDisposable
    {
        internal Border Target { get; } = new() { Background = Brushes.White };
        internal DisplayedTestWindow Window { get; }
        internal WheelFixture(UIElement? content = null)
        {
            Mouse.Capture(null);
            Mouse.UpdateState(default, null, MouseButtonStates.AllReleased);
            Window = new DisplayedTestWindow
            { Width = 240, Height = 180, TitleBarStyle = WindowTitleBarStyle.Native, Content = content ?? Target };
            Window.Measure(new Size(240, 180));
            Window.Arrange(new Rect(0, 0, 240, 180));
        }
        internal void Send(uint mask, bool available, float x = 50) => typeof(Window)
            .GetMethod("OnPlatformEvent", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Window, [new PlatformEvent
            {
                Type = PlatformEventType.MouseWheel, MouseX = x, MouseY = 50,
                MouseButtons = mask, HasMouseButtonStates = available,
                WheelDeltaX = .125f, WheelDeltaY = -.25f, WheelHasPreciseScrollingDeltas = true,
                WheelPhase = MouseWheelPhase.Changed,
            }]);
        public void Dispose()
        {
            Mouse.Capture(null);
            Mouse.UpdateState(default, null, MouseButtonStates.AllReleased);
            Window.Close();
        }
    }
}
