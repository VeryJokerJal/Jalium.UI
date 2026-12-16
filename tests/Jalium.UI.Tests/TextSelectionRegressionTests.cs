using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Input;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.UI.Tests.RenderThread;
using System.Globalization;

namespace Jalium.UI.Tests;

public sealed class TextSelectionRegressionTests
{
    [Theory]
    [InlineData(false, "de")]
    [InlineData(true, "abcde")]
    public void ShiftLeftUsesTheAnchorOfTheNewSelection(bool selectAll, string expected)
    {
        var box = new TextBox { Text = "abcdef", CaretIndex = 2 };
        KeyDown(box, Key.Right, ModifierKeys.Shift);
        if (selectAll)
            KeyDown(box, Key.A, ModifierKeys.Control);
        else
            box.Select(3, 3);

        KeyDown(box, Key.Left, ModifierKeys.Shift);

        Assert.Equal(expected, box.SelectedText);
        Assert.Equal(5, box.CaretIndex);
    }

    [Fact]
    public void MovingSelectionStartClampsTheRangeAndNotifiesListeners()
    {
        var box = new TextBox { Text = "abcdef" };
        box.Select(1, 4);
        int changes = 0;
        box.SelectionChanged += (_, _) => changes++;

        box.SelectionStart = 5;

        Assert.Equal(1, box.SelectionLength);
        Assert.Equal("f", box.SelectedText);
        Assert.Equal(6, box.CaretIndex);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void SelectSnapsEachEndOfTheRequestedRangeIndependently()
    {
        var box = new TextBox { Text = "a\U0001F642bc" };

        box.Select(2, 2);
        Assert.Equal("\U0001F642b", box.SelectedText);

        box.Select(3, int.MaxValue);
        Assert.Equal("bc", box.SelectedText);

        box.Select(2, 0);
        Assert.Equal(0, box.SelectionLength);
    }

    [Fact]
    public void ReplacingAnEmptySelectionInsertsAtTheCaret()
    {
        var box = new TextBox { Text = "abcd", CaretIndex = 2 };

        box.SelectedText = "X";

        Assert.Equal("abXcd", box.Text);
        Assert.Equal("X", box.SelectedText);
        Assert.Equal(3, box.CaretIndex);
    }

    [Fact]
    public void ExternalTextUpdateKeepsTheSelectionOnGraphemeBoundaries()
    {
        var box = new TextBox { Text = "abcd" };
        box.Select(2, 1);
        int changes = 0;
        box.SelectionChanged += (_, _) => changes++;

        box.Text = "a\U0001F642c";

        Assert.Equal("\U0001F642", box.SelectedText);
        Assert.Equal(1, box.SelectionStart);
        Assert.Equal(3, box.CaretIndex);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void ExternalTextUpdateClearsHorizontalScrollWhenTheNewTextFits()
    {
        var box = new TextBox { Text = new string('7', 20), TextAlignment = TextAlignment.Right };
        box.Measure(new Size(62, 28));
        box.Arrange(new Rect(0, 0, 62, 28));
        box.CaretIndex = box.Text.Length;
        Assert.True(box.HorizontalOffset > 0);

        box.Text = "70";
        KeyDown(box, Key.A, ModifierKeys.Control);

        Assert.Equal(0, box.HorizontalOffset);
        Assert.Equal("70", box.SelectedText);
        Assert.Equal(62, box.GetRectFromCharacterIndex(box.Text.Length - 1, trailingEdge: true).X);
    }

    [Fact]
    public void PlainTextDragNotifiesListenersWhenTheRangeChanges()
    {
        var box = new TextBox { Text = "one two" };
        Arrange(box);
        var start = CharacterPoint(box.GetRectFromCharacterIndex(0));
        var end = CharacterPoint(box.GetRectFromCharacterIndex(box.Text.Length));
        var notifications = new List<string>();
        box.SelectionChanged += (_, _) => notifications.Add(box.SelectedText);

        Press(box, start);
        notifications.Clear();
        try
        {
            Drag(box, end);
            Drag(box, end);
            Assert.Equal(new[] { "one two" }, notifications);
        }
        finally
        {
            Release(box, end);
        }
    }

    [Fact]
    public void RevealingARightAlignedSelectionThroughAutomationKeepsItInPlace()
    {
        var box = new TextBox { Text = "70", TextAlignment = TextAlignment.Right, Padding = new Thickness(8) };
        Arrange(box);
        var before = box.GetRectFromCharacterIndex(0);

        box.ScrollToAutomationOffset(box.Text.Length);

        Assert.Equal(0, box.HorizontalOffset);
        Assert.Equal(before, box.GetRectFromCharacterIndex(0));
    }

    [Theory]
    [InlineData(TextAlignment.Left)]
    [InlineData(TextAlignment.Center)]
    [InlineData(TextAlignment.Right)]
    public void WrappedSelectionFollowsThePaintedRows(TextAlignment alignment)
    {
        using var context = RenderContext.GetOrCreateCurrent(RenderBackend.Software);
        var box = new TextBox
        {
            Text = "AB CD EF GH IJ KL",
            TextAlignment = alignment,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 16,
            Padding = new Thickness(4),
            SelectionBrush = Brushes.Blue,
            IsInactiveSelectionHighlightEnabled = true,
        };
        box.Measure(new Size(60, 160));
        box.Arrange(new Rect(0, 0, 60, 160));
        box.Select(1, 10);
        var paint = new SelectionDrawing();
        box.Render(paint);

        Assert.True(paint.Rectangles.Select(rect => rect.Y).Distinct().Count() > 1);
        double firstX = box.GetRectFromCharacterIndex(0).X;
        if (alignment == TextAlignment.Left)
            Assert.Equal(4, firstX);
        else
            Assert.True(firstX > 4);

        for (int index = 0; index < box.Text.Length; index++)
        {
            if (box.Text[index] == ' ') continue;
            Rect leading = box.GetRectFromCharacterIndex(index);
            Rect trailing = box.GetRectFromCharacterIndex(index, trailingEdge: true);
            var center = new Point((leading.X + trailing.X) / 2, leading.Top + leading.Height / 2);
            Assert.Equal(index is >= 1 and < 11, paint.Rectangles.Any(rect => rect.Contains(center)));
            Assert.Equal(index, box.GetCharacterIndexFromPoint(new Point(leading.X + .5, center.Y), snapToText: true));
        }
    }

    [RequiresBackendFact(RenderBackend.D3D12)]
    public void RightAlignedBidiSelectionPaintsOnlyTheSelectedGlyphs()
    {
        using var context = RenderContext.GetOrCreateCurrent(RenderBackend.D3D12);
        var box = new TextBox
        {
            Text = "abc אבג xyz",
            TextAlignment = TextAlignment.Right,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 16,
            SelectionBrush = Brushes.Blue,
            IsInactiveSelectionHighlightEnabled = true,
        };
        Arrange(box);
        box.Select(1, 4);
        var paint = new SelectionDrawing();
        box.Render(paint);

        Assert.Equal(2, paint.Rectangles.Count);
        for (int index = 0; index < box.Text.Length; index++)
        {
            if (box.Text[index] == ' ') continue;
            Rect leading = box.GetRectFromCharacterIndex(index);
            Rect trailing = box.GetRectFromCharacterIndex(index, trailingEdge: true);
            var center = new Point((leading.X + trailing.X) / 2, leading.Top + leading.Height / 2);
            Assert.Equal(index is >= 1 and < 5, paint.Rectangles.Any(rect => rect.Contains(center)));
        }
    }

    [Fact]
    public void ReplacingAMultilineSelectionCanBeUndoneWithItsOriginalRange()
    {
        var box = new TextBox { Text = "ab\r\ncd\r\nef", AcceptsReturn = true };
        box.Select(1, 7);
        Assert.Equal("b\r\ncd\r\n", box.SelectedText);

        box.RaiseEvent(new TextCompositionEventArgs(UIElement.TextInputEvent, "中", timestamp: 1));

        Assert.Equal("a中ef", box.Text);
        Assert.Equal(0, box.SelectionLength);
        Assert.True(box.Undo());
        Assert.Equal("ab\r\ncd\r\nef", box.Text);
        Assert.Equal("b\r\ncd\r\n", box.SelectedText);
    }

    [Fact]
    public void PasswordSelectionCanShrinkFromTheEndAfterSelectAll()
    {
        var box = new PasswordBox { Password = "abcdef" };
        box.Select(2, 0);
        KeyDown(box, Key.Right, ModifierKeys.Shift);
        KeyDown(box, Key.A, ModifierKeys.Control);
        KeyDown(box, Key.Left, ModifierKeys.Shift);

        Assert.Equal(0, box.SelectionStart);
        Assert.Equal(5, box.SelectionLength);
    }

    [Fact]
    public void NumericReplacementAcceptsTheSignAndSeparatorOfTheNewValue()
    {
        var box = new NumberBox { Value = -1.5 };
        var input = (IImeSupport)box;
        var replacement = (-2.5).ToString(CultureInfo.CurrentCulture);
        KeyDown(box, Key.A, ModifierKeys.Control);

        box.RaiseEvent(new TextCompositionEventArgs(UIElement.TextInputEvent, replacement, timestamp: 1));

        Assert.True(input.TryGetImeSurroundingText(out var snapshot));
        Assert.Equal(replacement, snapshot.Text);
        Assert.True(box.Undo());
        Assert.True(input.TryGetImeSurroundingText(out snapshot));
        Assert.Equal((-1.5).ToString(CultureInfo.CurrentCulture), snapshot.Text);
    }

    [Fact]
    public void CodeEditorCollapsedRangeInsideEmojiStaysCollapsed()
    {
        var editor = new EditControl { Text = "a\U0001F642b" };

        editor.Select(2, 0);

        Assert.Equal(0, editor.SelectionLength);
    }

    [Fact]
    public void RichTextShiftDragKeepsTheOriginalAnchorAndReleasesCapture()
    {
        var box = new RichTextBox { Document = FlowDocument.FromText("one two three") };
        Arrange(box);
        box.CaretPosition = box.Document.ContentStart;
        var end = new Point(box.ActualWidth - 2, 12);
        int changes = 0;
        box.SelectionChanged += (_, _) => changes++;

        Press(box, new Point(30, 12), ModifierKeys.Shift);
        try
        {
            Drag(box, end, ModifierKeys.Shift);
            Assert.Equal(0, box.Selection.AnchorPosition.DocumentOffset);
            Assert.StartsWith("one two three", box.Selection.Text);
            Assert.Equal(box.Selection.MovingPosition.DocumentOffset, box.CaretPosition.DocumentOffset);
            Assert.True(changes >= 2);
        }
        finally
        {
            Release(box, end);
        }
        Assert.NotSame(box, Mouse.Captured);
    }

    [Theory]
    [InlineData(nameof(TextBox))]
    [InlineData(nameof(NumberBox))]
    [InlineData(nameof(PasswordBox))]
    [InlineData(nameof(EditControl))]
    [InlineData(nameof(RichTextBox))]
    public void ImeCancellationPreservesTheSelectionAndCommitReplacesItOnce(string control)
    {
        UIElement editor = control switch
        {
            nameof(TextBox) => new TextBox { Text = "123" },
            nameof(NumberBox) => new NumberBox { Value = 123 },
            nameof(PasswordBox) => new PasswordBox { Password = "123" },
            nameof(EditControl) => new EditControl { Text = "123" },
            nameof(RichTextBox) => new RichTextBox { Document = FlowDocument.FromText("123") },
            _ => throw new ArgumentOutOfRangeException(nameof(control))
        };
        var input = (IImeSupport)editor;
        KeyDown(editor, Key.A, ModifierKeys.Control);

        input.OnImeCompositionStart();
        input.OnImeCompositionUpdate("4", 1);
        input.OnImeCompositionEnd(null);
        Assert.Equal("123", CurrentText());

        input.OnImeCompositionStart();
        input.OnImeCompositionUpdate("45", 2);
        editor.RaiseEvent(new TextCompositionEventArgs(UIElement.TextInputEvent, "45", timestamp: 1));
        input.OnImeCompositionEnd("45");
        Assert.Equal("45", CurrentText());

        string CurrentText()
        {
            if (editor is PasswordBox password) return password.Password;
            Assert.True(input.TryGetImeSurroundingText(out var snapshot));
            return snapshot.Text.TrimEnd('\n');
        }
    }

    private static void Arrange(FrameworkElement element)
    {
        element.Measure(new Size(240, 40));
        element.Arrange(new Rect(0, 0, 240, 40));
    }

    private static Point CharacterPoint(Rect caret) => new(caret.X, caret.Y + caret.Height / 2);

    private static void KeyDown(UIElement element, Key key, ModifierKeys modifiers) =>
        element.RaiseEvent(new KeyEventArgs(UIElement.KeyDownEvent, key, modifiers, isDown: true, isRepeat: false, timestamp: 0));

    private static void Press(UIElement element, Point point, ModifierKeys modifiers = ModifierKeys.None) =>
        element.RaiseEvent(new MouseButtonEventArgs(UIElement.MouseDownEvent, point, MouseButton.Left,
            MouseButtonState.Pressed, 1, MouseButtonState.Pressed, MouseButtonState.Released, MouseButtonState.Released,
            MouseButtonState.Released, MouseButtonState.Released, modifiers, 0));

    private static void Drag(UIElement element, Point point, ModifierKeys modifiers = ModifierKeys.None) =>
        element.RaiseEvent(new MouseEventArgs(UIElement.MouseMoveEvent, point,
            MouseButtonState.Pressed, MouseButtonState.Released, MouseButtonState.Released, MouseButtonState.Released,
            MouseButtonState.Released, modifiers, 1));

    private static void Release(UIElement element, Point point) =>
        element.RaiseEvent(new MouseButtonEventArgs(UIElement.MouseUpEvent, point, MouseButton.Left,
            MouseButtonState.Released, 1, MouseButtonState.Released, MouseButtonState.Released, MouseButtonState.Released,
            MouseButtonState.Released, MouseButtonState.Released, ModifierKeys.None, 2));

    private sealed class SelectionDrawing : RecordingRenderSink
    {
        public List<Rect> Rectangles { get; } = [];

        public override void DrawRectangle(Brush? brush, Pen? pen, Rect rectangle)
        {
            if (ReferenceEquals(brush, Brushes.Blue))
                Rectangles.Add(rectangle);
        }
    }
}
