using System.Reflection;
using Jalium.UI.Controls;
using Jalium.UI.Media.Rendering;

namespace Jalium.UI.Tests;

[Collection("Application")]
public class ProgressBarIndeterminateTests
{
    [Fact]
    public void IndeterminateAnimation_WhenNoWindowHost_DoesNotStartTimer()
    {
        var progressBar = new ProgressBar
        {
            IsIndeterminate = true
        };

        Assert.False(IsAnimationSubscribed(progressBar));
    }

    [Fact]
    public void IndeterminateAnimation_WhenAttachedToWindowHost_StartsTimer()
    {
        var progressBar = new ProgressBar
        {
            Width = 80,
            Height = 8,
            IsIndeterminate = true
        };

        var window = new Window
        {
            TitleBarStyle = WindowTitleBarStyle.Native,
            Width = 160,
            Height = 100,
            Content = progressBar
        };

        try
        {
            // A real frame can already be queued when Loaded runs. A hidden
            // or zero-sized bar must stop on that frame, so lay it out first.
            if (OperatingSystem.IsMacOS())
                typeof(Window).GetMethod("SetMacOSVisibilityForDisplay", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(window, [Visibility.Visible]);
            window.Measure(new Size(160, 100));
            window.Arrange(new Rect(0, 0, 160, 100));
            Assert.True(progressBar.ActualWidth > 0 && progressBar.ActualHeight > 0);
            Dispatcher.GetForCurrentThread().ProcessQueue();
            Assert.True(IsAnimationSubscribed(progressBar));
        }
        finally
        {
            progressBar.IsIndeterminate = false;
            window.Content = null;
            window.Close();
        }
    }

    [Fact]
    public void IndeterminateAnimation_AlreadyLoadedSubtree_OnlyTicksInsideClipAndWindow()
    {
        var bar = new ProgressBar { IsIndeterminate = true, Width = 80, Height = 8 };
        var viewport = new Canvas { Width = 100, Height = 40, ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        viewport.Children.Add(bar);
        bar.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, bar));
        Assert.False(IsAnimationSubscribed(bar));

        var host = new Host { Child = viewport };
        var tick = typeof(ProgressBar).GetMethod("OnAnimationTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        void Frame(double top)
        {
            Canvas.SetTop(bar, top);
            host.Measure(new Size(140, 100));
            host.Arrange(new Rect(0, 0, 140, 100));
            if (IsAnimationSubscribed(bar))
                tick.Invoke(bar, [null, EventArgs.Empty]);
            var recorder = new DrawingRecorder();
            recorder.BindWholeFrame();
            try { host.Render(recorder); }
            finally { recorder.Commit().Release(); }
        }

        try
        {
            for (int i = 0; i < 3; ++i)
            {
                Frame(36); // partially visible
                Assert.True(IsAnimationSubscribed(bar));
                Frame(50); // still in the window, clipped by the viewport
                Assert.False(IsAnimationSubscribed(bar));
            }

            viewport.ClipToBounds = false;
            Frame(50);
            Assert.True(IsAnimationSubscribed(bar));
            Frame(110);
            Assert.False(IsAnimationSubscribed(bar));
            Frame(5);
            Assert.True(IsAnimationSubscribed(bar));
            viewport.Visibility = Visibility.Hidden;
            Frame(5);
            Assert.False(IsAnimationSubscribed(bar));
            viewport.Visibility = Visibility.Visible;
            Frame(5);
            Assert.True(IsAnimationSubscribed(bar));
            host.Child = null;
            tick.Invoke(bar, [null, EventArgs.Empty]);
            Assert.False(IsAnimationSubscribed(bar));
        }
        finally
        {
            bar.IsIndeterminate = false;
        }
    }

    private sealed class Host : Decorator, IWindowHost
    {
        public void InvalidateWindow() { }
        public void AddDirtyElement(UIElement element) { }
        public void RequestFullInvalidation() { }
        public void SetNativeCapture() { }
        public void ReleaseNativeCapture() { }
    }

    private static bool IsAnimationSubscribed(ProgressBar progressBar)
    {
        var field = typeof(ProgressBar).GetField("_isAnimationSubscribed", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return (bool)(field.GetValue(progressBar) ?? false);
    }
}
