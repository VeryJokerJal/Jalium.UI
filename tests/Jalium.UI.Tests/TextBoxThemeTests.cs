using System.Reflection;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Controls.Themes;
using Jalium.UI.Media;
using Jalium.UI.Media.Rendering;

namespace Jalium.UI.Tests;
[Collection("Application")]
public class TextBoxThemeTests
{
    private static void ResetApplicationState()
    {
        var currentField = typeof(Application).GetField("_current", BindingFlags.NonPublic | BindingFlags.Static);
        currentField?.SetValue(null, null);
        var resetMethod = typeof(ThemeManager).GetMethod("Reset", BindingFlags.NonPublic | BindingFlags.Static);
        resetMethod?.Invoke(null, null);
    }

    [Fact]
    public void TextBox_ImplicitThemeStyle_ShouldApplyWithoutLocalVisualOverrides()
    {
        ResetApplicationState();
        var app = new Application();
        try
        {
            var textBox = new TextBox();
            var host = new StackPanel
            {
                Width = 320,
                Height = 80
            };
            host.Children.Add(textBox);
            host.Measure(new Size(320, 80));
            host.Arrange(new Rect(0, 0, 320, 80));
            Assert.True(app.Resources.TryGetValue(typeof(TextBox), out var styleObj));
            Assert.IsType<Style>(styleObj);
            Assert.False(textBox.HasLocalValue(Control.BackgroundProperty));
            Assert.False(textBox.HasLocalValue(Control.ForegroundProperty));
            Assert.False(textBox.HasLocalValue(Control.BorderBrushProperty));
            Assert.NotNull(textBox.Background);
            Assert.NotNull(textBox.Foreground);
            Assert.NotNull(textBox.BorderBrush);
            Assert.NotNull(textBox.SelectionBrush);
            Assert.NotNull(textBox.CaretBrush);
            Assert.Equal(38, textBox.MinHeight);
            Assert.True(textBox.RenderSize.Height >= textBox.MinHeight);
        }
        finally
        {
            ResetApplicationState();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TextBox_TemplateBrushesAreVisibleOnFirstPaintAndTransitionOnLaterChanges(bool explicitStyle)
    {
        ResetApplicationState();
        _ = new Application();
        var host = new StackPanel();
        try
        {
            var box = new TextBox();
            if (explicitStyle)
            {
                box.Style = new Style(typeof(TextBox))
                {
                    Setters =
                    {
                        new Setter(Control.BackgroundProperty, new SolidColorBrush(Colors.Gray)),
                        new Setter(Control.BorderBrushProperty, new SolidColorBrush(Colors.White))
                    }
                };
            }
            host.Children.Add(box);
            host.Measure(new Size(320, 80));
            host.Arrange(new Rect(0, 0, 320, 80));
            var outer = Assert.IsType<Border>(box.FindName("OuterBorder"));
            Assert.NotNull(box.Background);
            Assert.NotNull(box.BorderBrush);
            Assert.Same(box.Background, outer.Background);
            Assert.Same(box.BorderBrush, outer.BorderBrush);
            Assert.False(outer.HasAutomaticTransition(Border.BackgroundProperty));
            Assert.False(outer.HasAutomaticTransition(Border.BorderBrushProperty));

            var recorder = new DrawingRecorder();
            recorder.BindWholeFrame();
            try { host.Render(recorder); }
            finally { recorder.Commit().Release(); }

            box.Background = new SolidColorBrush(Colors.Red);
            box.BorderBrush = new SolidColorBrush(Colors.Blue);
            Assert.True(outer.HasAutomaticTransition(Border.BackgroundProperty));
            Assert.True(outer.HasAutomaticTransition(Border.BorderBrushProperty));
        }
        finally
        {
            host.Children.Clear();
            ResetApplicationState();
        }
    }

    [Fact]
    public void TextBox_InternalResolvers_ShouldUseThemeResources()
    {
        ResetApplicationState();
        var app = new Application();
        try
        {
            Assert.True(app.Resources.TryGetValue("TextPlaceholder", out var placeholderObj));
            Assert.True(app.Resources.TryGetValue("ControlBorderFocused", out var focusedObj));
            var selectionBrush = Assert.IsAssignableFrom<Brush>(app.Resources["SelectionBackground"]);
            var caretBrush = Assert.IsAssignableFrom<Brush>(app.Resources["TextPrimary"]);
            var textBox = new TextBox();
            var placeholderMethod = typeof(TextBox).GetMethod("ResolvePlaceholderBrush", BindingFlags.Instance | BindingFlags.NonPublic);
            var focusedMethod = typeof(TextBox).GetMethod("ResolveFocusedBorderBrush", BindingFlags.Instance | BindingFlags.NonPublic);
            var selectionMethod = typeof(TextBoxBase).GetMethod("ResolveSelectionBrush", BindingFlags.Instance | BindingFlags.NonPublic);
            var caretMethod = typeof(TextBoxBase).GetMethod("ResolveCaretBrush", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(placeholderMethod);
            Assert.NotNull(focusedMethod);
            Assert.NotNull(selectionMethod);
            Assert.NotNull(caretMethod);
            Assert.Same(placeholderObj, placeholderMethod!.Invoke(textBox, null));
            Assert.Same(focusedObj, focusedMethod!.Invoke(textBox, null));
            Assert.Same(selectionBrush, selectionMethod!.Invoke(textBox, null));
            Assert.Same(caretBrush, caretMethod!.Invoke(textBox, null));
        }
        finally
        {
            ResetApplicationState();
        }
    }

    [Fact]
    public void TextBoxBase_EditingMenuUsesThePublicThemeTemplate()
    {
        // Clipboard access in a real Windows editing menu requires an STA dispatcher.
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { VerifyEditingMenuTheme(); }
            catch (Exception ex) { failure = ex; }
        });
        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Editing menu thread did not complete.");
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void VerifyEditingMenuTheme()
    {
        ResetApplicationState();
        var app = new Application();
        var nativeMenu = Jalium.UI.Controls.Platform.PlatformTextContextMenus.Show;
        ContextMenu? menu = null;
        try
        {
            Jalium.UI.Controls.Platform.PlatformTextContextMenus.Show = null;
            var textBox = new TextBox
            {
                Text = "Theme"
            };
            typeof(TextBoxBase).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(textBox, new object[] { true });
            menu = Assert.IsType<ContextMenu>(typeof(TextBoxBase).GetField("_editingContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(textBox));
            menu.ApplyTemplate();
            var frame = Assert.IsType<Border>(menu.FindName("PART_PopupBorder"));
            Assert.Same(app.Resources["MenuFlyoutPresenterBackground"], frame.Background);
            Assert.Same(app.Resources["MenuFlyoutPresenterBorderBrush"], frame.BorderBrush);
            Assert.All(menu.Items.OfType<MenuItem>(), item => Assert.IsType<string>(item.Header));
            Assert.False(menu.HasLocalValue(Control.BackgroundProperty));
        }
        finally
        {
            if (menu != null)
                menu.IsOpen = false;
            Jalium.UI.Controls.Platform.PlatformTextContextMenus.Show = nativeMenu;
            ResetApplicationState();
        }
    }
}
