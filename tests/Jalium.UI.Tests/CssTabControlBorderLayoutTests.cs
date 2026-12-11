using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.UI.Styling;
using TabDock = Jalium.UI.Controls.Dock;

namespace Jalium.UI.Tests;

public class CssTabControlBorderLayoutTests : IDisposable
{
    public CssTabControlBorderLayoutTests() => ScrollBarTemplateTestHelper.Register();
    public void Dispose() => ScrollBarTemplateTestHelper.Reset();

    [Theory]
    [InlineData(TabDock.Top, 14, 12, 172, 37, 14, 49, 172, 79)]
    [InlineData(TabDock.Bottom, 14, 91, 172, 37, 14, 12, 172, 79)]
    [InlineData(TabDock.Left, 14, 12, 120, 116, 134, 12, 52, 116)]
    [InlineData(TabDock.Right, 66, 12, 120, 116, 14, 12, 52, 116)]
    public void CssBorderAndPadding_ReserveSpaceForStripAndSelectedContent(
        TabDock placement,
        double stripX, double stripY, double stripWidth, double stripHeight,
        double contentX, double contentY, double contentWidth, double contentHeight)
    {
        var tabs = CreateTabs(placement);
        CssBorderRadiusTests.Layout(tabs, 200, 140);

        var strip = Assert.IsAssignableFrom<UIElement>(tabs.FindName("PART_HeaderDock"));
        var content = Assert.IsType<ContentPresenter>(tabs.FindName("PART_SelectedContentHost"));
        Assert.Equal(new Vector(stripX, stripY), OffsetWithin(tabs, strip));
        Assert.Equal(new Size(stripWidth, stripHeight), strip.RenderSize);
        Assert.Equal(new Vector(contentX, contentY), OffsetWithin(tabs, content));
        Assert.Equal(new Size(contentWidth, contentHeight), content.RenderSize);
    }

    [Fact]
    public void TabStripBackground_StaysInsideCssPaddingEdge()
    {
        var tabs = CreateTabs(TabDock.Top);
        CssBorderRadiusTests.Layout(tabs, 200, 140);
        var pixels = CssBorderRadiusTests.Pixels(tabs, 200, 140);

        Assert.Equal((byte)255, pixels[(4 * 200 + 100) * 4 + 2]);
        Assert.Equal((byte)0, pixels[(10 * 200 + 100) * 4 + 3]);
        Assert.Equal((byte)255, pixels[(20 * 200 + 100) * 4 + 1]);
    }

    [Fact]
    public void CssRemovalAndNativeBorderThickness_ReflowTabChildren()
    {
        var tabs = CreateTabs(TabDock.Top);
        CssBorderRadiusTests.Layout(tabs, 200, 140);
        var content = Assert.IsType<ContentPresenter>(tabs.FindName("PART_SelectedContentHost"));
        // The theme's one-pixel strip separator occupies layout space too.
        Assert.Equal(new Vector(14, 49), OffsetWithin(tabs, content));

        Css.SetStyle(tabs, "padding:2px");
        CssBorderRadiusTests.Layout(tabs, 200, 140);
        Assert.Equal(new Vector(2, 39), OffsetWithin(tabs, content));
        Assert.Equal(new Size(196, 99), content.RenderSize);

        tabs.BorderThickness = new Thickness(2, 3, 4, 5);
        Css.SetStyle(tabs, "border:8px solid red; padding:4px 6px");
        CssBorderRadiusTests.Layout(tabs, 200, 140);
        Assert.Equal(new Vector(8, 44), OffsetWithin(tabs, content));
        Assert.Equal(new Size(182, 87), content.RenderSize);
    }

    private static TabControl CreateTabs(TabDock placement)
    {
        var tabs = new TabControl
        {
            Background = null,
            CornerRadius = new CornerRadius(0),
            TabStripBackground = Brushes.Lime,
            TabStripPlacement = placement,
        };
        tabs.Items.Add(new TabItem
        {
            Header = "A",
            Content = new Border(),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        });
        Css.SetStyle(tabs, "border:8px solid red; padding:4px 6px");
        return tabs;
    }

    private static Vector OffsetWithin(Visual ancestor, Visual element)
    {
        var offset = new Vector();
        for (var current = element; !ReferenceEquals(current, ancestor); current = current.VisualParent!)
        {
            Assert.NotNull(current);
            offset += VisualTreeHelper.GetOffset(current);
        }
        return offset;
    }
}
