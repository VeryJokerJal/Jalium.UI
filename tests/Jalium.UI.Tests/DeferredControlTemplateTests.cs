using Jalium.UI.Controls;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class DeferredControlTemplateTests
{
    [Fact]
    public void CollapsedAncestorDefersTemplateUntilFirstMeasure()
    {
        int created = 0;
        var host = new Grid { Visibility = Visibility.Collapsed };
        var control = new DeferredControl { Template = CreateTemplate(() => created++) };
        host.Children.Add(control);

        host.Measure(new Size(100, 100));
        Assert.Equal(0, created);
        Assert.Null(control.Viewport);

        host.Visibility = Visibility.Visible;
        host.Measure(new Size(100, 100));
        Assert.Equal(1, created);
        Assert.NotNull(control.Viewport);

        host.Visibility = Visibility.Collapsed;
        host.Measure(new Size(100, 100));
        host.Visibility = Visibility.Visible;
        host.Measure(new Size(100, 100));
        Assert.Equal(1, created);
    }

    [Fact]
    public void ExplicitApplicationMakesDeferredPartsAvailableBeforeLayout()
    {
        int created = 0;
        var control = new DeferredControl { Template = CreateTemplate(() => created++) };

        Assert.Equal(0, created);
        Assert.True(control.ApplyTemplate());
        Assert.NotNull(control.Viewport);
        Assert.False(control.ApplyTemplate());
        Assert.Equal(1, created);
    }

    private static ControlTemplate CreateTemplate(Action created)
    {
        var template = new ControlTemplate(typeof(DeferredControl));
        template.SetVisualTree(() =>
        {
            created();
            return new Border { Name = "PART_Viewport", Width = 40, Height = 25 };
        });
        return template;
    }

    private sealed class DeferredControl : Control
    {
        public FrameworkElement? Viewport => GetTemplateChild("PART_Viewport") as FrameworkElement;

        protected override bool ShouldDeferTemplateApplication() => true;
    }
}
