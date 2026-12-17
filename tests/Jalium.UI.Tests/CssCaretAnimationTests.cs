using System.Reflection;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Media;
using Jalium.UI.Styling;
using Jalium.UI.Threading;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class CssCaretAnimationTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void EditorCanBlinkAgainAfterScrollingBackWithoutRefocusing()
    {
        var editor = new TextBox { Width = 80, Height = 24 };
        var viewport = new Canvas
        {
            Width = 100, Height = 50, ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        viewport.Children.Add(editor);
        var host = new BlinkHost { Child = viewport };
        bool VisibleAt(double y)
        {
            Canvas.SetTop(editor, y);
            host.Measure(new Size(150, 140));
            host.Arrange(new Rect(0, 0, 150, 140));
            return AnimationViewport.CanRender(editor);
        }

        Assert.True(VisibleAt(4));
        Assert.True(VisibleAt(46));
        Assert.False(VisibleAt(60));
        Assert.False(VisibleAt(-40));
        Assert.True(VisibleAt(4));
        viewport.Opacity = 0;
        Assert.False(VisibleAt(4));
        viewport.Opacity = 1;
        viewport.ClipToBoundsEdges = ClipEdges.Left | ClipEdges.Right;
        Assert.True(VisibleAt(60));
        Assert.False(VisibleAt(160));
        host.Child = null;
        Assert.False(AnimationViewport.CanRender(editor));
    }

    [Fact]
    public void EditorInsideScrollPaddingDoesNotBlinkUntilItsContentReappears()
    {
        var editor = new TextBox { Width = 80, Height = 24 };
        var content = new Canvas { Height = 400 };
        content.Children.Add(editor);
        var viewer = new ScrollViewer
        {
            Width = 200, Height = 150, Padding = new Thickness(12, 32, 12, 16),
            Content = content, CanContentScroll = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
        };
        var host = new BlinkHost { Child = viewer };
        void ScrollTo(double offset)
        {
            viewer.ScrollToVerticalOffset(offset);
            host.Measure(new Size(240, 180));
            host.Arrange(new Rect(0, 0, 240, 180));
        }

        ScrollTo(0);
        Assert.True(AnimationViewport.CanRender(editor));
        ScrollTo(23);
        Assert.True(AnimationViewport.CanRender(editor)); // one DIP visible
        ScrollTo(28);
        var field = editor.GetRenderBounds();
        Assert.True(field.Bottom > viewer.GetRenderBounds().Top);
        Assert.True(field.Bottom < viewer.GetRenderBounds().Top + viewer.Padding.Top);
        Assert.False(AnimationViewport.CanRender(editor));
        ScrollTo(0);
        Assert.True(AnimationViewport.CanRender(editor));
    }

    private sealed class BlinkHost : Decorator, IWindowHost
    {
        public void InvalidateWindow() { }
        public void AddDirtyElement(UIElement element) { }
        public void RequestFullInvalidation() { }
        public void SetNativeCapture() { }
        public void ReleaseNativeCapture() { }
    }

    [Theory]
    [InlineData(-100, 1, 530)]
    [InlineData(0, 1, 530)]
    [InlineData(529.9, 1, 1)]
    [InlineData(530, 0, 530)]
    [InlineData(1059.5, 0, 1)]
    [InlineData(1060, 1, 530)]
    [InlineData(1060610, 0, 450)]
    public void AndroidBlinkOnlySchedulesTheNextTransition(double elapsed, double opacity, int nextMs)
    {
        Assert.Equal((opacity, nextMs), CaretBlinkTiming.Sample(elapsed, fade: false));
    }

    [Theory]
    [InlineData(0, 1, 530)]
    [InlineData(530, 1, 33)]
    [InlineData(605, 0.5, 33)]
    [InlineData(680, 0, 530)]
    [InlineData(1210, 0, 33)]
    [InlineData(1285, 0.5, 33)]
    [InlineData(1360, 1, 530)]
    public void DesktopCaretKeepsItsFadeAndHoldPhases(double elapsed, double opacity, int nextMs)
    {
        Assert.Equal((opacity, nextMs), CaretBlinkTiming.Sample(elapsed, fade: true));
    }

    [Fact]
    public void AndroidCaretTimerStaysOffTheFrameClockAndDoesNotDrift()
    {
        static double Next(double now) => CaretBlinkTiming.TimerInterval(now, fade: false).TotalMilliseconds;
        for (int ms = 0; ms < 2 * CaretBlinkTiming.HoldMs; ms++)
        {
            var delay = CaretBlinkTiming.TimerInterval(ms, fade: false);
            Assert.False(DispatcherTimer.ShouldUseCompositionTarget(delay, 30));
            Assert.False(DispatcherTimer.ShouldUseCompositionTarget(delay, 120));
            var current = CaretBlinkTiming.Sample(ms, fade: false);
            Assert.NotEqual(current.Opacity, CaretBlinkTiming.Sample(ms + delay.TotalMilliseconds, fade: false).Opacity);
            Assert.Equal(CaretBlinkTiming.Sample(ms, fade: true).NextTickMs,
                CaretBlinkTiming.TimerInterval(ms, fade: true).TotalMilliseconds);
        }

        double now = 0;
        for (int tick = 1; tick <= 100; tick++)
        {
            now += Next(now) - 2; // timer woke slightly early
            Assert.InRange(now - tick * CaretBlinkTiming.HoldMs, 0, 20);
        }
    }

    [Fact]
    public void AndroidRichTextUsesOnlyItsOwnCaretTimer()
    {
        Assert.False(CaretBlinkTiming.UsesBaseTimer(new RichTextBox(), android: true));
        Assert.True(CaretBlinkTiming.UsesBaseTimer(new NumberBox(), android: true));
        Assert.True(CaretBlinkTiming.UsesBaseTimer(new TextBox(), android: true));
        Assert.True(CaretBlinkTiming.UsesBaseTimer(new RichTextBox(), android: false));
    }

    [Fact]
    public void TerminalOnlyBlinksWhileItsCursorIsVisibleAndFocused()
    {
        using var scope = new CompositionTargetTestScope();
        var template = new ControlTemplate(typeof(Terminal));
        template.SetVisualTree(() => new TerminalView { Name = "PART_View" });
        var terminal = new Terminal { AutoStartShell = false, AutoSize = false, Template = template };
        terminal.ApplyTemplate();
        terminal.Measure(new Size(320, 200));
        terminal.Arrange(new Rect(0, 0, 320, 200));
        terminal.SetLoadedState(true);
        try
        {
            Invoke(typeof(Terminal), terminal, "StartCaretAnimation");
            Assert.Null(Field(typeof(Terminal), terminal, "_caretTimer"));

            terminal.SetIsFocused(true);
            Assert.True(terminal.IsFocused);
            Assert.True(terminal.IsVisible);
            Assert.True(Assert.IsType<TerminalView>(Field(typeof(Terminal), terminal, "_view")).IsVisible);
            Invoke(typeof(Terminal), terminal, "StartCaretAnimation");
            var timer = Assert.IsType<DispatcherTimer>(Field(typeof(Terminal), terminal, "_caretTimer"));
            Assert.True(timer.IsEnabled);
            Assert.InRange(timer.Interval.TotalMilliseconds, 1, CaretBlinkTiming.HoldMs);
            void Tick() => typeof(Terminal).GetMethod("OnCaretTick", PrivateInstance)!
                .Invoke(terminal, [timer, EventArgs.Empty]);

            terminal.Write("\u001b[?25l");
            Tick();
            Assert.False(timer.IsEnabled);
            terminal.Write("\u001b[?25h");
            Invoke(typeof(Terminal), terminal, "StartCaretAnimation");
            Assert.True(timer.IsEnabled);

            CompositionTarget.SuspendRendering();
            ((ICssCaretAnimationHost)terminal).OnCssCaretAnimationChanged();
            Assert.False(timer.IsEnabled);
            CompositionTarget.ResumeRendering();
            ((ICssCaretAnimationHost)terminal).OnCssCaretAnimationChanged();
            Assert.True(timer.IsEnabled);
            terminal.SetValue(CssCaretAnimationProperties.ManualProperty, true);
            Assert.False(timer.IsEnabled);
            terminal.ClearValue(CssCaretAnimationProperties.ManualProperty);
            Assert.True(timer.IsEnabled);
            terminal.SetIsFocused(false);
            Tick();
            Assert.False(timer.IsEnabled);
        }
        finally
        {
            terminal.SetIsFocused(false);
            terminal.SetLoadedState(false);
            Invoke(typeof(Terminal), terminal, "StopCaretAnimation");
        }
    }

    [Fact]
    public void BackgroundEditorsStopDedicatedTimersWithoutChangingAuthoredCaretMode()
    {
        using var scope = new CompositionTargetTestScope();
        foreach (var (type, editor) in new (Type, Control)[] {
            (typeof(TextBoxBase), new TextBox()), (typeof(PasswordBox), new PasswordBox()),
            (typeof(RichTextBox), new RichTextBox()), (typeof(EditControl), new EditControl()) })
        {
            Invoke(type, editor, "StartCaretTimer");
            var timer = Assert.IsType<DispatcherTimer>(Field(type, editor, "_caretTimer"));
            try
            {
                Assert.True(timer.IsEnabled);
                CompositionTarget.SuspendRendering();
                ((ICssCaretAnimationHost)editor).OnCssCaretAnimationChanged();
                Assert.False(CssCaretAnimationProperties.IsManual(editor));
                Assert.False(timer.IsEnabled);
                Invoke(type, editor, "StartCaretTimer");
                Assert.False(timer.IsEnabled);
                CompositionTarget.ResumeRendering();
                Assert.False(CssCaretAnimationProperties.SuppressBlinking(editor));
            }
            finally
            {
                Invoke(type, editor, "StopCaretTimer");
            }
        }
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("manual")]
    [InlineData("inherit")]
    public void AcceptsCaretAnimationKeywords(string value)
        => Assert.True(Css.Supports("caret-animation", value));

    [Theory]
    [InlineData("blink")]
    [InlineData("manual auto")]
    [InlineData("none")]
    public void RejectsOtherCaretAnimationValues(string value)
        => Assert.False(Css.Supports("caret-animation", value));

    [Fact]
    public void ManualModeInheritsAndExplicitAutoRestoresNativeAnimation()
    {
        var parent = new StackPanel();
        var child = new TextBox();
        parent.Children.Add(child);
        Invoke(typeof(TextBoxBase), child, "StartCaretTimer");
        var timer = Assert.IsType<DispatcherTimer>(Field(typeof(TextBoxBase), child, "_caretTimer"));
        Assert.True(timer.IsEnabled);
        Css.SetStyle(parent, "caret-animation: manual");
        Assert.True(CssCaretAnimationProperties.IsManual(child));
        Assert.False(timer.IsEnabled);

        Css.SetStyle(child, "caret-animation: auto");
        Assert.False(CssCaretAnimationProperties.IsManual(child));
        Css.SetStyle(child, "caret-animation: inherit");
        Assert.True(CssCaretAnimationProperties.IsManual(child));
        Css.SetStyle(child, "caret-animation: initial");
        Assert.False(CssCaretAnimationProperties.IsManual(child));
        Css.SetStyle(child, "caret-animation: unset");
        Assert.True(CssCaretAnimationProperties.IsManual(child));
        Css.SetStyle(parent, string.Empty);
        CssEvaluationScheduler.FlushIfPending(child.Dispatcher);
        Assert.False(CssCaretAnimationProperties.IsManual(child));
        Invoke(typeof(TextBoxBase), child, "StopCaretTimer");
    }

    [Fact]
    public void ManualModeKeepsTextCaretVisibleAndStopsItsTimer()
    {
        var box = new TextBox();
        Invoke(typeof(TextBoxBase), box, "StartCaretTimer");
        var timer = Assert.IsType<DispatcherTimer>(Field(typeof(TextBoxBase), box, "_caretTimer"));
        Assert.True(timer.IsEnabled);

        Css.SetStyle(box, "caret-animation: manual");
        Assert.False(timer.IsEnabled);
        SetField(typeof(TextBoxBase), box, "_lastCaretBlink", DateTime.Now.AddMilliseconds(-900));
        Assert.Equal(1.0, (double)Invoke(typeof(TextBoxBase), box, "UpdateCaretAnimation")!);
        Invoke(typeof(TextBoxBase), box, "StartCaretTimer");
        Assert.False(timer.IsEnabled);

        Css.SetStyle(box, "caret-animation: auto");
        SetField(typeof(TextBoxBase), box, "_lastCaretBlink", DateTime.Now.AddMilliseconds(-900));
        Assert.Equal(0.0, (double)Invoke(typeof(TextBoxBase), box, "UpdateCaretAnimation")!);
        Invoke(typeof(TextBoxBase), box, "StartCaretTimer");
        Assert.True(timer.IsEnabled);
        Invoke(typeof(TextBoxBase), box, "StopCaretTimer");
    }

    [Fact]
    public void ManualModeStopsRichTextAndPasswordCaretTimers()
    {
        var rich = new RichTextBox();
        Invoke(typeof(TextBoxBase), rich, "StartCaretTimer");
        Invoke(typeof(RichTextBox), rich, "StartCaretTimer");
        var baseTimer = Assert.IsType<DispatcherTimer>(Field(typeof(TextBoxBase), rich, "_caretTimer"));
        var richTimer = Assert.IsType<DispatcherTimer>(Field(typeof(RichTextBox), rich, "_caretTimer"));
        Assert.True(baseTimer.IsEnabled);
        Assert.True(richTimer.IsEnabled);

        Css.SetStyle(rich, "caret-animation: manual");
        Assert.False(baseTimer.IsEnabled);
        Assert.False(richTimer.IsEnabled);
        SetField(typeof(RichTextBox), rich, "_lastCaretBlink", DateTime.Now.AddMilliseconds(-900));
        Assert.Equal(1.0, (double)Invoke(typeof(RichTextBox), rich, "UpdateRichCaretAnimation")!);

        var password = new PasswordBox();
        Invoke(typeof(PasswordBox), password, "StartCaretTimer");
        var passwordTimer = Assert.IsType<DispatcherTimer>(Field(typeof(PasswordBox), password, "_caretTimer"));
        Assert.True(passwordTimer.IsEnabled);
        Css.SetStyle(password, "caret-animation: manual");
        Assert.False(passwordTimer.IsEnabled);
        SetField(typeof(PasswordBox), password, "_lastCaretBlink", DateTime.Now.AddMilliseconds(-900));
        Assert.Equal(1.0, (double)Invoke(typeof(PasswordBox), password, "UpdateCaretAnimation")!);
    }

    [Fact]
    public void ManualModeStopsCodeAndHexEditorBlinking()
    {
        var edit = new EditControl();
        var caret = Field(typeof(EditControl), edit, "_caret")!;
        Invoke(caret.GetType(), caret, "StartBlinking");
        SetField(caret.GetType(), caret, "_lastResetTime", DateTime.UtcNow.AddMilliseconds(-900));
        Assert.Equal(0.0, (double)caret.GetType().GetProperty("Opacity")!.GetValue(caret)!);
        Invoke(typeof(EditControl), edit, "StartCaretTimer");
        var editorTimer = Assert.IsType<DispatcherTimer>(Field(typeof(EditControl), edit, "_caretTimer"));
        Assert.True(editorTimer.IsEnabled);

        Css.SetStyle(edit, "caret-animation: manual");
        Assert.False(editorTimer.IsEnabled);
        Assert.Equal(1.0, (double)caret.GetType().GetProperty("Opacity")!.GetValue(caret)!);
        Invoke(typeof(EditControl), edit, "StartCaretTimer");
        Assert.Null(Field(typeof(EditControl), edit, "_caretTimer"));

        var hex = new HexEditor();
        Css.SetStyle(hex, "caret-animation: manual");
        SetField(typeof(HexEditor), hex, "_caretVisible", false);
        Invoke(typeof(HexEditor), hex, "UpdateCaretBlink");
        Assert.True((bool)Field(typeof(HexEditor), hex, "_caretVisible")!);
    }

    private static object? Invoke(Type type, object target, string method)
        => type.GetMethod(method, PrivateInstance | BindingFlags.Public)!.Invoke(target, null);

    private static object? Field(Type type, object target, string name)
        => type.GetField(name, PrivateInstance)!.GetValue(target);

    private static void SetField(Type type, object target, string name, object value)
        => type.GetField(name, PrivateInstance)!.SetValue(target, value);
}
