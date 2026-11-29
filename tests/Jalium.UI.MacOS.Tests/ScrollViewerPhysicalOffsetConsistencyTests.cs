using System.Reflection;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;

namespace Jalium.UI.Tests;

public sealed class ScrollViewerPhysicalOffsetConsistencyTests : IDisposable
{
    public ScrollViewerPhysicalOffsetConsistencyTests() => ScrollBarTemplateTestHelper.Register();
    public void Dispose() => ScrollBarTemplateTestHelper.Reset();
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnlargingPhysicalViewportSynchronizesRequestedAndCommittedOffset(bool horizontal)
    {
        var content = new Grid { MinWidth = 500, MinHeight = 400 };
        ScrollViewer.SetFillViewport(content, FillViewportMode.Both);
        var viewer = new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        Layout(viewer, content, 240, 160);
        if (horizontal) viewer.ScrollToHorizontalOffset(viewer.ScrollableWidth);
        else viewer.ScrollToVerticalOffset(viewer.ScrollableHeight);
        Assert.True(horizontal ? viewer.HorizontalOffset > 0 : viewer.VerticalOffset > 0);
        Layout(viewer, content, 800, 700);
        Assert.Equal(0, viewer.ScrollableWidth, 1);
        Assert.Equal(0, viewer.ScrollableHeight, 1);
        Assert.Equal(0, viewer.HorizontalOffset, 1);
        Assert.Equal(0, viewer.VerticalOffset, 1);
        Assert.Equal(viewer.GetValue(ScrollViewer.ContentHorizontalOffsetProperty), viewer.GetValue(ScrollViewer.HorizontalOffsetProperty));
        Assert.Equal(viewer.GetValue(ScrollViewer.ContentVerticalOffsetProperty), viewer.GetValue(ScrollViewer.VerticalOffsetProperty));
    }

    [Fact]
    public void PhysicalArrangePreservesDeferredThumbPreviewUntilRelease()
    {
        var content = new Grid { MinHeight = 1200 };
        ScrollViewer.SetFillViewport(content, FillViewportMode.Both);
        var viewer = new ScrollViewer
        {
            Content = content, IsDeferredScrollingEnabled = true,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        Layout(viewer, content, 300, 200);
        var field = typeof(ScrollViewer).GetField("_verticalScrollBar", BindingFlags.NonPublic | BindingFlags.Instance);
        var bar = Assert.IsType<ScrollBar>(field!.GetValue(viewer));
        bar.RaiseEvent(new ScrollEventArgs(ScrollBar.ScrollEvent, ScrollEventType.ThumbTrack, 300) { Source = bar });
        Assert.Equal(300, viewer.VerticalOffset, 1);
        Assert.Equal(0.0, viewer.GetValue(ScrollViewer.ContentVerticalOffsetProperty));
        Layout(viewer, content, 300, 220);
        Assert.Equal(300, viewer.VerticalOffset, 1);
        Assert.Equal(0.0, viewer.GetValue(ScrollViewer.ContentVerticalOffsetProperty));
        bar.RaiseEvent(new ScrollEventArgs(ScrollBar.ScrollEvent, ScrollEventType.EndScroll, 300) { Source = bar });
        Assert.Equal(300.0, viewer.GetValue(ScrollViewer.ContentVerticalOffsetProperty));
        Assert.Equal(300, viewer.VerticalOffset, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiveThumbOffsetCommitRequestsAnotherFrameAfterTheThumbWasPainted(bool horizontal)
    {
        var content = new Grid { MinWidth = 600, MinHeight = 800 };
        var viewer = new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsOverlayScrollBarEnabled = false,
            IsScrollBarAutoHideEnabled = false,
        };
        var host = new RecordingWindowHost { Child = viewer };
        Layout(viewer, content, 300, 200);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var barField = typeof(ScrollViewer).GetField(horizontal ? "_horizontalScrollBar" : "_verticalScrollBar", flags);
        var bar = Assert.IsType<ScrollBar>(barField!.GetValue(viewer));
        var track = Assert.IsType<Track>(bar.FindName("PART_Track"));
        var thumb = Assert.IsType<Thumb>(track.Thumb);

        thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
        try
        {
            thumb.RaiseEvent(new DragDeltaEventArgs(horizontal ? 30 : 0, horizontal ? 0 : 30)
                { RoutedEvent = Thumb.DragDeltaEvent });
            Assert.True(bar.Value > 0);
            Assert.Equal(0, horizontal ? viewer.HorizontalOffset : viewer.VerticalOffset);

            // The thumb's frame was already painted. No further mouse event
            // or layout invalidation will schedule the delayed content repaint.
            host.ResetRequests();
            typeof(ScrollViewer).GetMethod("OnDragScrollCoalesceTick", flags)!.Invoke(viewer, [null, EventArgs.Empty]);

            Assert.Equal(bar.Value, horizontal ? viewer.HorizontalOffset : viewer.VerticalOffset);
            Assert.True(content.IsArrangeValid);
            Assert.True(host.FrameRequested);
        }
        finally
        {
            thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, canceled: false)
                { RoutedEvent = Thumb.DragCompletedEvent });
        }
    }

    private static void Layout(ScrollViewer viewer, Grid content, double width, double height)
    {
        // Detached control trees have no Window LayoutManager for ancestor invalidation.
        for (var pass = 0; pass < 2; pass++)
        {
            content.InvalidateMeasure(); viewer.InvalidateMeasure();
            viewer.Measure(new Size(width, height));
            viewer.Arrange(new Rect(0, 0, width, height));
        }
    }

    private sealed class RecordingWindowHost : Decorator, IWindowHost
    {
        public bool FrameRequested { get; private set; }
        public void ResetRequests() => FrameRequested = false;
        public void InvalidateWindow() => FrameRequested = true;
        public void AddDirtyElement(UIElement element) { }
        public void RequestFullInvalidation() { }
        public void SetNativeCapture() { }
        public void ReleaseNativeCapture() { }
    }
}
