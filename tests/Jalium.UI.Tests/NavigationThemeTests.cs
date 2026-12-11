using System.Reflection;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Themes;
using Jalium.UI.Markup;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

[Collection("Application")]
public class NavigationThemeTests
{
    private static void ResetApplicationState()
    {
        var currentField = typeof(Application).GetField("_current",
            BindingFlags.NonPublic | BindingFlags.Static);
        currentField?.SetValue(null, null);

        var resetMethod = typeof(ThemeManager).GetMethod("Reset",
            BindingFlags.NonPublic | BindingFlags.Static);
        resetMethod?.Invoke(null, null);
    }

    [Fact]
    public void NavigationViewItemHeader_ImplicitThemeStyle_ShouldApplyWithoutLocalOverrides()
    {
        ResetApplicationState();
        var app = new Application();

        try
        {
            var header = new NavigationViewItemHeader { Content = "Header" };
            var host = new StackPanel { Width = 320, Height = 80 };
            host.Children.Add(header);

            host.Measure(new Size(320, 80));
            host.Arrange(new Rect(0, 0, 320, 80));

            Assert.True(app.Resources.TryGetValue(typeof(NavigationViewItemHeader), out var styleObj));
            Assert.IsType<Style>(styleObj);

            Assert.False(header.HasLocalValue(FrameworkElement.HeightProperty));
            Assert.False(header.HasLocalValue(FrameworkElement.MarginProperty));
            Assert.False(header.HasLocalValue(Control.ForegroundProperty));
            Assert.Equal(32, header.Height);
            Assert.Equal(16, header.Margin.Left);
            Assert.NotNull(header.Foreground);
        }
        finally
        {
            ResetApplicationState();
        }
    }

    [Fact]
    public void NavigationViewItemSeparator_ImplicitThemeStyle_ShouldApplyWithoutLocalOverrides()
    {
        ResetApplicationState();
        var app = new Application();

        try
        {
            var separator = new NavigationViewItemSeparator();
            var host = new StackPanel { Width = 320, Height = 40 };
            host.Children.Add(separator);

            host.Measure(new Size(320, 40));
            host.Arrange(new Rect(0, 0, 320, 40));

            Assert.True(app.Resources.TryGetValue(typeof(NavigationViewItemSeparator), out var styleObj));
            Assert.IsType<Style>(styleObj);

            Assert.False(separator.HasLocalValue(FrameworkElement.HeightProperty));
            Assert.False(separator.HasLocalValue(FrameworkElement.MarginProperty));
            Assert.False(separator.HasLocalValue(Control.BackgroundProperty));
            Assert.Equal(1, separator.Height);
            Assert.Equal(20, separator.Margin.Left);
            Assert.NotNull(separator.Background);
        }
        finally
        {
            ResetApplicationState();
        }
    }

    [Fact]
    public void NavigationViewItemTemplates_ShouldUseLiveThemeResources()
    {
        ResetApplicationState();
        var app = new Application();

        try
        {
            var header = new NavigationViewItemHeader { Content = "Header" };
            var separator = new NavigationViewItemSeparator();
            var host = new StackPanel();
            host.Children.Add(header);
            host.Children.Add(separator);
            host.Measure(new Size(320, 100));
            host.Arrange(new Rect(0, 0, 320, 100));
            host.UpdateLayout();

            // These controls now paint through their authored templates. The
            // resource identity must reach the live control and template part.
            var separatorChrome = Assert.IsType<Border>(separator.TemplateRootInternal);
            Assert.Same(app.Resources["TextSecondary"], header.Foreground);
            Assert.Same(app.Resources["ControlBorder"], separator.Background);
            Assert.Same(separator.Background, separatorChrome.Background);

            var headingInk = new SolidColorBrush(Colors.Red);
            var separatorInk = new SolidColorBrush(Colors.Blue);
            app.Resources["TextSecondary"] = headingInk;
            app.Resources["ControlBorder"] = separatorInk;
            host.UpdateLayout();
            Assert.Same(headingInk, header.Foreground);
            Assert.Same(separatorInk, separator.Background);
            Assert.Same(separatorInk, separatorChrome.Background);
        }
        finally
        {
            ResetApplicationState();
        }
    }

    [Fact]
    public void NavigationView_PaneScrollViewer_ShouldUseLayoutRounding()
    {
        ResetApplicationState();
        ThemeLoader.Initialize();
        var app = new Application();

        try
        {
            var navigationView = new NavigationView();
            navigationView.Style =
                Assert.IsType<Style>(app.Resources[typeof(NavigationView)]);
            navigationView.ApplyTemplate();

            var paneScrollViewer = Assert.IsType<ScrollViewer>(
                navigationView.FindName("PART_PaneScrollViewer"));

            Assert.True(paneScrollViewer.UseLayoutRounding);
        }
        finally
        {
            ResetApplicationState();
        }
    }

}
