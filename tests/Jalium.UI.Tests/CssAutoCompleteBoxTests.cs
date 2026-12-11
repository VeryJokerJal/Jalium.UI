using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Styling;
using System.Diagnostics;

namespace Jalium.UI.Tests;

[Collection("Application")]
public class CssAutoCompleteBoxTests : IDisposable
{
    private readonly object? _previousThemeKey = ResourceDictionary.CurrentThemeKey;

    public CssAutoCompleteBoxTests()
    {
        // These headless tests load the framework dictionary without creating
        // an Application, which normally selects the active theme.
        ResourceDictionary.CurrentThemeKey = "Dark";
    }

    public void Dispose() => ResourceDictionary.CurrentThemeKey = _previousThemeKey;

    [Fact]
    public void DirectBackgroundLayers_UseInputContentBox()
    {
        var box = DirectBox();
        Css.SetStyle(box,
            "border:8px solid transparent;padding:4px;background-color:blue;" +
            "background-image:linear-gradient(to right,red,lime);" +
            "background-size:20px 10px;background-position:right bottom;" +
            "background-repeat:no-repeat;background-origin:content-box;" +
            "background-clip:content-box");
        CssBorderRadiusTests.Layout(box, 80, 60);

        var pixels = CssBorderRadiusTests.Pixels(box, 80, 60);
        Assert.Equal((byte)0, Channel(pixels, 10, 30, 3));
        Assert.Equal((byte)255, Channel(pixels, 30, 43, 0));
        Assert.True(Channel(pixels, 50, 43, 2) > 100);
        Assert.True(Channel(pixels, 65, 43, 1) > 100);
    }

    [Fact]
    public void DirectBorder_PaintsDistinctSideColors()
    {
        var box = DirectBox();
        Css.SetStyle(box, "border:8px solid; border-color:red green blue yellow");
        CssBorderRadiusTests.Layout(box, 80, 60);

        var pixels = CssBorderRadiusTests.Pixels(box, 80, 60);
        Assert.Equal((byte)255, Channel(pixels, 40, 4, 2));
        Assert.Equal((byte)128, Channel(pixels, 76, 30, 1));
        Assert.Equal((byte)255, Channel(pixels, 40, 56, 0));
        Assert.Equal((byte)255, Channel(pixels, 4, 30, 1));
    }

    [Fact]
    public void CssEdges_AlignTextAndImeCaret()
    {
        var box = DirectBox();
        box.Text = "A";
        Css.SetStyle(box, "border:8px solid transparent;padding:4px");
        CssBorderRadiusTests.Layout(box, 80, 60);

        var drawing = new TextOriginContext();
        box.Render(drawing);
        var value = Assert.Single(drawing.Texts, entry => entry.Text == "A");
        Assert.Equal(12, value.Origin.X);
        Assert.Equal(12, box.GetImeCaretPosition().X);
        Assert.InRange(Math.Abs(box.GetImeCaretRectangle().Y - value.Origin.Y), 0, 3);
    }

    [Fact]
    public void OpenDropDown_KeepsInputBorderAndAnchorsSuggestionsBelowInput()
    {
        var box = ThemedBox();
        Css.SetStyle(box, "border:8px solid red;background-color:blue");
        CssBorderRadiusTests.Layout(box, 80, 100);
        var border = Assert.IsType<Border>(box.FindName("OuterBorder"));
        Assert.Equal(new Thickness(8), border.BorderThickness);
        Assert.Equal(Colors.Red, Assert.IsType<SolidColorBrush>(border.GetEffectiveBaseValue(Border.BorderBrushProperty)).Color);
        SettleChrome(border);
        var pixels = CssBorderRadiusTests.Pixels(box, 80, 100);
        Assert.Equal((byte)255, Channel(pixels, 40, 96, 2));
        box.FilteredItems.Add("apple");
        box.IsDropDownOpen = true;
        CssBorderRadiusTests.Layout(box, 80, 100);
        // The open state uses the theme focus brush, but must retain CSS geometry.
        Assert.Equal(new Thickness(8), border.BorderThickness);
        SettleChrome(border);
        Assert.Equal(Assert.IsType<SolidColorBrush>(box.FindResource("ControlBorderFocused")).Color,
            Assert.IsType<SolidColorBrush>(border.BorderBrush).Color);
        pixels = CssBorderRadiusTests.Pixels(box, 80, 100);
        Assert.Equal((byte)255, Channel(pixels, 40, 96, 3));
        Assert.Equal(Channel(pixels, 40, 4, 0), Channel(pixels, 40, 96, 0));
        Assert.Equal(Channel(pixels, 40, 4, 1), Channel(pixels, 40, 96, 1));
        Assert.Equal(Channel(pixels, 40, 4, 2), Channel(pixels, 40, 96, 2));
        var popup = Assert.IsType<Popup>(box.FindName("PART_Popup"));
        Assert.True(popup.IsOpen);
        Assert.Same(box, popup.PlacementTarget);
        Assert.Equal(PlacementMode.Bottom, popup.Placement);
    }

    // The template intentionally animates its chrome for 140 ms. Headless
    // bitmap rendering does not drive the composition clock. Render the
    // completed transition, rather than sampling its initial frame.
    private static void SettleChrome(Border border)
    {
        var start = Stopwatch.GetTimestamp();
        Jalium.UI.Animation.AnimationManager.ProcessFrame(start);
        var duration = border.TransitionDuration;
        var elapsed = duration.HasTimeSpan ? duration.TimeSpan.TotalSeconds : 0;
        Jalium.UI.Animation.AnimationManager.ProcessFrame(start + (long)((elapsed + 0.01) * Stopwatch.Frequency));
        Assert.False(border.HasAutomaticTransition(Border.BorderBrushProperty));
    }

    [Fact]
    public void OpenDropDown_PositionsBackgroundImageInInputContentBox()
    {
        var box = ThemedBox();
        box.FilteredItems.Add("apple");
        box.IsDropDownOpen = true;
        Css.SetStyle(box,
            "border:8px solid transparent;padding:4px;background-color:blue;" +
            "background-image:linear-gradient(to right,red,lime);" +
            "background-size:20px 10px;background-position:right bottom;" +
            "background-repeat:no-repeat;background-origin:content-box;" +
            "background-clip:content-box");
        CssBorderRadiusTests.Layout(box, 80, 100);

        var pixels = CssBorderRadiusTests.Pixels(box, 80, 100);
        Assert.True(Channel(pixels, 50, 83, 2) > 100);
        Assert.True(Channel(pixels, 65, 83, 1) > 100);
    }

    [Fact]
    public void ConstrainedOpenDropDown_KeepsInputBoxVisible()
    {
        var box = DirectBox();
        box.FilteredItems.Add("apple");
        box.IsDropDownOpen = true;
        Css.SetStyle(box, "border:8px solid red;padding:4px");
        CssBorderRadiusTests.Layout(box, 80, 60);

        var pixels = CssBorderRadiusTests.Pixels(box, 80, 60);
        Assert.Equal((byte)255, Channel(pixels, 40, 52, 2));
    }

    [Fact]
    public void CssEdges_PreserveSuggestionSelectionAndPopupAnchor()
    {
        var box = ThemedBox();
        box.ItemsSource = new[] { "apple", "apricot" };
        box.Text = "app";
        Css.SetStyle(box, "border:8px solid transparent;padding:4px");
        CssBorderRadiusTests.Layout(box, 80, 100);

        var popup = Assert.IsType<Popup>(box.FindName("PART_Popup"));
        var list = Assert.IsType<ListBox>(box.FindName("PART_SuggestionsList"));
        Assert.Same(box, popup.PlacementTarget);
        Assert.Equal(80, popup.Width);
        Assert.Equal("apple", Assert.Single(list.Items));
        var args = new KeyEventArgs(UIElement.KeyDownEvent, Key.Enter, ModifierKeys.None, true, false, 0);
        box.RaiseEvent(args);
        Assert.True(args.Handled);
        Assert.Equal("apple", box.Text);
        Assert.False(box.IsDropDownOpen);
    }

    [Fact]
    public void CssEdges_AddToInputHeightWithoutIncludingPopup()
    {
        var box = ThemedBox();
        Css.SetStyle(box, "border:0;padding:0");
        box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var baseline = box.DesiredSize.Height;
        box.FilteredItems.Add("apple");
        box.IsDropDownOpen = true;
        Css.SetStyle(box, "border:8px solid transparent;padding:4px");
        box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        Assert.Equal(baseline + 24, box.DesiredSize.Height);
        var openHeight = box.DesiredSize.Height;
        box.IsDropDownOpen = false;
        box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.Equal(openHeight, box.DesiredSize.Height);
    }

    [Fact]
    public void NativeBackgroundAndBorderBrush_KeepPriority()
    {
        var box = DirectBox();
        box.Background = Brushes.Lime;
        box.BorderBrush = Brushes.Lime;
        Css.SetStyle(box,
            "background-color:blue;background-clip:content-box;" +
            "border:8px solid; border-color:red blue yellow white;padding:4px");
        CssBorderRadiusTests.Layout(box, 80, 60);

        var pixels = CssBorderRadiusTests.Pixels(box, 80, 60);
        Assert.Equal((byte)255, Channel(pixels, 10, 30, 1));
        Assert.Equal((byte)0, Channel(pixels, 10, 30, 0));
        Assert.Equal((byte)255, Channel(pixels, 40, 4, 1));
        Assert.Equal((byte)0, Channel(pixels, 40, 4, 2));
    }

    [Fact]
    public void RemovingCssEdges_RestoresNativeInputHeight()
    {
        var box = DirectBox();
        Css.SetStyle(box, "border:8px solid transparent;padding:4px;background-color:blue");
        CssBorderRadiusTests.Layout(box, 80, 60);
        var styled = CssBorderRadiusTests.Pixels(box, 80, 60);
        Assert.Equal((byte)255, Channel(styled, 40, 50, 0));

        Css.SetStyle(box, string.Empty);
        CssBorderRadiusTests.Layout(box, 80, 60);
        var reset = CssBorderRadiusTests.Pixels(box, 80, 60);
        Assert.Equal((byte)0, Channel(reset, 40, 50, 3));
    }

    private static AutoCompleteBox DirectBox() => new()
    {
        Template = null,
        Foreground = Brushes.Transparent,
        PlaceholderText = string.Empty,
    };

    private static AutoCompleteBox ThemedBox()
    {
        var box = new AutoCompleteBox
        {
            Foreground = Brushes.Transparent,
            PlaceholderText = string.Empty,
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = new CornerRadius(0),
        };
        box.Resources.MergedDictionaries.Add(MenuFlyoutTemplateTestHelper.Themes.Value);
        return box;
    }

    private sealed class TextOriginContext : DrawingContextAdapter
    {
        internal List<(string Text, Point Origin)> Texts { get; } = [];

        public override void DrawText(FormattedText formattedText, Point origin)
            => Texts.Add((formattedText.Text, origin));
        public override void DrawLine(Pen pen, Point point0, Point point1) { }
        public override void DrawRectangle(Brush? brush, Pen? pen, Rect rectangle) { }
        public override void DrawRoundedRectangle(Brush? brush, Pen? pen, Rect rectangle, double radiusX, double radiusY) { }
        public override void DrawEllipse(Brush? brush, Pen? pen, Point center, double radiusX, double radiusY) { }
        public override void DrawGeometry(Brush? brush, Pen? pen, Geometry geometry) { }
        public override void DrawImage(ImageSource imageSource, Rect rectangle) { }
        public override void DrawBackdropEffect(Rect rectangle, IBackdropEffect effect, CornerRadius cornerRadius) { }
        public override void PushTransform(Transform transform) { }
        public override void PushClip(Geometry clipGeometry) { }
        public override void PushOpacity(double opacity) { }
        public override void Pop() { }
        public override void Close() { }
    }

    private static byte Channel(byte[] pixels, int x, int y, int channel)
        => pixels[(y * 80 + x) * 4 + channel];
}
