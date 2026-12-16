using System.Diagnostics;
using System.Reflection;
using Jalium.UI.Animation;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Themes;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

[Collection("Application")]
public class FocusedBorderThemeTests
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
    public void TextInputControls_ShouldResolveFocusedBorderBrushFromTheme()
    {
        ResetApplicationState();
        Jalium.UI.Markup.ThemeLoader.Initialize();
        var app = new Application();

        try
        {
            Assert.True(app.Resources.TryGetValue("ControlBorderFocused", out var focusedBrushObj));
            var focusedBrush = Assert.IsAssignableFrom<Brush>(focusedBrushObj);
            Assert.True(app.Resources.TryGetValue("FocusStrokeColorOuterBrush", out var focusOuterObj));
            Assert.True(app.Resources.TryGetValue("FocusStrokeColorInnerBrush", out var focusInnerObj));
            Assert.IsAssignableFrom<Brush>(focusOuterObj);
            Assert.IsAssignableFrom<Brush>(focusInnerObj);

            Assert.Same(focusedBrush, InvokeFocusedBrushResolver(new AutoCompleteBox()));
            Assert.Same(focusedBrush, InvokeFocusedBrushResolver(new NumberBox()));
            Assert.Same(focusedBrush, InvokeFocusedBrushResolver(new PasswordBox()));
            Assert.Same(focusedBrush, InvokeFocusedBrushResolver(new TextBox()));

            // DatePicker's authored template now owns its chrome. Exercise the
            // focus trigger and the actual part instead of its removed renderer.
            var picker = new DatePicker();
            picker.Measure(new Size(240, 50));
            picker.Arrange(new Rect(0, 0, 240, 50));
            var chrome = Assert.IsType<Border>(picker.FindName("PART_Root"));
            picker.UpdateIsKeyboardFocusWithin(true);
            Assert.Same(focusedBrush, picker.GetAnimationBaseValue(Control.BorderBrushProperty));
            long start = Stopwatch.GetTimestamp();
            AnimationManager.ProcessFrame(start);
            AnimationManager.ProcessFrame(start + Stopwatch.Frequency);
            Assert.Same(focusedBrush, chrome.BorderBrush);
        }
        finally
        {
            ResetApplicationState();
        }
    }

    private static Brush InvokeFocusedBrushResolver(Control control)
    {
        MethodInfo? method = null;
        for (Type? type = control.GetType(); type != null && method == null; type = type.BaseType)
            method = type.GetMethod("ResolveFocusedBorderBrush", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Brush>(method!.Invoke(control, null));
    }
}
