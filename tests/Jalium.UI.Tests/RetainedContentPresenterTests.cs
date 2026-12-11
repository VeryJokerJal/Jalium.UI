using Jalium.UI.Controls;
using Jalium.UI.Data;
using Jalium.UI.Markup;
using Jalium.UI.Media;
using Jalium.UI.Media.Rendering;

namespace Jalium.UI.Tests;

[Collection("Application")]
public class RetainedContentPresenterTests
{
    [Fact]
    public void XamlResolvesThePresenterAndItsRetentionProperty()
    {
        var presenter = Assert.IsType<RetainedContentPresenter>(XamlReader.Parse("""
            <RetainedContentPresenter xmlns="http://schemas.jalium.ui/2024">
              <TextBlock RetainedContentPresenter.KeepAlive="True" Text="Retained" />
            </RetainedContentPresenter>
            """));
        var text = Assert.IsType<TextBlock>(presenter.Content);
        Assert.True(RetainedContentPresenter.GetKeepAlive(text));
        Assert.Equal("Retained", text.Text);
    }

    [Fact]
    public void SelectingAnExistingViewPreservesItsParentAndLoadedState()
    {
        var first = new Border { Child = new TextBlock { Text = "First" } };
        var second = new Border { Child = new TextBlock { Text = "Second" } };
        RetainedContentPresenter.SetKeepAlive(first, true);
        RetainedContentPresenter.SetKeepAlive(second, true);
        var presenter = new RetainedContentPresenter { Content = first };
        presenter.SetLoadedState(true);
        var parent = first.VisualParent;
        int unloaded = 0;
        first.Unloaded += (_, _) => unloaded++;

        presenter.Content = second;

        Assert.Same(parent, first.VisualParent);
        Assert.True(first.IsLoaded);
        Assert.False(first.IsVisible);
        Assert.False(first.Child!.IsVisible);
        Assert.True(second.IsVisible);

        presenter.Content = first;

        Assert.Same(parent, first.VisualParent);
        Assert.True(first.IsLoaded);
        Assert.True(first.Child!.IsVisible);
        Assert.False(second.IsVisible);
        Assert.Equal(0, unloaded);
    }

    [Fact]
    public void OnlyTheSelectedViewAffectsLayoutAndReceivesHitTests()
    {
        var first = new Border { Width = 80, Height = 60, Background = Brushes.Blue };
        var second = new Border { Width = 30, Height = 20, Background = Brushes.Red };
        RetainedContentPresenter.SetKeepAlive(first, true);
        var presenter = new RetainedContentPresenter { Content = first };
        presenter.Measure(new Size(100, 100));
        presenter.Arrange(new Rect(0, 0, 100, 100));
        var firstPoint = first.TranslatePoint(new Point(5, 5), presenter);
        Assert.Same(first, presenter.HitTest(firstPoint)?.VisualHit);

        presenter.Content = second;
        presenter.Measure(new Size(100, 100));
        presenter.Arrange(new Rect(0, 0, 100, 100));
        var secondPoint = second.TranslatePoint(new Point(5, 5), presenter);
        Assert.Equal(new Size(30, 20), presenter.DesiredSize);
        Assert.Same(second, presenter.HitTest(secondPoint)?.VisualHit);
        Assert.NotSame(first, presenter.HitTest(firstPoint)?.VisualHit);
        Assert.Equal(Visibility.Visible, first.Visibility);
    }

    [Fact]
    public void HiddenViewStillReceivesInheritedBindingUpdates()
    {
        var text = new TextBlock();
        text.SetBinding(TextBlock.TextProperty, new Binding(nameof(ViewModel.Title)));
        RetainedContentPresenter.SetKeepAlive(text, true);
        var presenter = new RetainedContentPresenter { DataContext = new ViewModel("before"), Content = text };
        Assert.Equal("before", text.Text);

        presenter.Content = new Border();
        presenter.DataContext = new ViewModel("after");
        Assert.False(text.IsVisible);
        Assert.Equal("after", text.Text);

        presenter.Content = text;
        Assert.Equal("after", text.Text);
    }

    [Fact]
    public void AutomationChildrenChangeToTheSelectedView()
    {
        var first = new Button { Content = "First" };
        var second = new Button { Content = "Second" };
        RetainedContentPresenter.SetKeepAlive(first, true);
        RetainedContentPresenter.SetKeepAlive(second, true);
        var presenter = new RetainedContentPresenter { Content = first };
        var peer = presenter.GetAutomationPeer()!;
        Assert.Equal("First", Assert.Single(peer.GetChildren()).GetName());

        presenter.Content = second;
        Assert.Equal("Second", Assert.Single(peer.GetChildren()).GetName());

        presenter.Content = first;
        Assert.Equal("First", Assert.Single(peer.GetChildren()).GetName());
    }

    [Fact]
    public void ReturningViewReusesItsDrawingAndRepaintsAfterAHiddenChange()
    {
        MediaRenderCacheHost.Bootstrap();
        var first = new RenderingProbe(Colors.Blue);
        var second = new RenderingProbe(Colors.Red);
        RetainedContentPresenter.SetKeepAlive(first, true);
        RetainedContentPresenter.SetKeepAlive(second, true);
        var presenter = new RetainedContentPresenter { Content = first };
        Assert.Equal(Colors.Blue, RenderFill(presenter));
        int initialRenderCount = first.RenderCount;

        presenter.Content = second;
        Assert.Equal(Colors.Red, RenderFill(presenter));
        presenter.Content = first;
        Assert.Equal(Colors.Blue, RenderFill(presenter));
        Assert.Equal(initialRenderCount, first.RenderCount);

        presenter.Content = second;
        first.SetFill(Colors.Green);
        Assert.Equal(Colors.Red, RenderFill(presenter));
        presenter.Content = first;
        Assert.Equal(Colors.Green, RenderFill(presenter));
    }

    [Fact]
    public void ReleaseDetachesInactiveViewForTransfer()
    {
        var content = new Border();
        var transient = new Border();
        RetainedContentPresenter.SetKeepAlive(content, true);
        var original = new RetainedContentPresenter { Content = content };
        Assert.False(original.ReleaseRetainedContent(content));

        original.Content = transient;
        Assert.True(original.ReleaseRetainedContent(content));
        Assert.Null(content.VisualParent);
        Assert.False(original.ReleaseRetainedContent(content));

        var destination = new RetainedContentPresenter { Content = content };
        Assert.True(content.IsVisible);
        Assert.Same(destination, content.VisualParent!.VisualParent);

        original.Content = new Border();
        Assert.Null(transient.VisualParent);
    }

    [Fact]
    public void ClearingRetentionAndDiscardingATemplateReleaseAllViews()
    {
        var first = new Border();
        var second = new Border();
        RetainedContentPresenter.SetKeepAlive(first, true);
        RetainedContentPresenter.SetKeepAlive(second, true);
        var presenter = new RetainedContentPresenter { Content = first };
        presenter.Content = second;

        RetainedContentPresenter.SetKeepAlive(first, false);
        Assert.Null(first.VisualParent);

        RetainedContentPresenter.SetKeepAlive(first, true);
        presenter.Content = first;
        Control.ReleasePresentedContentRecursive(presenter);
        Assert.Null(first.VisualParent);
        Assert.Null(second.VisualParent);
    }

    [Fact]
    public void SelectionChangedByVisibilityHandlerUsesTheFinalView()
    {
        var first = new Border();
        var second = new Border();
        var third = new Border();
        RetainedContentPresenter.SetKeepAlive(first, true);
        var presenter = new RetainedContentPresenter { Content = first };
        first.IsVisibleChanged += (_, _) =>
        {
            if (!first.IsVisible) presenter.Content = third;
        };

        presenter.Content = second;

        Assert.Same(third, presenter.Content);
        Assert.True(third.IsVisible);
        Assert.False(first.IsVisible);
        Assert.Null(second.VisualParent);
    }

    private static Color RenderFill(RetainedContentPresenter presenter)
    {
        presenter.Measure(new Size(100, 80));
        presenter.Arrange(new Rect(0, 0, 100, 80));
        var recorder = new DrawingRecorder();
        recorder.BindWholeFrame();
        presenter.Render(recorder);
        var drawing = recorder.Commit();
        try { return Assert.Single(ColorsIn(drawing)); }
        finally { drawing.Release(); }
    }

    private static IEnumerable<Color> ColorsIn(RecordedDrawing drawing)
    {
        for (int i = 0; i < drawing.Count; i++)
        {
            var command = drawing.Commands[i];
            if (command.Kind == DrawCommandKind.DrawRectangle && command.A is SolidColorBrush brush)
                yield return brush.Color;
            if (command.Kind == DrawCommandKind.DrawRecordedDrawing && command.A is RecordedDrawing nested)
                foreach (var color in ColorsIn(nested)) yield return color;
        }
    }

    private sealed record ViewModel(string Title);

    private sealed class RenderingProbe(Color fill) : FrameworkElement
    {
        public int RenderCount { get; private set; }

        public void SetFill(Color color)
        {
            fill = color;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawing)
        {
            RenderCount++;
            drawing.DrawRectangle(new SolidColorBrush(fill), null, new Rect(RenderSize));
        }
    }
}
