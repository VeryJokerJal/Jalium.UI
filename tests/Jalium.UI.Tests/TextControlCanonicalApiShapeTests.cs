using System.Reflection;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;

namespace Jalium.UI.Tests;

public sealed class TextControlCanonicalApiShapeTests
{
    private const BindingFlags DeclaredPublic =
        BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    [Fact]
    public void TextBoxBase_DeclaresOnlyTheWpfSurface()
    {
        Assert.Equal(typeof(Control), typeof(TextBoxBase).BaseType);
        ConstructorInfo constructor = Assert.Single(typeof(TextBoxBase).GetConstructors(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
        Assert.True(constructor.IsAssembly);

        AssertNames(typeof(TextBoxBase).GetFields(DeclaredPublic),
            "AcceptsReturnProperty", "AcceptsTabProperty", "AutoWordSelectionProperty",
            "CaretBrushProperty", "HorizontalScrollBarVisibilityProperty",
            "IsInactiveSelectionHighlightEnabledProperty", "IsReadOnlyCaretVisibleProperty",
            "IsReadOnlyProperty", "IsSelectionActiveProperty", "IsUndoEnabledProperty",
            "SelectionBrushProperty", "SelectionChangedEvent", "SelectionOpacityProperty",
            "SelectionTextBrushProperty", "TextChangedEvent", "UndoLimitProperty",
            "VerticalScrollBarVisibilityProperty");
        AssertNames(typeof(TextBoxBase).GetProperties(DeclaredPublic),
            "AcceptsReturn", "AcceptsTab", "AutoWordSelection", "CanRedo", "CanUndo",
            "CaretBrush", "ExtentHeight", "ExtentWidth", "HorizontalOffset",
            "HorizontalScrollBarVisibility", "IsInactiveSelectionHighlightEnabled", "IsReadOnly",
            "IsReadOnlyCaretVisible", "IsSelectionActive", "IsUndoEnabled", "SelectionBrush",
            "SelectionOpacity", "SelectionTextBrush", "SpellCheck", "UndoLimit", "VerticalOffset",
            "VerticalScrollBarVisibility", "ViewportHeight", "ViewportWidth");
        AssertMethodNames(typeof(TextBoxBase),
            "AppendText", "BeginChange", "Copy", "Cut", "DeclareChangeBlock", "EndChange",
            "LineDown", "LineLeft", "LineRight", "LineUp", "LockCurrentUndoUnit", "OnApplyTemplate",
            "PageDown", "PageLeft", "PageRight", "PageUp", "Paste", "Redo", "ScrollToEnd",
            "ScrollToHome", "ScrollToHorizontalOffset", "ScrollToVerticalOffset", "SelectAll", "Undo");
        Assert.False(typeof(TextBoxBase).GetProperty(nameof(TextBoxBase.HorizontalOffset))!.CanWrite);
        Assert.False(typeof(TextBoxBase).GetProperty(nameof(TextBoxBase.VerticalOffset))!.CanWrite);
    }

    [Fact]
    public void TextBox_DeclaresSelectionAndLineApisOnTheCorrectOwner()
    {
        Assert.Equal(typeof(TextBoxBase), typeof(TextBox).BaseType);
        // PlaceholderText is an intentional Jalium extension on each input
        // owner. Keep the complete declared surface explicit, including it.
        AssertNames(typeof(TextBox).GetFields(DeclaredPublic),
            "CharacterCasingProperty", "MaxLengthProperty", "MaxLinesProperty", "MinLinesProperty",
            "PlaceholderTextProperty", "TextAlignmentProperty", "TextDecorationsProperty", "TextProperty", "TextWrappingProperty");
        AssertNames(typeof(TextBox).GetProperties(DeclaredPublic),
            "CaretIndex", "CharacterCasing", "LineCount", "MaxLength", "MaxLines", "MinLines",
            "PlaceholderText", "SelectedText", "SelectionLength", "SelectionStart", "Text", "TextAlignment",
            "TextDecorations", "TextWrapping", "Typography");
        AssertMethodNames(typeof(TextBox),
            "Clear", "GetCharacterIndexFromLineIndex", "GetCharacterIndexFromPoint",
            "GetFirstVisibleLineIndex", "GetLastVisibleLineIndex", "GetLineIndexFromCharacterIndex",
            "GetLineLength", "GetLineText", "GetNextSpellingErrorCharacterIndex",
            "GetRectFromCharacterIndex", "GetRectFromCharacterIndex", "GetSpellingError",
            "GetSpellingErrorLength", "GetSpellingErrorStart", "ScrollToLine", "Select",
            "ShouldSerializeText");
    }

    [Fact]
    public void RichTextBox_DeclaresItsDocumentSurfaceAndTemplateOverride()
    {
        Assert.Equal(typeof(TextBoxBase), typeof(RichTextBox).BaseType);
        AssertNames(typeof(RichTextBox).GetFields(DeclaredPublic), "IsDocumentEnabledProperty");
        AssertNames(typeof(RichTextBox).GetProperties(DeclaredPublic),
            "CaretPosition", "Document", "IsDocumentEnabled", "Selection");
        AssertMethodNames(typeof(RichTextBox),
            "GetNextSpellingErrorPosition", "GetPositionFromPoint", "GetSpellingError",
            "GetSpellingErrorRange", "OnApplyTemplate", "ShouldSerializeDocument");
        MethodInfo applyTemplate = typeof(RichTextBox).GetMethod(nameof(RichTextBox.OnApplyTemplate), DeclaredPublic)!;
        Assert.True(applyTemplate.IsVirtual);
        Assert.Equal(typeof(FrameworkElement), applyTemplate.GetBaseDefinition().DeclaringType);
    }

    [Fact]
    public void PasswordBox_IsSealedAndDeclaresItsWpfSurfaceAndPlaceholderExtension()
    {
        Assert.True(typeof(PasswordBox).IsSealed);
        Assert.Equal(typeof(Control), typeof(PasswordBox).BaseType);
        AssertNames(typeof(PasswordBox).GetFields(DeclaredPublic),
            "CaretBrushProperty", "IsInactiveSelectionHighlightEnabledProperty",
            "IsSelectionActiveProperty", "MaxLengthProperty", "PasswordChangedEvent",
            "PasswordCharProperty", "PlaceholderTextProperty", "SelectionBrushProperty", "SelectionOpacityProperty",
            "SelectionTextBrushProperty");
        AssertNames(typeof(PasswordBox).GetProperties(DeclaredPublic),
            "CaretBrush", "IsInactiveSelectionHighlightEnabled", "IsSelectionActive", "MaxLength",
            "Password", "PasswordChar", "PlaceholderText", "SecurePassword", "SelectionBrush", "SelectionOpacity",
            "SelectionTextBrush");
        AssertMethodNames(typeof(PasswordBox), "Clear", "OnApplyTemplate", "Paste", "SelectAll");
    }

    [Fact]
    public void ImeExtensionContract_IsExportedThroughCoreFacade()
    {
        Assert.True(typeof(IImeSupport).IsPublic);
        Assert.True(typeof(ImeSurroundingTextSnapshot).IsPublic);
        Assert.True(typeof(ImeTextRangeGeometry).IsPublic);

        Type[] exports = typeof(TextBox).Assembly.GetExportedTypes();
        Assert.Contains(typeof(IImeSupport), exports);
        Assert.Contains(typeof(ImeSurroundingTextSnapshot), exports);
        Assert.Contains(typeof(ImeTextRangeGeometry), exports);

        Assembly core = Assembly.Load("Jalium.UI.Core");
        Type[] coreForwarders = core.GetForwardedTypes();
        Assert.Contains(typeof(IImeSupport), coreForwarders);
        Assert.Contains(typeof(ImeSurroundingTextSnapshot), coreForwarders);
        Assert.Contains(typeof(ImeTextRangeGeometry), coreForwarders);
        Assert.Same(typeof(IImeSupport), core.GetType(typeof(IImeSupport).FullName!, throwOnError: true));
        Assert.Same(typeof(ImeSurroundingTextSnapshot), core.GetType(typeof(ImeSurroundingTextSnapshot).FullName!, throwOnError: true));
        Assert.Same(typeof(ImeTextRangeGeometry), core.GetType(typeof(ImeTextRangeGeometry).FullName!, throwOnError: true));
    }

    [Fact]
    public void TextImplementationHelpers_AreNotExported()
    {
        string[] forbidden =
        [
            "Jalium.UI.Controls.SpellChecker",
            "Jalium.UI.Controls.PasswordRevealMode",
            "Jalium.UI.Controls.FormattedRegion",
            "Jalium.UI.Controls.FormattedRegionType",
            "Jalium.UI.Controls.FormattingResult",
        ];
        HashSet<string> exports = typeof(TextBox).Assembly.GetExportedTypes()
            .Select(type => type.FullName!)
            .ToHashSet(StringComparer.Ordinal);

        foreach (string fullName in forbidden)
            Assert.DoesNotContain(fullName, exports);
    }

    private static void AssertMethodNames(Type type, params string[] expected)
    {
        string[] actual = type.GetMethods(DeclaredPublic)
            .Where(method => !method.IsSpecialName)
            .Select(method => method.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual);
    }

    private static void AssertNames<TMember>(IEnumerable<TMember> members, params string[] expected)
        where TMember : MemberInfo
    {
        string[] actual = members.Select(member => member.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual);
    }
}
