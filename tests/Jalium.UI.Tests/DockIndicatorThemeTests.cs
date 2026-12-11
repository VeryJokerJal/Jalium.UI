using System.Reflection;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Themes;
using Jalium.UI.Markup;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

[Collection("Application")]
public class DockIndicatorThemeTests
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
    public void DockIndicator_Template_ShouldUseThemeResourcesForChromeTargetsAndPreview()
    {
        ResetApplicationState();
        ThemeLoader.Initialize();
        var app = new Application();

        try
        {
            // DockIndicator retains hit geometry only. The public visual and
            // its authored template now select theme resources and paint them.
            var guide = new DockIndicatorVisual { ShowCenterCross = true };
            Layout(guide);
            AssertBrushMatches(app.Resources["ControlFillColorDefaultBrush"], guide.Background);
            AssertBrushMatches(app.Resources["ControlStrokeColorDefaultBrush"], guide.BorderBrush);
            AssertBrushMatches(app.Resources["TextFillColorSecondaryBrush"], guide.Foreground);
            AssertBrushMatches(app.Resources["AccentFillColorDefaultBrush"], guide.HoverBackground);
            AssertBrushMatches(app.Resources["TextOnAccentFillColorPrimaryBrush"], guide.HoverForeground);
            AssertBrushMatches(app.Resources["LayerFillColorDefaultBrush"], guide.ChromeBackground);
            AssertBrushMatches(app.Resources["SurfaceStrokeColorDefaultBrush"], guide.ChromeBorderBrush);

            var root = Assert.IsType<Grid>(guide.FindName("Root"));
            var canvas = Assert.IsType<Canvas>(root.Children[0]);
            var preview = Assert.IsType<Border>(guide.FindName("PART_Preview"));
            var chrome = canvas.Children.OfType<Border>().Where(x => !ReferenceEquals(x, preview)).ToArray();
            Assert.Equal(2, chrome.Length);
            Assert.All(chrome, border =>
            {
                AssertBrushMatches(guide.ChromeBackground, border.Background);
                AssertBrushMatches(guide.ChromeBorderBrush, border.BorderBrush);
                Assert.Equal(new Thickness(1), border.BorderThickness);
            });

            var targets = Descendants(guide).OfType<Border>().Where(x => x.Name == "TargetBorder").ToArray();
            Assert.NotEmpty(targets);
            Assert.All(targets, border =>
            {
                AssertBrushMatches(guide.Background, border.Background);
                AssertBrushMatches(guide.BorderBrush, border.BorderBrush);
                Assert.Equal(new Thickness(1), border.BorderThickness);
            });
            Assert.All(Descendants(guide).OfType<Border>().Where(x => x.Name == "IconOutline"),
                icon => AssertBrushMatches(guide.Foreground, icon.BorderBrush));
            Assert.Equal(Visibility.Collapsed, preview.Visibility);

            guide.HoveredPosition = DockPosition.Left;
            Layout(guide);
            var highlighted = Assert.Single(targets, x => x.DataContext is DockIndicatorTargetInfo { IsHovered: true });
            AssertBrushMatches(guide.HoverBackground, highlighted.Background);
            AssertBrushMatches(guide.HoverBackground, highlighted.BorderBrush);
            var icon = Assert.Single(Descendants(highlighted).OfType<Border>(), x => x.Name == "IconOutline");
            AssertBrushMatches(guide.HoverForeground, icon.BorderBrush);
            Assert.Equal(Visibility.Visible, preview.Visibility);
            AssertBrushMatches(guide.HoverBackground, preview.BorderBrush);
            Assert.Equal(new Thickness(1), preview.BorderThickness);
            Assert.Equal(0.68, preview.Opacity);
            var previewFill = Assert.IsType<Border>(preview.Child);
            AssertBrushMatches(guide.HoverBackground, previewFill.Background);
            Assert.Equal(0.3, previewFill.Opacity);

            guide.HoveredPosition = DockPosition.None;
            Layout(guide);
            Assert.Equal(Visibility.Collapsed, preview.Visibility);
            Assert.All(targets, border => AssertBrushMatches(guide.Background, border.Background));
        }
        finally
        {
            ResetApplicationState();
        }
    }

    private static void Layout(FrameworkElement element)
    {
        for (var i = 0; i < 4; i++)
        {
            element.InvalidateMeasure();
            element.Measure(new Size(360, 240));
            element.Arrange(new Rect(0, 0, 360, 240));
            element.UpdateLayout();
        }
    }

    private static IEnumerable<Visual> Descendants(Visual root)
    {
        for (var i = 0; i < root.VisualChildrenCount; i++)
        {
            var child = root.GetVisualChild(i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static void AssertBrushMatches(object? expectedObj, Brush? actual)
    {
        var expected = Assert.IsAssignableFrom<Brush>(expectedObj);
        Assert.NotNull(actual);

        if (expected is SolidColorBrush expectedSolid && actual is SolidColorBrush actualSolid)
        {
            Assert.Equal(expectedSolid.Color, actualSolid.Color);
            return;
        }

        Assert.Same(expected, actual);
    }
}
