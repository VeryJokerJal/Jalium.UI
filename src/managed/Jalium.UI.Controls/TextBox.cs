using System.Text;
using System.Globalization;
using Jalium.UI.Automation;
using Jalium.UI.Controls.Automation;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Interop;
using Jalium.UI.Controls.Themes;
using Jalium.UI.Markup;
using Jalium.UI.Media;
using Jalium.UI.Styling;

namespace Jalium.UI.Controls;

/// <summary>
/// A control for editing plain text.
/// </summary>
public partial class TextBox : TextBoxBase, IImeSupport, IAddChild
{
    private InputMethodWeakSubscription<TextBox>? _imeSubscription;
    private readonly MacOSWordNavigationLayout _macWordLayout = new();
    #region Automation

    /// <inheritdoc />
    protected override AutomationPeer? OnCreateAutomationPeer()
    {
        return new TextBoxAutomationPeer(this);
    }

    #endregion

    #region Fields

    // Multi-line support
    private List<TextLine> _lines = new();
    private bool _linesDirty = true;

    // Visual line counts (logical lines may wrap to multiple visual rows when
    // TextWrapping != NoWrap). Parallel to _lines. Invalidated whenever _lines
    // changes or the wrap width / font metrics change.
    private readonly List<int> _lineVisualCounts = new();
    private double _cachedWrapWidth = double.NaN;
    private TextWrapping _cachedWrapMode = TextWrapping.NoWrap;
    private double _cachedVisualLineHeight = double.NaN;
    private string? _cachedVisualFontFamily;
    private double _cachedVisualFontSize = double.NaN;
    private int _cachedVisualFontWeight;
    private int _cachedVisualFontStyle;
    private long _cachedVisualFontEpoch = -1;
    private CssInputTextSpacing _cachedVisualSpacing;

    // Text width measurement cache for accurate selection/caret positioning
    private Dictionary<string, double> _textWidthCache = new();
    private string? _cachedFontFamily;
    private double _cachedFontSize;
    private int _cachedFontWeight;
    private int _cachedFontStyle;
    private int _cachedFontStretch;
    private const int MaxCacheSize = 256;
    private RenderLineCache? _renderLineCache;

    // IME support
    private bool _isImeComposing;
    private string _imeCompositionString = string.Empty;
    private int _imeCompositionCursor;
    private int _imeCompositionStart;

    // Cached caret pen
    private Pen? _caretPen;
    private Brush? _caretPenBrush;
    private double _caretPenOpacity;
    private Border? _cssBorderPainter;

    // Spell checking
    private List<SpellingError> _spellingErrors = new();

    // Auto-formatting
    private List<FormattedRegion> _formattedRegions = new();

    // Fallback brushes & pens for rendering (used when theme resources are unavailable)
    private static readonly SolidColorBrush s_fallbackFocusBorderBrush = new(ThemeColors.ControlBorderFocused);
    private static readonly SolidColorBrush s_fallbackPlaceholderTextBrush = new(Color.FromRgb(128, 128, 128));
    private static readonly SolidColorBrush s_fallbackWhiteBrush = new(Color.White);
    private static readonly SolidColorBrush s_spellErrorBrush = new(Color.FromRgb(255, 0, 0));
    private static readonly Pen s_spellErrorPen = new(s_spellErrorBrush, 1);
    private static readonly SolidColorBrush s_compositionBgBrush = new(Color.FromRgb(60, 60, 80));
    private static readonly SolidColorBrush s_compositionTextBrush = new(Color.FromRgb(255, 255, 200));
    private static readonly SolidColorBrush s_compositionUnderlineBrush = new(Color.FromRgb(200, 200, 100));
    private static readonly Pen s_compositionUnderlinePen = new(s_compositionUnderlineBrush, 1);
    private static readonly Pen s_compositionCursorPen = new(s_fallbackWhiteBrush, 1);

    // Theme-aware brush accessors
    private Brush FocusBorderBrush => TryFindResource("AccentBrush") as Brush ?? s_fallbackFocusBorderBrush;
    private Brush PlaceholderTextBrush => TryFindResource("TextFillColorTertiaryBrush") as Brush ?? s_fallbackPlaceholderTextBrush;
    private Brush TextBoxWhiteBrush => TryFindResource("TextFillColorPrimaryBrush") as Brush ?? s_fallbackWhiteBrush;

    #endregion

    #region Dependency Properties

    /// <summary>
    /// Identifies the Text dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Content)]
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(TextBox),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnTextChanged));

    /// <summary>
    /// Identifies the MaxLength dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public static readonly DependencyProperty MaxLengthProperty =
        DependencyProperty.Register(nameof(MaxLength), typeof(int), typeof(TextBox),
            new PropertyMetadata(0));

    /// <summary>
    /// Identifies the TextWrapping dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Typography)]
    public static readonly DependencyProperty TextWrappingProperty =
        DependencyProperty.Register(nameof(TextWrapping), typeof(TextWrapping), typeof(TextBox),
            new PropertyMetadata(TextWrapping.NoWrap, OnLayoutPropertyChanged));

    /// <summary>
    /// Identifies the TextAlignment dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Typography)]
    public static readonly DependencyProperty TextAlignmentProperty =
        DependencyProperty.Register(nameof(TextAlignment), typeof(TextAlignment), typeof(TextBox),
            new PropertyMetadata(TextAlignment.Left, OnVisualPropertyChanged));

    /// <summary>Identifies the TextDecorations dependency property.</summary>
    public static readonly DependencyProperty TextDecorationsProperty =
        Documents.TextElement.TextDecorationsProperty.AddOwner(typeof(TextBox),
            new PropertyMetadata(null, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the PlaceholderText dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Content)]
    public static readonly DependencyProperty PlaceholderTextProperty =
        DependencyProperty.Register(nameof(PlaceholderText), typeof(string), typeof(TextBox),
            new PropertyMetadata(string.Empty, OnVisualPropertyChanged));

    /// <summary>
    /// Identifies the SpellCheckLanguage dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Other)]
    internal static readonly DependencyProperty SpellCheckLanguageProperty =
        DependencyProperty.Register(nameof(SpellCheckLanguage), typeof(string), typeof(TextBox),
            new PropertyMetadata("en-US", OnSpellCheckConfigurationChanged));

    /// <summary>
    /// Identifies the IsAutoCorrectEnabled dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    internal static readonly DependencyProperty IsAutoCorrectEnabledProperty =
        DependencyProperty.Register(nameof(IsAutoCorrectEnabled), typeof(bool), typeof(TextBox),
            new PropertyMetadata(false));

    /// <summary>
    /// Identifies the IsAutoCapitalizationEnabled dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    internal static readonly DependencyProperty IsAutoCapitalizationEnabledProperty =
        DependencyProperty.Register(nameof(IsAutoCapitalizationEnabled), typeof(bool), typeof(TextBox),
            new PropertyMetadata(false));

    /// <summary>
    /// Identifies the DetectUrls dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Other)]
    internal static readonly DependencyProperty DetectUrlsProperty =
        DependencyProperty.Register(nameof(DetectUrls), typeof(bool), typeof(TextBox),
            new PropertyMetadata(false, OnFormatDetectionChanged));

    /// <summary>
    /// Identifies the <see cref="CharacterCasing"/> dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Typography)]
    public static readonly DependencyProperty CharacterCasingProperty =
        DependencyProperty.Register(nameof(CharacterCasing), typeof(CharacterCasing), typeof(TextBox),
            new PropertyMetadata(CharacterCasing.Normal));

    /// <summary>
    /// Identifies the <see cref="MinLines"/> dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public static readonly DependencyProperty MinLinesProperty =
        DependencyProperty.Register(nameof(MinLines), typeof(int), typeof(TextBox),
            new PropertyMetadata(1, OnLayoutPropertyChanged));

    /// <summary>
    /// Identifies the <see cref="MaxLines"/> dependency property.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public static readonly DependencyProperty MaxLinesProperty =
        DependencyProperty.Register(nameof(MaxLines), typeof(int), typeof(TextBox),
            new PropertyMetadata(int.MaxValue, OnLayoutPropertyChanged));

    #endregion

    #region CLR Properties

    /// <summary>
    /// Gets or sets the text content.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Content)]
    public string Text
    {
        get => (string)(GetValue(TextProperty) ?? string.Empty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>Gets or sets the insertion position of the caret.</summary>
    public int CaretIndex
    {
        get => CaretIndexCore;
        set => CaretIndexCore = value;
    }

    /// <summary>Gets or sets the starting position of the current selection.</summary>
    public int SelectionStart
    {
        get => SelectionStartCore;
        set => SelectionStartCore = value;
    }

    /// <summary>Gets or sets the number of characters in the current selection.</summary>
    public int SelectionLength
    {
        get => SelectionLengthCore;
        set => SelectionLengthCore = value;
    }

    /// <summary>Gets or replaces the currently selected text.</summary>
    public string SelectedText
    {
        get => SelectedTextCore;
        set => SelectedTextCore = value;
    }

    /// <summary>
    /// Replaces <see cref="Text"/> with the contents of a text file. A byte-order
    /// mark, if present, decides the encoding; otherwise <paramref name="encoding"/>
    /// is used — UTF-8 when it is <see langword="null"/>. Legacy code pages such as
    /// <c>Encoding.GetEncoding(936)</c> (GBK) are supported.
    /// </summary>
    internal void LoadFromFile(string path, System.Text.Encoding? encoding = null)
        => Text = TextFile.ReadAllText(path, encoding);

    /// <summary>
    /// Writes <see cref="Text"/> to a file using <paramref name="encoding"/> —
    /// UTF-8 when it is <see langword="null"/>.
    /// </summary>
    internal void SaveToFile(string path, System.Text.Encoding? encoding = null)
        => TextFile.WriteAllText(path, Text, encoding);

    /// <summary>
    /// Gets or sets the maximum number of characters (0 = unlimited).
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public int MaxLength
    {
        get => (int)GetValue(MaxLengthProperty)!;
        set => SetValue(MaxLengthProperty, value);
    }

    /// <summary>
    /// Gets or sets the text wrapping mode.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Typography)]
    public TextWrapping TextWrapping
    {
        get => (TextWrapping)GetValue(TextWrappingProperty)!;
        set => SetValue(TextWrappingProperty, value);
    }

    /// <summary>
    /// Gets or sets the text alignment.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Typography)]
    public TextAlignment TextAlignment
    {
        get => (TextAlignment)GetValue(TextAlignmentProperty)!;
        set => SetValue(TextAlignmentProperty, value);
    }

    /// <summary>
    /// Gets or sets the placeholder text shown when the text box is empty.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Content)]
    public string PlaceholderText
    {
        get => (string)(GetValue(PlaceholderTextProperty) ?? string.Empty);
        set => SetValue(PlaceholderTextProperty, value);
    }

    /// <summary>
    /// Gets or sets whether spell checking is enabled.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    internal bool IsSpellCheckEnabled
    {
        get => Jalium.UI.Controls.SpellCheck.GetIsEnabled(this);
        set => Jalium.UI.Controls.SpellCheck.SetIsEnabled(this, value);
    }

    /// <summary>
    /// Gets or sets the spell check language (e.g., "en-US", "zh-CN").
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Other)]
    internal string SpellCheckLanguage
    {
        get => (string)(GetValue(SpellCheckLanguageProperty) ?? "en-US");
        set => SetValue(SpellCheckLanguageProperty, value);
    }

    /// <summary>
    /// Gets the current spelling errors.
    /// </summary>
    internal IReadOnlyList<SpellingError> SpellingErrors => _spellingErrors;

    /// <summary>
    /// Gets or sets whether auto-correction is enabled.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    internal bool IsAutoCorrectEnabled
    {
        get => (bool)GetValue(IsAutoCorrectEnabledProperty)!;
        set => SetValue(IsAutoCorrectEnabledProperty, value);
    }

    /// <summary>
    /// Gets or sets whether auto-capitalization is enabled.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.State)]
    internal bool IsAutoCapitalizationEnabled
    {
        get => (bool)GetValue(IsAutoCapitalizationEnabledProperty)!;
        set => SetValue(IsAutoCapitalizationEnabledProperty, value);
    }

    /// <summary>
    /// Gets or sets whether URL detection is enabled.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Other)]
    internal bool DetectUrls
    {
        get => (bool)GetValue(DetectUrlsProperty)!;
        set => SetValue(DetectUrlsProperty, value);
    }

    /// <summary>
    /// Gets or sets how characters are cased as they are entered. The casing is
    /// applied to typed and pasted input; a programmatic <see cref="Text"/>
    /// assignment is left exactly as supplied.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Typography)]
    public CharacterCasing CharacterCasing
    {
        get => (CharacterCasing)GetValue(CharacterCasingProperty)!;
        set => SetValue(CharacterCasingProperty, value);
    }

    /// <summary>
    /// Gets or sets the minimum number of visible text lines. When no explicit
    /// <see cref="FrameworkElement.Height"/> is set, the control is never
    /// measured shorter than this many lines. The default is 1.
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public int MinLines
    {
        get => (int)GetValue(MinLinesProperty)!;
        set => SetValue(MinLinesProperty, value);
    }

    /// <summary>
    /// Gets or sets the maximum number of visible text lines. When no explicit
    /// <see cref="FrameworkElement.Height"/> is set, the control is never
    /// measured taller than this many lines; any further content scrolls.
    /// The default is <see cref="int.MaxValue"/> (unbounded).
    /// </summary>
    [DevToolsPropertyCategory(DevToolsPropertyCategory.Layout)]
    public int MaxLines
    {
        get => (int)GetValue(MaxLinesProperty)!;
        set => SetValue(MaxLinesProperty, value);
    }

    /// <summary>
    /// Gets the detected formatted regions (URLs, emails, etc.).
    /// </summary>
    internal IReadOnlyList<FormattedRegion> FormattedRegions => _formattedRegions;

    /// <summary>
    /// Gets the number of lines.
    /// </summary>
    public int LineCount
    {
        get
        {
            EnsureLinesValid();
            return _lines.Count;
        }
    }

    #endregion

    #region Constructor

    /// <summary>
    /// Initializes a new instance of the <see cref="TextBox"/> class.
    /// </summary>
    public TextBox()
    {
        // Set IBeam cursor for text input
        Cursor = Jalium.UI.Input.Cursors.IBeam;

        // Subscribe to IME events
        Loaded += OnImeOwnerLoaded;
        Unloaded += OnImeOwnerUnloaded;

        // Subscribe to focus events for IME target management
        AddHandler(GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnGotFocusHandler));
        AddHandler(LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnLostFocusHandler));
    }

    private void OnGotFocusHandler(object sender, KeyboardFocusChangedEventArgs e)
    {
        EnsureImeSubscriptionAttached();
        InputMethod.SetTarget(this);
    }

    private void OnLostFocusHandler(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (InputMethod.CurrentTarget == this)
        {
            InputMethod.SetTarget(null);
        }
    }

    private void OnImeOwnerLoaded(object? sender, RoutedEventArgs e)
    {
        EnsureImeSubscriptionAttached();
    }

    private void EnsureImeSubscriptionAttached()
    {
        _imeSubscription ??= new InputMethodWeakSubscription<TextBox>(
            this,
            static (owner, source, args) => owner.OnImeCompositionStarted(source, args),
            static (owner, source, args) => owner.OnImeCompositionUpdated(source, args),
            static (owner, source, args) => owner.OnImeCompositionEnded(source, args));
        _imeSubscription.Attach();
    }

    private void OnImeOwnerUnloaded(object? sender, RoutedEventArgs e)
    {
        _macWordLayout.Dispose();
        _textWidthCache.Clear();
        ClearMacOSAlignedLayouts();
        _imeSubscription?.Detach();
        if (ReferenceEquals(InputMethod.CurrentTarget, this))
        {
            InputMethod.SetTarget(null);
        }
    }

    private void OnImeCompositionStarted(object? sender, EventArgs e)
    {
        if (InputMethod.CurrentTarget == this)
        {
            OnImeCompositionStart();
        }
    }

    private void OnImeCompositionUpdated(object? sender, CompositionEventArgs e)
    {
        if (InputMethod.CurrentTarget == this)
        {
            OnImeCompositionUpdate(e.Text, e.CursorPosition);
        }
    }

    private void OnImeCompositionEnded(object? sender, CompositionResultEventArgs e)
    {
        if (InputMethod.CurrentTarget == this)
        {
            OnImeCompositionEnd(e.Result);
        }
    }

    #endregion

    #region Abstract Method Implementations

    /// <inheritdoc />
    protected override string GetText() => Text;

    /// <inheritdoc />
    protected override void SetText(string value) => SetCurrentValue(TextProperty, value);

    /// <inheritdoc />
    protected override double GetLineHeight()
    {
        var fontFamily = FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName;
        var fontSize = FontSize;
        var fontMetrics = TextMeasurement.GetFontMetrics(fontFamily, fontSize,
            FontWeight.ToOpenTypeWeight(), FontStyle.ToOpenTypeStyle());
        return fontMetrics.LineHeight + InputEmphasis.Above + InputEmphasis.Below;
    }

    /// <inheritdoc />
    protected override double MeasureTextWidth(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        if (CssInputTextSpacing.For(this).Active)
        {
            using var layout = new TextBlock.EditorLayout(this, text, 1000000, TextWrapping.NoWrap, TextAlignment.Left, ResolveTextForegroundBrush());
            return layout.ExtentWidth;
        }

        var fontFamily = FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName;
        var fontSize = FontSize;
        var fontWeight = FontWeight.ToOpenTypeWeight();
        var fontStyle = FontStyle.ToOpenTypeStyle();
        var fontStretch = FontStretch.ToOpenTypeStretch();

        // Check if font settings changed, invalidate cache if so
        if (_cachedFontFamily != fontFamily ||
            _cachedFontSize != fontSize ||
            _cachedFontWeight != fontWeight ||
            _cachedFontStyle != fontStyle ||
            _cachedFontStretch != fontStretch)
        {
            _textWidthCache.Clear();
            _cachedFontFamily = fontFamily;
            _cachedFontSize = fontSize;
            _cachedFontWeight = fontWeight;
            _cachedFontStyle = fontStyle;
            _cachedFontStretch = fontStretch;
        }

        // Check cache first
        if (_textWidthCache.TryGetValue(text, out var cachedWidth))
            return cachedWidth;

        // Use DirectWrite native measurement via FormattedText
        var formattedText = new FormattedText(text, fontFamily, fontSize)
        {
            FontWeight = fontWeight,
            FontStyle = fontStyle,
            FontStretch = fontStretch
        };

        // Measure using native DirectWrite
        var usedNative = TextMeasurement.MeasureText(formattedText);

        double width;
        if (usedNative && formattedText.IsMeasured)
        {
            // Caret prefixes include the advance of trailing spaces. Trimming
            // them collapses the two sides of a space onto the same hit position.
            width = formattedText.WidthIncludingTrailingWhitespace;
        }
        else
        {
            // Fall back to estimation only when native is unavailable
            width = EstimateTextWidth(text);
        }

        // A scalar width does not need to retain an oversized source string.
        if (2L * text.Length > MaxCachedTextBytes) return width;
        if (_textWidthCache.Keys.Sum(value => 2L * value.Length) + 2L * text.Length > MaxCachedTextBytes)
            _textWidthCache.Clear();

        // Cache the result (with size limit to prevent memory issues)
        if (_textWidthCache.Count >= MaxCacheSize)
        {
            // Simple eviction: clear half the cache
            var keysToRemove = _textWidthCache.Keys.Take(MaxCacheSize / 2).ToList();
            foreach (var key in keysToRemove)
                _textWidthCache.Remove(key);
        }
        _textWidthCache[text] = width;

        return width;
    }

    private double EstimateTextWidth(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        // Use weighted character widths for more accurate estimation
        double width = 0;
        double fontSize = FontSize;

        foreach (char c in text)
        {
            if (c == '\t')
            {
                // Tab is typically 4 spaces
                width += fontSize * 0.6 * 4;
            }
            else if (char.IsWhiteSpace(c))
            {
                // Space
                width += fontSize * 0.3;
            }
            else if (c >= 0x4E00 && c <= 0x9FFF)
            {
                // CJK characters are typically full-width
                width += fontSize;
            }
            else if (c >= 0x3000 && c <= 0x303F)
            {
                // CJK symbols and punctuation
                width += fontSize;
            }
            else if (c >= 0xFF00 && c <= 0xFFEF)
            {
                // Fullwidth forms
                width += fontSize;
            }
            else if (c == 'i' || c == 'l' || c == '|' || c == '!' || c == '.' || c == ',')
            {
                // Narrow characters (must check before general IsLower/IsUpper)
                width += fontSize * 0.3;
            }
            else if (c == 'm' || c == 'w' || c == 'M' || c == 'W')
            {
                // Wide characters (must check before general IsLower/IsUpper)
                width += fontSize * 0.85;
            }
            else if (char.IsUpper(c))
            {
                // Uppercase letters
                width += fontSize * 0.65;
            }
            else if (char.IsLower(c))
            {
                // Lowercase letters
                width += fontSize * 0.55;
            }
            else if (char.IsDigit(c))
            {
                // Digits
                width += fontSize * 0.6;
            }
            else
            {
                // Default width
                width += fontSize * 0.6;
            }
        }

        return width;
    }

    /// <inheritdoc />
    protected override int GetLineCount()
    {
        EnsureLinesValid();
        return _lines.Count;
    }

    /// <inheritdoc />
    protected override (int lineIndex, int columnIndex) GetLineColumnFromCharIndex(int charIndex)
    {
        EnsureLinesValid();
        for (int i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            if (charIndex <= line.StartIndex + line.Length)
            {
                return (i, charIndex - line.StartIndex);
            }
        }

        // At end of text
        if (_lines.Count > 0)
        {
            var lastLine = _lines[_lines.Count - 1];
            return (_lines.Count - 1, lastLine.Length);
        }

        return (0, 0);
    }

    /// <inheritdoc />
    protected override int GetCharIndexFromLineColumn(int lineIndex, int columnIndex)
    {
        EnsureLinesValid();
        if (lineIndex < 0 || lineIndex >= _lines.Count)
            return Text.Length;

        var line = _lines[lineIndex];
        return line.StartIndex + Math.Min(columnIndex, line.Length);
    }

    /// <inheritdoc />
    protected override double GetVerticalScrollExtentHeight(double lineHeight)
    {
        EnsureLinesValid();
        EnsureVisualLineCounts(GetCurrentTextContentWidth(), lineHeight);
        return Math.Max(1, GetTotalVisualLineCount()) * lineHeight;
    }

    /// <inheritdoc />
    protected override double GetVerticalScrollViewportHeight()
    {
        return GetCurrentTextContentHeight();
    }

    protected override double GetHorizontalScrollExtentWidth()
    {
        double width = GetHorizontalScrollViewportWidth();
        if (TextWrapping != TextWrapping.NoWrap) return width;
        if (!OperatingSystem.IsMacOS() || RenderContext.Current is not { IsValid: true, Backend: RenderBackend.Metal or RenderBackend.Software }) return base.GetHorizontalScrollExtentWidth();
        EnsureLinesValid();
        for (int i = 0; i < _lines.Count; ++i)
            width = Math.Max(width, GetMacOSAlignedLayout(GetLineTextInternal(i), GetCurrentTextContentWidth())?.ExtentWidth ?? 0);
        return width + 2;
    }

    protected override double GetHorizontalScrollViewportWidth() => GetCurrentTextContentWidth();

    protected override int GetMacOSWordBoundary(bool right, bool shift, out bool backwardAffinity)
    {
        if (CssInputTextSpacing.For(this).Active)
        {
            EnsureLinesValid();
            var paragraphs = new List<(NativeTextParagraph Paragraph, int Offset)>();
            foreach (var line in _lines)
                GetMacOSAlignedLayout(Text.Substring(line.StartIndex, line.Length), GetCurrentTextContentWidth())?.AddWordParagraphs(paragraphs, line.StartIndex);
            if (NativeTextParagraph.TryNavigateWord(Text, paragraphs, _caretIndex, _selectionStart,
                shift ? 0 : _selectionLength, right, _caretHasBackwardAffinity, out var spaced))
            {
                backwardAffinity = spaced.BackwardAffinity != 0; return (int)spaced.TextPosition;
            }
        }
        if (_macWordLayout.TryNavigate(Text,
            FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName,
            FontSize, FontWeight.ToOpenTypeWeight(), FontStyle.ToOpenTypeStyle(),
            TextWrapping == TextWrapping.NoWrap ? double.PositiveInfinity : Math.Max(1, GetCurrentTextContentWidth()),
            GetLineHeight(), _caretIndex, _selectionStart, shift ? 0 : _selectionLength,
            right, _caretHasBackwardAffinity, out var destination))
        {
            backwardAffinity = destination.BackwardAffinity != 0;
            return (int)destination.TextPosition;
        }
        return base.GetMacOSWordBoundary(right, shift, out backwardAffinity);
    }

    protected override int GetMacOSLineBoundary(bool right, out bool backwardAffinity)
    {
        var (lineIndex, column) = GetLineColumnFromCharIndex(_caretIndex);
        string text = GetLineTextInternal(lineIndex);
        if (GetMacOSAlignedLayout(text, GetCurrentTextContentWidth()) is { } aligned &&
            aligned.Row((uint)Math.Clamp(column, 0, text.Length), _caretHasBackwardAffinity, out var alignedRow))
        {
            backwardAffinity = (right ? alignedRow.RightBackwardAffinity : alignedRow.LeftBackwardAffinity) != 0;
            return GetLineStartIndex(lineIndex) + (int)(right ? alignedRow.RightCaretPosition : alignedRow.LeftCaretPosition);
        }
        if (TextMeasurement.TryGetVisualLineMetrics(text,
            FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName,
            FontSize, FontWeight.ToOpenTypeWeight(), FontStyle.ToOpenTypeStyle(),
            TextWrapping == TextWrapping.NoWrap ? float.PositiveInfinity : (float)Math.Max(1, GetCurrentTextContentWidth()),
            (uint)Math.Clamp(column, 0, text.Length), _caretHasBackwardAffinity, out var row))
        {
            backwardAffinity = (right ? row.RightBackwardAffinity : row.LeftBackwardAffinity) != 0;
            return GetLineStartIndex(lineIndex) + (int)(right ? row.RightCaretPosition : row.LeftCaretPosition);
        }
        return base.GetMacOSLineBoundary(right, out backwardAffinity);
    }

    private (uint position, bool trailing) GetActiveCaretEdge(string text, int column)
    {
        bool trailing = _caretHasBackwardAffinity && column > 0;
        return ((uint)(trailing ? GraphemeClusters.PreviousBoundary(text, column) : column), trailing);
    }

    private double GetCurrentTextContentWidth()
    {
        var border = BorderThickness;
        var padding = Padding;

        double contentWidth = HasContentHost
            ? _textContentSize.Width
            : Math.Max(0, RenderSize.Width - border.Left - border.Right - padding.Left - padding.Right);

        if (contentWidth <= 0 || double.IsNaN(contentWidth) || double.IsInfinity(contentWidth))
        {
            contentWidth = Math.Max(0, ActualWidth - border.Left - border.Right - padding.Left - padding.Right);
        }

        if ((contentWidth <= 0 || double.IsNaN(contentWidth) || double.IsInfinity(contentWidth))
            && _cachedWrapWidth > 0
            && !double.IsNaN(_cachedWrapWidth)
            && !double.IsInfinity(_cachedWrapWidth))
        {
            contentWidth = _cachedWrapWidth;
        }

        return Math.Max(0, contentWidth);
    }

    private double GetCurrentTextContentHeight()
    {
        var border = BorderThickness;
        var padding = Padding;

        double contentHeight = Math.Max(0, RenderSize.Height - border.Top - border.Bottom - padding.Top - padding.Bottom);

        if (contentHeight <= 0 || double.IsNaN(contentHeight) || double.IsInfinity(contentHeight))
        {
            contentHeight = Math.Max(0, ActualHeight - border.Top - border.Bottom - padding.Top - padding.Bottom);
        }

        if ((contentHeight <= 0 || double.IsNaN(contentHeight) || double.IsInfinity(contentHeight))
            && _textContentSize.Height > 0
            && !double.IsNaN(_textContentSize.Height)
            && !double.IsInfinity(_textContentSize.Height))
        {
            contentHeight = _textContentSize.Height;
        }

        return Math.Max(0, contentHeight);
    }

    /// <summary>
    /// Wrap-aware caret visibility. The base class computes the caret's x as
    /// <c>GetCharacterXInLine(lineText, column)</c> — a single-line layout —
    /// and then adjusts <see cref="TextBoxBase._horizontalOffset"/> so that x
    /// fits inside the visible content width. On a wrapped paragraph that x
    /// can be the end-of-paragraph position of a 400-character run rendered
    /// as a single line (thousands of pixels), which snaps horizontalOffset
    /// way past the content and scrolls every glyph off-screen — the user
    /// reports "一选择就往右滚动视图,文字全没了".
    ///
    /// When <see cref="TextWrapping"/> is anything other than NoWrap the
    /// paragraph never overflows horizontally, so horizontalOffset must stay
    /// at 0. We only need vertical scrolling, and it has to be wrap-aware
    /// too — walk the cumulative visual-row offset to the caret's logical
    /// line, then query its shaped glyph edge. The same glyph query is needed
    /// for NoWrap: a logical prefix width is not the caret x in RTL text.
    /// </summary>
    protected override void EnsureCaretVisible()
    {
        bool wraps = TextWrapping != TextWrapping.NoWrap;
        if (wraps) _horizontalOffset = 0;

        var viewport = GetTextViewportRect();
        var lineHeight = Math.Round(GetLineHeight());
        double contentWidth = viewport.Width;
        double contentHeight = viewport.Height;

        if (contentWidth <= 0 || contentHeight <= 0)
        {
            _horizontalOffset = 0;
            _verticalOffset = Math.Max(0, Math.Round(_verticalOffset));
            return;
        }

        EnsureLinesValid();
        EnsureVisualLineCounts(contentWidth, lineHeight);

        var (lineIndex, columnIndex) = GetLineColumnFromCharIndex(_caretIndex);
        if (lineIndex < 0) lineIndex = 0;
        if (columnIndex < 0) columnIndex = 0;

        var lineText = GetLineTextInternal(lineIndex);
        var clampedColumn = Math.Clamp(columnIndex, 0, lineText.Length);

        var caretEdge = GetActiveCaretEdge(lineText, clampedColumn);

        double logicalTop = GetVisualRowsBeforeLogicalLine(lineIndex) * lineHeight;
        double caretTop = logicalTop + InputEmphasis.Above;
        double caretHeight = lineHeight;
        var aligned = GetMacOSAlignedLayout(lineText, contentWidth);
        double alignmentOffset = aligned is null ? GetFallbackLineAlignmentOffset(lineText, contentWidth, _lineVisualCounts[lineIndex]) : 0;
        double caretX = alignmentOffset + GetCharacterXInLine(lineText, clampedColumn);

        if (aligned is not null && aligned.Caret(caretEdge.position, caretEdge.trailing, out var alignedHit))
        {
            caretX = alignedHit.CaretX; caretTop = logicalTop + InputBodyY(alignedHit.CaretY, alignedHit.CaretHeight);
            if (alignedHit.CaretHeight > 0) caretHeight = alignedHit.CaretHeight;
        }
        else if (lineText.Length > 0)
        {
            var fontFamily = FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName;
            var fontSize = FontSize;
            var fontWeight = FontWeight.ToOpenTypeWeight();
            var fontStyle = FontStyle.ToOpenTypeStyle();

            if (TextMeasurement.HitTestTextPositionWrapped(
                    lineText, fontFamily, fontSize, fontWeight, fontStyle,
                    wraps ? (float)contentWidth : float.PositiveInfinity, caretEdge.position, caretEdge.trailing, out var hit))
            {
                caretX = alignmentOffset + hit.CaretX;
                caretTop = logicalTop + InputBodyY(hit.CaretY, hit.CaretHeight);
                if (hit.CaretHeight > 0) caretHeight = hit.CaretHeight;
            }
        }

        if (contentHeight >= caretHeight)
        {
            if (caretTop < _verticalOffset)
                _verticalOffset = caretTop;
            else if (caretTop + caretHeight > _verticalOffset + contentHeight)
                _verticalOffset = caretTop + caretHeight - contentHeight;
        }
        else
        {
            _verticalOffset = 0;
        }

        if (!wraps)
        {
            // Reserve room to scroll past the last glyph only when the line overflows.
            double overflow = Math.Max(caretX, aligned?.ExtentWidth ?? MeasureTextWidth(lineText)) - contentWidth;
            double maximum = Math.Round(overflow) > 0 ? Math.Ceiling(overflow) + 2 : 0;
            caretX = Math.Round(caretX);
            if (caretX < _horizontalOffset) _horizontalOffset = caretX;
            else if (caretX > _horizontalOffset + contentWidth - 2)
                _horizontalOffset = caretX - contentWidth + 2;
            _horizontalOffset = Math.Round(Math.Clamp(_horizontalOffset, 0, maximum));
        }
        else _horizontalOffset = 0;
        _verticalOffset = Math.Round(Math.Max(0, _verticalOffset));
    }

    /// <summary>
    /// Keeps a mouse hit on the preceding row at a shared soft-wrap insertion offset.
    /// </summary>
    protected override bool GetCaretBackwardAffinityFromPosition(Point position, int index)
    {
        if (TextWrapping == TextWrapping.NoWrap || index <= 0 || index > Text.Length) return false;
        Rect leading = GetRectFromCharacterIndex(index);
        Rect trailing = GetRectFromCharacterIndex(GraphemeClusters.PreviousBoundary(Text, index), true);
        return leading.Y > trailing.Y && position.Y < leading.Y;
    }

    /// <summary>Maps a mouse point through the same wrapped layout used to draw text.</summary>
    protected override int GetCaretIndexFromPosition(Point position)
    {
        var border = BorderThickness;
        var padding = Padding;
        var lineHeight = Math.Round(GetLineHeight());
        if (FontSize <= 0 || lineHeight <= 0) return 0;

        // Mouse event positions come from e.GetPosition(this) which is
        // relative to the TextBox itself. Use the actual template renderer's
        // origin, which can differ from the control's border and padding.
        var viewport = GetTextViewportRect();
        var contentX = position.X - viewport.X + Math.Round(_horizontalOffset);
        var contentY = position.Y - viewport.Y + Math.Round(_verticalOffset);

        // The wrap width used during rendering is the content-area width.
        // In PART_ContentHost mode that's the size the host was arranged to
        // (stored in _textContentSize); in direct mode we derive it the same
        // way OnRender does — RenderSize minus chrome. Using ActualWidth
        // unconditionally (as an earlier revision did) overshoots in
        // content-host mode, and if it happens to be 0 during first layout
        // the hit-test degenerates, yanking _horizontalOffset off-screen.
        double contentWidth = viewport.Width;
        if (contentWidth <= 0) contentWidth = Math.Max(0, ActualWidth - border.Left - border.Right - padding.Left - padding.Right);

        EnsureLinesValid();
        EnsureVisualLineCounts(contentWidth, lineHeight);

        // Mirror the render-side VerticalContentAlignment shift so clicks in
        // the empty space above vertically-centered text still map to the
        // first visible row rather than a non-existent row above the glyphs.
        double contentHeightForShift = viewport.Height;
        if (contentHeightForShift <= 0)
            contentHeightForShift = Math.Max(0, ActualHeight - border.Top - border.Bottom - padding.Top - padding.Bottom);
        var verticalContentShift = ComputeVerticalContentOffset(contentWidth, contentHeightForShift, lineHeight);
        contentY -= verticalContentShift;

        if (_lines.Count == 0)
            return 0;

        // Walk cumulative visual heights to find the logical line that owns
        // contentY. Past the last line, clamp to the last one (targetLineTopY
        // ends up pointing at that last line's top, not past it).
        int targetLineIndex = 0;
        double targetLineTopY = 0;
        double accumulatedY = 0;
        for (int i = 0; i < _lines.Count; i++)
        {
            int visualRows = i < _lineVisualCounts.Count ? _lineVisualCounts[i] : 1;
            if (visualRows < 1) visualRows = 1;
            double blockHeight = visualRows * lineHeight;

            targetLineIndex = i;
            targetLineTopY = accumulatedY;
            if (contentY < accumulatedY + blockHeight)
                break;
            accumulatedY += blockHeight;
        }

        var targetLine = _lines[targetLineIndex];
        if (targetLine.Length == 0)
            return targetLine.StartIndex;

        var lineText = Text.Substring(targetLine.StartIndex, targetLine.Length);
        var localY = (float)Math.Max(0, contentY - targetLineTopY);

        var fontFamily = FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName;
        var fontSize = FontSize;
        var fontWeight = FontWeight.ToOpenTypeWeight();
        var fontStyle = FontStyle.ToOpenTypeStyle();

        // Use the wrap-aware hit-test. When the current TextWrapping is
        // NoWrap the render path passes MaxTextWidth=infinity, so mirror that
        // here: pass a very large maxWidth so DirectWrite doesn't wrap during
        // the hit-test either, keeping hit-test and glyph positions aligned.
        float hitMaxWidth = TextWrapping == TextWrapping.NoWrap
            ? float.PositiveInfinity
            : (float)Math.Max(1, contentWidth);

        // Row-boundary tolerance: DirectWrite assigns every pixel strictly by
        // line pitch (ascent+descent+lineGap). When the user clicks the
        // visual "bottom" of a wrapped line — below the glyphs, inside the
        // lineGap — DirectWrite technically lands that point in the NEXT
        // row's top band (row boundary - 0 to +lineGap/2), which feels like
        // the caret jumped a whole row down. Nudge pointY upward by half the
        // line pitch minus the font em-height so that clicks in that gap
        // still resolve to the intended row. In practice ~2 px for 12pt UI.
        float nudge = 0f;
        if (TextWrapping != TextWrapping.NoWrap)
        {
            double lineGapApprox = Math.Max(0, InputEmphasis.NaturalHeight - fontSize);
            nudge = (float)Math.Min(lineGapApprox * 0.5, 3.0);
        }
        float hitPointY = (float)Math.Max(0, InputNativeY(lineText, contentWidth, localY) - nudge);

        var aligned = GetMacOSAlignedLayout(lineText, contentWidth);
        if (aligned is null)
            contentX -= GetFallbackLineAlignmentOffset(lineText, contentWidth, _lineVisualCounts[targetLineIndex]);
        TextHitTestResult hit;
        if (aligned is not null ? aligned.Hit((float)contentX, hitPointY, out hit) : TextMeasurement.HitTestPointWrapped(
                lineText, fontFamily, fontSize, fontWeight, fontStyle,
                hitMaxWidth, (float)contentX, hitPointY, out hit))
        {
            int column = (int)hit.TextPosition;
            if (hit.IsTrailingHit != 0)
                column = GraphemeClusters.NextBoundary(lineText, column);
            return targetLine.StartIndex + Math.Clamp(column, 0, targetLine.Length);
        }

        return targetLine.StartIndex + GetMeasuredColumnFromX(lineText, contentX);
    }

    /// <inheritdoc />
    protected override string GetLineTextInternal(int lineIndex)
    {
        EnsureLinesValid();
        if (lineIndex < 0 || lineIndex >= _lines.Count)
            return string.Empty;

        var line = _lines[lineIndex];
        return Text.Substring(line.StartIndex, line.Length);
    }

    /// <inheritdoc />
    protected override int GetLineStartIndex(int lineIndex)
    {
        EnsureLinesValid();
        if (lineIndex < 0 || lineIndex >= _lines.Count)
            return 0;

        return _lines[lineIndex].StartIndex;
    }

    /// <inheritdoc />
    protected override int GetLineLengthInternal(int lineIndex)
    {
        EnsureLinesValid();
        if (lineIndex < 0 || lineIndex >= _lines.Count)
            return 0;

        return _lines[lineIndex].Length;
    }

    #endregion

    #region Public Methods

    /// <summary>Selects a range of text.</summary>
    public void Select(int start, int length) => SelectCore(start, length);

    /// <summary>
    /// Gets the text of a specific line.
    /// </summary>
    public string GetLineText(int lineIndex) => GetLineTextInternal(lineIndex);

    /// <summary>
    /// Gets the length of a specific line.
    /// </summary>
    public int GetLineLength(int lineIndex) => GetLineLengthInternal(lineIndex);

    /// <summary>
    /// Gets the character index at the beginning of a line.
    /// </summary>
    public int GetCharacterIndexFromLineIndex(int lineIndex) => GetLineStartIndex(lineIndex);

    /// <summary>
    /// Gets the line index containing the specified character index.
    /// </summary>
    public int GetLineIndexFromCharacterIndex(int charIndex)
    {
        var (lineIndex, _) = GetLineColumnFromCharIndex(charIndex);
        return lineIndex;
    }

    /// <summary>
    /// Scrolls to a specific line.
    /// </summary>
    public void ScrollToLine(int lineIndex)
    {
        EnsureLinesValid();
        if (lineIndex < 0 || lineIndex >= _lines.Count)
            return;

        // Round line height for consistent scrolling
        var lineHeight = Math.Round(GetLineHeight());
        if (TextWrapping != TextWrapping.NoWrap)
        {
            EnsureVisualLineCounts(GetCurrentTextContentWidth(), lineHeight);
            VerticalOffsetCore = GetVisualRowsBeforeLogicalLine(lineIndex) * lineHeight;
        }
        else
        {
            VerticalOffsetCore = lineIndex * lineHeight;
        }
    }

    /// <summary>Returns the character index nearest to a point in control coordinates.</summary>
    public int GetCharacterIndexFromPoint(Point point, bool snapToText)
    {
        var viewport = GetTextViewportRect();
        if (!snapToText && !viewport.Contains(point))
            return -1;

        var index = Math.Clamp(GetCaretIndexFromPosition(point), 0, Text.Length);
        if (!snapToText && !IsPointOverCharacter(point, index) && !IsPointOverCharacter(point, index - 1))
            return -1;

        return index;
    }

    private bool IsPointOverCharacter(Point point, int charIndex)
    {
        if ((uint)charIndex >= (uint)Text.Length || Text[charIndex] is '\r' or '\n')
            return false;

        var leading = GetRectFromCharacterIndex(charIndex, trailingEdge: false);
        var trailing = GetRectFromCharacterIndex(charIndex, trailingEdge: true);
        var left = Math.Min(leading.X, trailing.X);
        var right = Math.Max(leading.X, trailing.X);
        var top = Math.Min(leading.Y, trailing.Y);
        var bottom = Math.Max(leading.Bottom, trailing.Bottom);
        if (right <= left || bottom <= top)
            return false;

        return new Rect(left - 0.5, top, right - left + 1, bottom - top).Contains(point);
    }

    /// <summary>Returns the first logical text line visible in the viewport.</summary>
    public int GetFirstVisibleLineIndex()
    {
        EnsureLinesValid();
        if (_lines.Count == 0)
            return -1;

        var lineHeight = Math.Max(1, Math.Round(GetLineHeight()));
        EnsureVisualLineCounts(GetCurrentTextContentWidth(), lineHeight);
        return GetLogicalLineForVisualRow(Math.Max(0, (int)Math.Floor(_verticalOffset / lineHeight)));
    }

    /// <summary>Returns the last logical text line visible in the viewport.</summary>
    public int GetLastVisibleLineIndex()
    {
        EnsureLinesValid();
        if (_lines.Count == 0)
            return -1;

        var lineHeight = Math.Max(1, Math.Round(GetLineHeight()));
        EnsureVisualLineCounts(GetCurrentTextContentWidth(), lineHeight);
        var viewportBottom = _verticalOffset + Math.Max(0, GetCurrentTextContentHeight());
        var lastVisibleY = viewportBottom > _verticalOffset
            ? Math.BitDecrement(viewportBottom)
            : viewportBottom;
        var lastRow = Math.Max(0, (int)Math.Floor(lastVisibleY / lineHeight));
        return GetLogicalLineForVisualRow(lastRow);
    }

    /// <summary>Returns the caret rectangle at a character index.</summary>
    public Rect GetRectFromCharacterIndex(int charIndex) =>
        GetRectFromCharacterIndex(charIndex, trailingEdge: false);

    /// <summary>Returns the leading or trailing caret rectangle at a character index.</summary>
    public Rect GetRectFromCharacterIndex(int charIndex, bool trailingEdge)
    {
        if (charIndex < 0 || charIndex > Text.Length)
            throw new ArgumentOutOfRangeException(nameof(charIndex));

        EnsureLinesValid();
        var viewport = GetTextViewportRect();
        var lineHeight = Math.Max(1, Math.Round(GetLineHeight()));
        EnsureVisualLineCounts(Math.Max(0, viewport.Width), lineHeight);

        var (lineIndex, columnIndex) = GetLineColumnFromCharIndex(charIndex);
        var lineText = GetLineTextInternal(lineIndex);
        columnIndex = Math.Clamp(columnIndex, 0, lineText.Length);
        var x = viewport.X - Math.Round(_horizontalOffset);
        var y = viewport.Y + ComputeVerticalContentOffset(viewport.Width, viewport.Height, lineHeight) +
            GetVisualRowsBeforeLogicalLine(lineIndex) * lineHeight - Math.Round(_verticalOffset);
        var height = lineHeight;

        var aligned = GetMacOSAlignedLayout(lineText, viewport.Width);
        if (aligned is null)
            x += GetFallbackLineAlignmentOffset(lineText, viewport.Width, _lineVisualCounts[lineIndex]);
        TextHitTestResult hit;
        if (aligned is not null ? aligned.Caret((uint)columnIndex, trailingEdge, out hit) : lineText.Length > 0 && TextMeasurement.HitTestTextPositionWrapped(
                lineText,
                FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName,
                FontSize,
                FontWeight.ToOpenTypeWeight(),
                FontStyle.ToOpenTypeStyle(),
                TextWrapping == TextWrapping.NoWrap ? float.PositiveInfinity : (float)Math.Max(1, viewport.Width),
                (uint)columnIndex,
                trailingEdge,
                out hit))
        {
            x += hit.CaretX;
            y += InputBodyY(hit.CaretY, hit.CaretHeight);
            if (hit.CaretHeight > 0)
                height = hit.CaretHeight;
        }
        else
        {
            x += GetCharacterXInLine(lineText, trailingEdge ? GraphemeClusters.NextBoundary(lineText, columnIndex) : columnIndex);
            y += InputEmphasis.Above;
            if (InputEmphasis.Active) height = InputEmphasis.NaturalHeight;
        }

        return new Rect(Math.Round(x), Math.Round(y), 0, Math.Max(1, Math.Round(height)));
    }

    /// <summary>Returns the next spelling-error start in the requested direction.</summary>
    public int GetNextSpellingErrorCharacterIndex(int charIndex, Documents.LogicalDirection direction)
    {
        if (charIndex < 0 || charIndex > Text.Length)
            throw new ArgumentOutOfRangeException(nameof(charIndex));

        return direction == Documents.LogicalDirection.Forward
            ? _spellingErrors.Where(error => error.StartIndex >= charIndex)
                .OrderBy(error => error.StartIndex).Select(error => error.StartIndex).FirstOrDefault(-1)
            : _spellingErrors.Where(error => error.StartIndex < charIndex)
                .OrderByDescending(error => error.StartIndex).Select(error => error.StartIndex).FirstOrDefault(-1);
    }

    /// <summary>Gets the spelling error containing a character index.</summary>
    public SpellingError? GetSpellingError(int charIndex) => GetSpellingErrorAtPosition(charIndex);

    /// <summary>Gets the start index of the spelling error containing a character index.</summary>
    public int GetSpellingErrorStart(int charIndex) => GetSpellingError(charIndex)?.StartIndex ?? -1;

    /// <summary>Gets the length of the spelling error containing a character index.</summary>
    public int GetSpellingErrorLength(int charIndex) => GetSpellingError(charIndex)?.Length ?? 0;

    /// <summary>Indicates whether the Text property should be serialized.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public bool ShouldSerializeText(XamlDesignerSerializationManager manager)
    {
        return manager.XmlWriter is null;
    }

    void IAddChild.AddChild(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is string text)
        {
            ((IAddChild)this).AddText(text);
            return;
        }

        throw new ArgumentException("TextBox accepts text content only.", nameof(value));
    }

    void IAddChild.AddText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Text += text;
    }

    private int GetLogicalLineForVisualRow(int visualRow)
    {
        var row = 0;
        for (var lineIndex = 0; lineIndex < _lines.Count; lineIndex++)
        {
            var count = lineIndex < _lineVisualCounts.Count ? Math.Max(1, _lineVisualCounts[lineIndex]) : 1;
            if (visualRow < row + count)
                return lineIndex;
            row += count;
        }

        return _lines.Count - 1;
    }

    private Rect GetTextViewportRect()
    {
        var border = BorderThickness;
        var padding = Padding;
        var width = HasContentHost
            ? Math.Max(0, _textContentSize.Width)
            : Math.Max(0, Math.Round(RenderSize.Width - border.Left - border.Right - padding.Left - padding.Right));
        var height = HasContentHost
            ? Math.Max(0, _textContentSize.Height)
            : Math.Max(0, Math.Round(RenderSize.Height - border.Top - border.Bottom - padding.Top - padding.Bottom));
        Point origin = GetTextContentOrigin();
        if (!HasContentHost) origin = new Point(Math.Round(origin.X), Math.Round(origin.Y));
        return new Rect(origin.X, origin.Y, width, height);
    }

    private double GetFallbackLineAlignmentOffset(string lineText, double viewportWidth, int visualRows)
    {
        // Single visual rows can be aligned by shifting their origin.
        if (visualRows > 1)
            return 0;

        var alignment = CssFlowProperties.NativeLineTextAlignment(this, TextAlignmentProperty, isLast: true);
        if (alignment is not (TextAlignment.Center or TextAlignment.Right))
            return 0;

        double remainingWidth = Math.Max(0, viewportWidth - MeasureTextWidth(lineText));
        return alignment == TextAlignment.Center ? remainingWidth / 2 : remainingWidth;
    }

    /// <summary>
    /// Clears all text.
    /// </summary>
    public void Clear()
    {
        Text = string.Empty;
        _caretIndex = 0;
        _selectionStart = 0;
        _selectionLength = 0;
    }

    #endregion

    #region Line Management

    private void EnsureLinesValid()
    {
        if (!_linesDirty)
            return;

        _lines.Clear();
        _lineVisualCounts.Clear();
        _cachedWrapWidth = double.NaN;
        var text = Text;

        if (string.IsNullOrEmpty(text))
        {
            _lines.Add(new TextLine(0, 0));
            _linesDirty = false;
            return;
        }

        var lineStart = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                _lines.Add(new TextLine(lineStart, i - lineStart));
                lineStart = i + 1;
            }
            else if (text[i] == '\r')
            {
                var length = i - lineStart;
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    _lines.Add(new TextLine(lineStart, length));
                    i++;
                    lineStart = i + 1;
                }
                else
                {
                    _lines.Add(new TextLine(lineStart, length));
                    lineStart = i + 1;
                }
            }
        }

        // Add last line
        _lines.Add(new TextLine(lineStart, text.Length - lineStart));
        _linesDirty = false;
    }

    /// <summary>
    /// Computes how many visual rows each logical line (as split by \n) actually
    /// occupies when the current <see cref="TextWrapping"/> is applied at the
    /// given wrap width. Results are cached until wrap width, wrap mode, or
    /// font metrics change. Without this, each logical line is assumed to be
    /// exactly one row tall, so a long wrap-enabled line gets DirectWrite to
    /// wrap its glyphs into multiple rows but the next logical line is drawn
    /// at y = index * lineHeight and paints over those extra wrapped rows.
    /// </summary>
    private void EnsureVisualLineCounts(double wrapWidth, double lineHeight)
    {
        EnsureLinesValid();

        var wrapMode = TextWrapping;
        var fontFamily = FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName;
        var fontSize = FontSize;
        var fontWeight = FontWeight.ToOpenTypeWeight();
        var fontStyle = FontStyle.ToOpenTypeStyle();

        if (_lineVisualCounts.Count == _lines.Count
            && _cachedWrapWidth == wrapWidth
            && _cachedWrapMode == wrapMode
            && _cachedVisualLineHeight == lineHeight
            && string.Equals(_cachedVisualFontFamily, fontFamily, StringComparison.Ordinal)
            && _cachedVisualFontSize == fontSize
            && _cachedVisualFontWeight == fontWeight
            && _cachedVisualFontStyle == fontStyle
            && _cachedVisualFontEpoch == TextMeasurement.FontCacheEpoch
            && _cachedVisualSpacing == CssInputTextSpacing.For(this))
        {
            return;
        }

        _lineVisualCounts.Clear();
        _cachedWrapWidth = wrapWidth;
        _cachedWrapMode = wrapMode;
        _cachedVisualLineHeight = lineHeight;
        _cachedVisualFontFamily = fontFamily;
        _cachedVisualFontSize = fontSize;
        _cachedVisualFontWeight = fontWeight;
        _cachedVisualFontStyle = fontStyle;
        _cachedVisualFontEpoch = TextMeasurement.FontCacheEpoch;
        _cachedVisualSpacing = CssInputTextSpacing.For(this);

        var text = Text;
        bool canWrap = wrapMode != TextWrapping.NoWrap && wrapWidth > 0 && !double.IsInfinity(wrapWidth);

        for (int i = 0; i < _lines.Count; i++)
        {
            int count = 1;
            var line = _lines[i];
            if (canWrap && line.Length > 0)
            {
                var lineText = text.Substring(line.StartIndex, line.Length);
                // Always ask DirectWrite: a managed-width short-circuit
                // ("if lineWidth > wrapWidth") can disagree with the real
                // DirectWrite layout at the edge (trailing whitespace, wide
                // CJK characters, kerning) and would mark a paragraph as
                // 1-row when the renderer actually wraps to 2, making the
                // next logical line paint over the wrapped tail.
                var ft = new FormattedText(lineText, fontFamily, fontSize)
                {
                    MaxTextWidth = wrapWidth,
                    MaxTextHeight = double.MaxValue,
                    FontWeight = fontWeight,
                    FontStyle = fontStyle,
                };
                if (GetMacOSAlignedLayout(lineText, wrapWidth)?.ManagedRowCount is { } managedRows)
                {
                    count = managedRows;
                }
                else if (TextMeasurement.MeasureText(ft) && ft.LineCount > 0)
                {
                    count = ft.LineCount;
                }
                else
                {
                    // Fallback: approximate with managed width measurement.
                    var lineWidth = MeasureTextWidth(lineText);
                    if (lineWidth > wrapWidth)
                        count = Math.Max(2, (int)Math.Ceiling(lineWidth / wrapWidth));
                }
            }
            _lineVisualCounts.Add(count);
        }
    }

    /// <summary>
    /// Returns the total visual-row count across all logical lines (including
    /// wrapping). Call <see cref="EnsureVisualLineCounts"/> first to populate.
    /// </summary>
    private int GetTotalVisualLineCount()
    {
        int total = 0;
        for (int i = 0; i < _lineVisualCounts.Count; i++)
            total += _lineVisualCounts[i];
        return total == 0 ? Math.Max(1, _lines.Count) : total;
    }

    /// <summary>
    /// Returns how many visual rows precede the given logical line (the sum
    /// of visual-row counts for lines [0..logicalLineIndex)). Used by caret /
    /// selection / IME overlay code so their y-coordinate tracks wrapping in
    /// earlier paragraphs. Call <see cref="EnsureVisualLineCounts"/> first.
    /// </summary>
    private int GetVisualRowsBeforeLogicalLine(int logicalLineIndex)
    {
        int sum = 0;
        int limit = Math.Min(logicalLineIndex, _lineVisualCounts.Count);
        for (int i = 0; i < limit; i++)
            sum += _lineVisualCounts[i];
        return sum;
    }

    /// <summary>
    /// Returns how far the rendered text should be nudged downward inside the
    /// content area so it honors <see cref="Control.VerticalContentAlignment"/>.
    /// Returns 0 when the alignment is Top/Stretch or the text already fills
    /// the content area (scrolling / multi-line cases must start at the top so
    /// the ScrollViewer above this control can expose subsequent rows). Used
    /// by both the render path and mouse-to-caret hit-testing so clicks land
    /// on the glyph that is actually painted.
    /// </summary>
    private double ComputeVerticalContentOffset(double contentWidth, double contentHeight, double lineHeight)
    {
        var alignment = VerticalContentAlignment;
        if (alignment == VerticalAlignment.Top || alignment == VerticalAlignment.Stretch)
            return 0;
        if (contentHeight <= 0 || lineHeight <= 0)
            return 0;

        EnsureLinesValid();
        EnsureVisualLineCounts(Math.Max(0, contentWidth), lineHeight);
        double totalTextHeight = Math.Max(1, GetTotalVisualLineCount()) * lineHeight;
        if (totalTextHeight >= contentHeight)
            return 0;

        var slack = contentHeight - totalTextHeight;
        return alignment == VerticalAlignment.Center
            ? Math.Floor(slack / 2)
            : Math.Floor(slack);
    }

    #endregion

    #region Layout

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        UpdateDefaultStyle();
        // If using template, delegate to base class which handles template root
        // The TextBoxContentHost will call MeasureTextContent for the text area
        if (Template != null)
        {
            return ApplyLineLimits(base.MeasureOverride(availableSize), availableSize);
        }

        // Direct rendering mode - calculate size based on content
        var padding = Padding;
        var border = BorderThickness;
        // Round line height for consistent layout
        var lineHeight = Math.Round(GetLineHeight());

        EnsureLinesValid();
        var wrapWidth = Math.Max(0, availableSize.Width - padding.Left - padding.Right - border.Left - border.Right);
        EnsureVisualLineCounts(wrapWidth, lineHeight);

        double textHeight;
        if (AcceptsReturn)
        {
            // Multi-line: height based on total visual rows (logical lines +
            // any extra rows produced by wrapping). Without the wrap-aware
            // count, wrapped content of one logical line bleeds into the row
            // of the next logical line and paints on top of it.
            textHeight = Math.Max(1, GetTotalVisualLineCount()) * lineHeight;
        }
        else
        {
            // Single-line
            textHeight = lineHeight;
        }

        // Add padding and border
        var desiredHeight = textHeight + padding.Top + padding.Bottom + border.Top + border.Bottom;

        // Minimum size
        var minHeight = lineHeight + padding.Top + padding.Bottom + border.Top + border.Bottom;
        desiredHeight = Math.Max(desiredHeight, minHeight);

        var desiredWidth = double.IsPositiveInfinity(availableSize.Width)
            ? Math.Max(120.0, padding.Left + padding.Right + border.Left + border.Right)
            : availableSize.Width;

        return ApplyLineLimits(
            new Size(desiredWidth, double.IsPositiveInfinity(availableSize.Height) ? desiredHeight : Math.Min(desiredHeight, availableSize.Height)),
            availableSize);
    }

    /// <summary>
    /// Constrains a measured size so the control honors <see cref="MinLines"/> and
    /// <see cref="MaxLines"/>. The limits are expressed in whole text lines and
    /// converted to a pixel height using the current line height plus the
    /// control's border and padding. They are skipped when an explicit
    /// <see cref="FrameworkElement.Height"/> is set, since that height wins
    /// — matching WPF's <c>TextBoxBase</c> behavior.
    /// </summary>
    private Size ApplyLineLimits(Size measured, Size availableSize)
    {
        if (!double.IsNaN(Height))
            return measured;

        int minLines = Math.Max(1, MinLines);
        int maxLines = Math.Max(minLines, MaxLines);

        // Fast path: the default open-ended range imposes no constraint.
        if (minLines == 1 && maxLines == int.MaxValue)
            return measured;

        var border = BorderThickness;
        var padding = Padding;
        double lineHeight = Math.Round(GetLineHeight());
        double chrome = border.Top + border.Bottom + padding.Top + padding.Bottom;

        double minHeight = minLines * lineHeight + chrome;
        // maxLines may be int.MaxValue; promote to double before multiplying so
        // the product never overflows the integer domain.
        double maxHeight = (double)maxLines * lineHeight + chrome;

        double height = Math.Clamp(measured.Height, minHeight, maxHeight);
        return new Size(measured.Width, height);
    }

    /// <inheritdoc />
    internal override Size MeasureTextContent(Size availableSize)
    {
        EnsureLinesValid();

        var lineHeight = Math.Round(GetLineHeight());

        // Pick the wrap width the renderer will actually use at Arrange time.
        // If the measure pass gave us Infinity (e.g. ScrollViewer's overflow
        // pass, a stack-panel, or any measure-with-unbounded-width caller),
        // wrap-counting against Infinity reports the paragraph as "1 row"
        // (canWrap=false) and DesiredSize.Height under-reports the real
        // wrapped height — the enclosing ScrollViewer's extent ends up short
        // and the user can't scroll past the first N pre-wrap rows. Fall
        // back to the last arranged width so Measure and Draw wrap to the
        // same width.
        double wrapWidth = availableSize.Width;
        if (double.IsInfinity(wrapWidth) || double.IsNaN(wrapWidth) || wrapWidth <= 0)
        {
            if (_textContentSize.Width > 0)
                wrapWidth = _textContentSize.Width;
        }

        EnsureVisualLineCounts(wrapWidth, lineHeight);

        double textHeight;
        if (AcceptsReturn)
        {
            textHeight = Math.Max(1, GetTotalVisualLineCount()) * lineHeight;
        }
        else
        {
            textHeight = lineHeight;
        }

        // Return the TRUE desired height, even when it exceeds availableSize.
        // Clamping here would tell the enclosing ScrollViewer that the content
        // fits in the viewport, so its extent would equal the viewport height
        // and the vertical scrollbar would never expose the rows past the
        // first page — exactly the "can only scroll partway" symptom users
        // see on long readme / wrapped text. ScrollViewer is responsible for
        // clipping; our job is to report the full content size.
        //
        // An unbounded NoWrap measure asks for the text's intrinsic width.
        // Returning the last arranged viewport pins SizeToContent to an old
        // maximized/expanded width and also hides the true horizontal extent.
        // Wrapped height still uses the arranged wrap width above.
        double desiredWidth = double.IsPositiveInfinity(availableSize.Width) && TextWrapping == TextWrapping.NoWrap
            ? base.GetHorizontalScrollExtentWidth()
            : (double.IsInfinity(availableSize.Width) || double.IsNaN(availableSize.Width) || availableSize.Width <= 0)
                ? (wrapWidth > 0 ? wrapWidth : 0)
                : availableSize.Width;
        return new Size(desiredWidth, textHeight);
    }

    #endregion

    #region Rendering

    /// <inheritdoc />
    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        // If using content host, text rendering is handled by TextBoxContentHost
        if (HasContentHost)
            return;

        // Direct rendering mode
        var dc = drawingContext;

        var border = BorderThickness;
        var padding = Padding;
        var bounds = new Rect(0, 0, RenderSize.Width, RenderSize.Height);
        var lineHeight = Math.Round(GetLineHeight());

        EnsureLinesValid();

        // Draw background and border (no template = direct rendering)
        var cornerRadius = CornerRadius;
        var strokeThickness = border.Left;
        var borderRect = ControlRenderGeometry.GetStrokeAlignedRect(bounds, strokeThickness);
        var borderRadius = ControlRenderGeometry.GetStrokeAlignedCornerRadius(cornerRadius, strokeThickness);
        if (Background != null)
        {
            if (!CssBackgroundPainter.TryDraw(this, BackgroundProperty, Background, dc,
                    bounds, CssBackgroundPainter.CircularRadii(cornerRadius), border, padding,
                    brush => dc.DrawRoundedRectangle(brush, null, bounds, cornerRadius)))
                dc.DrawRoundedRectangle(Background, null, borderRect, borderRadius);
        }

        if (CssBorderPaintProperties.Get(this) is null && BorderBrush != null && strokeThickness > 0)
        {
            var borderPen = new Pen(BorderBrush, strokeThickness);
            dc.DrawRoundedRectangle(null, borderPen, borderRect, borderRadius);
        }

        // Render text content
        RenderTextContentCore(dc, GetTextViewportRect(), lineHeight);

        // Focus indicator is painted by FocusVisualManager into the adorner layer.
    }

    /// <inheritdoc />
    protected override void OnPostRender(DrawingContext drawingContext)
    {
        base.OnPostRender(drawingContext);
        if (!HasContentHost)
            CssBorderAdornment.Draw(this, drawingContext, ref _cssBorderPainter);
    }

    /// <inheritdoc />
    internal override void RenderTextContent(DrawingContext drawingContext)
    {
        var dc = drawingContext;

        EnsureLinesValid();

        var lineHeight = Math.Round(GetLineHeight());
        var contentRect = new Rect(0, 0, _textContentSize.Width, _textContentSize.Height);

        RenderTextContentCore(dc, contentRect, lineHeight);
    }

    /// <summary>
    /// Core text rendering logic used by both direct rendering and content host modes.
    /// </summary>
    private void RenderTextContentCore(DrawingContext dc, Rect contentRect, double lineHeight)
    {
        if (contentRect.Width <= 0 || contentRect.Height <= 0)
        {
            return;
        }

        // Clip to the original content area — VerticalContentAlignment only
        // shifts where the text is painted inside that rectangle, it must not
        // trim padding off the bottom (selection / caret reuse the same clip).
        dc.PushClip(new RectangleGeometry(contentRect));

        // Offset the rendering rectangle so the text, caret, selection, IME
        // overlay and placeholder all honor VerticalContentAlignment. Keep
        // the original width/height so the horizontal wrap width and the
        // visible-row cull test stay identical to pre-offset behavior.
        var verticalContentShift = ComputeVerticalContentOffset(contentRect.Width, contentRect.Height, lineHeight);
        if (verticalContentShift > 0)
        {
            contentRect = new Rect(contentRect.X, contentRect.Y + verticalContentShift, contentRect.Width, contentRect.Height);
        }

        var text = Text;

        var styledSelection = false;
        if (_selectionLength > 0 && (IsKeyboardFocused || IsInactiveSelectionHighlightEnabled))
        {
            var style = Styling.CssSelection.For(this);
            if (style is { HasPaint: true } || SelectionTextBrush is not null)
            {
                var capture = new CssSelectionPainter.GeometryCapture(dc);
                DrawSelection(capture, contentRect, lineHeight, Brushes.Black);
                var regions = capture.Rectangles.Select(rect => new CssSelectionPainter.Region(rect, style, ResolveTextForegroundBrush(),
                    InputEmphasis.Active ? rect.Top + InputEmphasis.Above + InputEmphasis.Ascent : null,
                    TextTop: InputEmphasis.Active ? rect.Top + InputEmphasis.Above : null)).ToArray();
                if (regions.Length > 0)
                {
                    CssSelectionPainter.Paint(dc, new RectangleGeometry(contentRect), regions, ResolveSelectionBrush(), SelectionTextBrush,
                        paint => DrawText(paint, contentRect, lineHeight),
                        (paint, region) => CssSelectionPainter.Decorations(paint, region, this));
                    styledSelection = true;
                }
            }
            if (!styledSelection) DrawSelection(dc, contentRect, lineHeight);
        }

        // Draw text or placeholder
        if (string.IsNullOrEmpty(text))
        {
            if (!string.IsNullOrEmpty(PlaceholderText))
            {
                var placeholderBrush = ResolvePlaceholderBrush();
                if (!CssPlaceholderPainter.Draw(this, dc, PlaceholderText, placeholderBrush, contentRect, scrollX: _horizontalOffset, scrollY: _verticalOffset))
                {
                    var roundedHorizontalOffset = Math.Round(_horizontalOffset);
                    var roundedVerticalOffset = Math.Round(_verticalOffset);
                    var formattedPlaceholder = new FormattedText(PlaceholderText, FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName, FontSize)
                    {
                        Foreground = placeholderBrush,
                        MaxTextWidth = contentRect.Width,
                        MaxTextHeight = contentRect.Height,
                        Trimming = TextTrimming
                    };
                    dc.DrawText(formattedPlaceholder, new Point(contentRect.X - roundedHorizontalOffset, contentRect.Y - roundedVerticalOffset));

                }
            }
        }
        else
        {
            if (!styledSelection) DrawText(dc, contentRect, lineHeight);

            // Draw spelling error underlines
            if (IsSpellCheckEnabled && _spellingErrors.Count > 0)
            {
                DrawSpellingErrors(dc, contentRect, lineHeight);
            }
        }

        // Draw IME composition string
        if (_isImeComposing && !string.IsNullOrEmpty(_imeCompositionString))
        {
            DrawImeComposition(dc, contentRect, lineHeight);
        }

        // Draw caret
        if (IsFocused && (!IsReadOnly || IsReadOnlyCaretVisible))
        {
            DrawCaret(dc, contentRect, lineHeight);
        }

        dc.Pop(); // Pop clip
    }

    private Brush ResolveFocusedBorderBrush()
    {
        return TryFindResource("ControlBorderFocused") as Brush
            ?? TryFindResource("AccentBrush") as Brush
            ?? s_fallbackFocusBorderBrush;
    }

    private Brush ResolvePlaceholderBrush()
    {
        return TryFindResource("TextPlaceholder") as Brush
            ?? TryFindResource("TextFillColorTertiaryBrush") as Brush
            ?? s_fallbackPlaceholderTextBrush;
    }

    private void DrawText(DrawingContext dc, Rect contentRect, double lineHeight)
    {
        Point offset = HasContentHost ? GetTextContentOrigin() : Point.Zero;
        using (MacOSWritingToolsPresentation.PushTextClip(this, dc, offset))
            DrawTextCore(dc, contentRect, lineHeight);
        MacOSWritingToolsPresentation.DrawInactive(this, dc, offset);
    }

    private void DrawTextCore(DrawingContext dc, Rect contentRect, double lineHeight)
    {
        if (FontSize == 0) return;
        var text = Text;
        var textBrush = ResolveTextForegroundBrush();
        // Round scroll offsets to prevent sub-pixel jittering
        var roundedVerticalOffset = Math.Round(_verticalOffset);
        var roundedHorizontalOffset = Math.Round(_horizontalOffset);

        var wrapMode = TextWrapping;
        // Wrap width for DirectWrite must match the width the wrap-count cache
        // was measured against so our y accounting and DirectWrite's wrapping
        // behavior stay in lockstep.
        var wrapWidth = Math.Max(0, contentRect.Width);
        EnsureVisualLineCounts(wrapWidth, lineHeight);

        var fontFamily = FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName;
        var fontSize = FontSize;
        var fontWeight = FontWeight.ToOpenTypeWeight();
        var fontStyle = FontStyle.ToOpenTypeStyle();
        var trimming = TextTrimming;
        var maxTextWidth = wrapMode == TextWrapping.NoWrap ? double.MaxValue : wrapWidth;
        var culture = CultureInfo.CurrentCulture;
        var renderCache = _renderLineCache;
        if (renderCache is null || !renderCache.Matches(text, fontFamily, fontSize, fontWeight,
                fontStyle, trimming, maxTextWidth, textBrush, culture))
        {
            _renderLineCache = renderCache = new RenderLineCache(text, fontFamily, fontSize,
                fontWeight, fontStyle, trimming, maxTextWidth, textBrush, culture);
        }
        bool beganVisibleRange = false;

        var firstDecoratedLine = -1;
        var lastDecoratedLine = -1;
        var decorationInset = CssTextDecorationProperties.Inset(this);
        var decorationSizePrefix = decorationInset == CssTextDecorationInset.Zero
            ? null : new double[_lines.Count + 1];
        if (decorationInset != CssTextDecorationInset.Zero)
        {
            for (var lineIndex = 0; lineIndex < _lines.Count; lineIndex++)
            {
                var decoratedLine = _lines[lineIndex];
                decorationSizePrefix![lineIndex + 1] = decorationSizePrefix[lineIndex];
                if (decoratedLine.Length == 0) continue;
                if (firstDecoratedLine < 0) firstDecoratedLine = lineIndex;
                lastDecoratedLine = lineIndex;
                decorationSizePrefix[lineIndex + 1] += MeasureTextWidth(
                    text.Substring(decoratedLine.StartIndex, decoratedLine.Length));
            }
        }

        double accumulatedY = 0;
        for (int i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            int visualRows = i < _lineVisualCounts.Count ? _lineVisualCounts[i] : 1;
            if (visualRows < 1) visualRows = 1;
            double lineBlockHeight = visualRows * lineHeight;

            // Round y position to prevent sub-pixel jittering from floating-point accumulation errors
            var y = Math.Round(contentRect.Y + accumulatedY - roundedVerticalOffset);
            accumulatedY += lineBlockHeight;

            // Skip lines outside visible area
            if (y + lineBlockHeight < contentRect.Y || y > contentRect.Y + contentRect.Height)
                continue;

            if (line.Length == 0)
                continue;

            // When wrap is disabled, let the line extend horizontally past the
            // viewport and rely on the dirty-region clip to hide the overflow.
            // If we instead hand DirectWrite a finite MaxTextWidth, it wraps
            // the glyphs into additional visual rows that paint over the next
            // logical line's y position and produce the "overlapping text"
            // artifact users see in PropertyGrid inline editors.
            if (!beganVisibleRange)
            {
                renderCache.BeginVisibleRange(i);
                beganVisibleRange = true;
            }
            var formattedText = renderCache.GetLine(i, line, lineBlockHeight);
            var lineText = formattedText.Text;
            var aligned = GetMacOSAlignedLayout(lineText, wrapWidth);
            if (aligned is not null)
            {
                formattedText = new FormattedText(lineText, fontFamily, fontSize)
                {
                    Foreground = textBrush,
                    MaxTextWidth = aligned.Width,
                    MaxTextHeight = lineBlockHeight,
                    Trimming = trimming,
                    NativeTextAlignment = aligned.Alignment,
                    NativeNoWrap = aligned.NoWrap,
                    FontWeight = fontWeight,
                    FontStyle = fontStyle,
                };
            }

            var x = contentRect.X - roundedHorizontalOffset;
            if (aligned is null)
                x += GetFallbackLineAlignmentOffset(lineText, wrapWidth, visualRows);
            var lineWidth = MeasureTextWidth(lineText);

            // Round to pixel boundaries to prevent sub-pixel jittering
            var shadowCapture = CssTextShadowPainter.Begin(dc, this,
                new Rect(x - FontSize, y - FontSize,
                    Math.Max(1, aligned is null ? lineWidth : Math.Max(lineWidth, wrapWidth)) + 2 * FontSize, lineBlockHeight + 2 * FontSize));
            try
            {
                using var textInk = MacOSWritingToolsPresentation.BeginCssTextInk(CssSelectionPainter.Unwrap(dc));
                MacOSWritingToolsPresentation.ApplyGlyphRanges(this, formattedText, line.StartIndex);
                var emphasis = InputEmphasis;
                Action<DrawingContext, FormattedText, Point>? draw = aligned is { UsesManagedLayout: true } ? aligned.Draw : null;
                if (GetLineForegroundSpans(line.StartIndex, line.Length) is { Count: > 0 } foregroundSpans)
                {
                    var drawLine = draw ?? DrawPlainText;
                    draw = (context, text, point) => DrawLineForegrounds(context, text, point, foregroundSpans, drawLine, aligned, lineWidth, lineBlockHeight);
                }
                if (!emphasis.Draw(dc, formattedText, new Point(x, y),
                    aligned is null ? null : aligned.Row, aligned is null ? null : aligned.Range, drawText: draw))
                {
                    if (draw is not null) draw(dc, formattedText, new Point(x, y));
                    else dc.DrawText(formattedText, new Point(x, y));
                }
                using (MacOSWritingToolsPresentation.PushDecorationRanges(this, dc, HasContentHost ? GetTextContentOrigin() : Point.Zero))
                    DrawTextDecorations(dc, x, y, lineWidth, wrapWidth, visualRows, lineHeight,
                        textBrush, wrapMode, decorationSizePrefix?[^1] ?? -1,
                        i == firstDecoratedLine, i == lastDecoratedLine,
                        decorationSizePrefix?[i] ?? -1, aligned);
            }
            finally
            {
                shadowCapture?.End();
            }
        }
    }

    private void DrawTextDecorations(
        DrawingContext drawingContext,
        double lineOriginX,
        double lineY,
        double unwrappedLineWidth,
        double wrapWidth,
        int visualRows,
        double lineHeight,
        Brush? textBrush,
        TextWrapping wrapMode,
        double totalInlineSize,
        bool firstLogicalFragment,
        bool lastLogicalFragment,
        double inlineSizeBeforeLogicalLine, MacOSAlignedTextLayout? aligned = null)
    {
        var cssOwnsDecorations = GetEffectiveValueLayer(TextDecorationsProperty) is
            (DependencyValueStore.Layer.CssBase or DependencyValueStore.Layer.CssState);
        var decorations = cssOwnsDecorations ? null : TextDecorations;
        var cssLines = cssOwnsDecorations
            ? CssTextDecorationProperties.Line(this) : CssTextDecorationLine.None;
        if (unwrappedLineWidth <= 0 || decorations is null && cssLines == CssTextDecorationLine.None ||
            decorations is { Count: 0 })
            return;

        var fontSize = FontSize;
        var metrics = TextMeasurement.GetFontMetrics(
            FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName,
            fontSize,
            FontWeight.ToOpenTypeWeight(),
            FontStyle.ToOpenTypeStyle());
        var baselineOffset = metrics.Ascent > 0 ? metrics.Ascent : lineHeight * 0.8;
        var rowCount = wrapMode == TextWrapping.NoWrap ? 1 : Math.Max(1, visualRows);
        var completedLineWidth = 0.0;
        uint nativeRowPosition = 0;

        for (var row = 0; row < rowCount; row++)
        {
            var rowWidth = unwrappedLineWidth;
            TextLineMetrics nativeRow = default;
            bool hasNativeRow = aligned is not null && aligned.Row(nativeRowPosition, false, out nativeRow);
            if (hasNativeRow) nativeRowPosition = nativeRow.TextPosition + nativeRow.Length;
            if (rowCount > 1 && double.IsFinite(wrapWidth))
            {
                rowWidth = row < rowCount - 1
                    ? wrapWidth
                    : Math.Clamp(unwrappedLineWidth - wrapWidth * (rowCount - 1), 0, wrapWidth);
                if (rowWidth <= 0)
                    rowWidth = wrapWidth;
            }
            else if (wrapMode != TextWrapping.NoWrap && double.IsFinite(wrapWidth))
            {
                rowWidth = Math.Min(rowWidth, wrapWidth);
            }

            if (rowWidth <= 0)
                continue;

            if (hasNativeRow) rowWidth = nativeRow.Width;
            var inlineSizeBefore = totalInlineSize >= 0
                ? inlineSizeBeforeLogicalLine + Math.Min(completedLineWidth, unwrappedLineWidth)
                : -1;
            completedLineWidth += rowWidth;
            var inlineSizeAfter = totalInlineSize >= 0
                ? Math.Max(0, totalInlineSize - inlineSizeBeforeLogicalLine -
                    (row == rowCount - 1 ? unwrappedLineWidth
                        : Math.Min(completedLineWidth, unwrappedLineWidth)))
                : -1;

            var rowTop = lineY + (hasNativeRow ? InputBodyY(nativeRow.Y, nativeRow.Height) : row * lineHeight + InputEmphasis.Above);
            var rowOriginX = lineOriginX + (hasNativeRow ? nativeRow.X : 0);
            var baseline = rowTop + baselineOffset;
            if (decorations is null)
            {
                var brush = CssTextDecorationProperties.Color(this) ?? textBrush;
                if (brush is not null)
                    CssTextDecorationPainter.Draw(drawingContext, this, this, brush, cssLines,
                        rowOriginX, rowOriginX + rowWidth, rowTop, baseline, fontSize,
                        baseline + Math.Max(0, metrics.Descent),
                        totalInlineSize >= 0 ? totalInlineSize : unwrappedLineWidth,
                        firstLogicalFragment && row == 0,
                        lastLogicalFragment && row == rowCount - 1,
                        inlineSizeBefore, inlineSizeAfter);
                continue;
            }
            foreach (var decoration in decorations)
            {
                var brush = decoration.Brush ?? textBrush;
                if (brush == null)
                    continue;

                var thickness = decoration.Thickness > 0 ? decoration.Thickness : 1.0;
                var offset = decoration.OffsetUnit == TextDecorationUnit.Pixel
                    ? decoration.Offset
                    : decoration.Offset * fontSize;
                var decorationY = decoration.Location switch
                {
                    TextDecorationLocation.OverLine => rowTop + offset,
                    TextDecorationLocation.Strikethrough => rowTop + baselineOffset * 0.55 + offset,
                    TextDecorationLocation.Baseline => baseline + offset,
                    _ => baseline + Math.Max(1, fontSize * 0.08) + offset,
                };

                drawingContext.DrawLine(
                    new Pen(brush, thickness),
                    new Point(rowOriginX, decorationY),
                    new Point(rowOriginX + rowWidth, decorationY));
            }
        }
    }

    private void DrawSpellingErrors(DrawingContext dc, Rect contentRect, double lineHeight)
    {
        // Red wavy underline pen for spelling errors
        var errorPen = s_spellErrorPen;
        var text = Text;
        // Round scroll offsets to prevent sub-pixel jittering
        var roundedVerticalOffset = Math.Round(_verticalOffset);
        var roundedHorizontalOffset = Math.Round(_horizontalOffset);
        EnsureVisualLineCounts(Math.Max(0, contentRect.Width), lineHeight);

        foreach (var error in _spellingErrors)
        {
            // Find which line(s) this error spans
            double accumulatedY = 0;
            for (int i = 0; i < _lines.Count; i++)
            {
                var line = _lines[i];
                var lineEnd = line.StartIndex + line.Length;
                int visualRows = i < _lineVisualCounts.Count ? _lineVisualCounts[i] : 1;
                if (visualRows < 1) visualRows = 1;
                double lineBlockHeight = visualRows * lineHeight;
                var y = Math.Round(contentRect.Y + accumulatedY - roundedVerticalOffset);
                accumulatedY += lineBlockHeight;

                // Skip lines outside visible area
                if (y + lineBlockHeight < contentRect.Y || y > contentRect.Y + contentRect.Height)
                    continue;

                // Check if error intersects this line
                var errorEnd = error.StartIndex + error.Length;
                if (error.StartIndex < lineEnd && errorEnd > line.StartIndex)
                {
                    var startInLine = Math.Max(0, error.StartIndex - line.StartIndex);
                    var endInLine = Math.Min(line.Length, errorEnd - line.StartIndex);

                    if (endInLine > startInLine)
                    {
                        var lineText = text.Substring(line.StartIndex, line.Length);

                        if (GetMacOSAlignedLayout(lineText, contentRect.Width)?.Selection(startInLine, endInLine - startInLine) is { } fragments)
                        {
                            foreach (var fragment in fragments)
                                DrawWavyLine(dc, errorPen,
                                    Math.Round(contentRect.X + fragment.X - roundedHorizontalOffset),
                                    Math.Round(contentRect.X + fragment.X + fragment.Width - roundedHorizontalOffset),
                                    Math.Round(y + InputBodyY(fragment.Y, fragment.Height) + fragment.Height - 2));
                            continue;
                        }
                        var lineOriginX = contentRect.X - roundedHorizontalOffset + GetFallbackLineAlignmentOffset(lineText, contentRect.Width, visualRows);
                        var startX = Math.Round(lineOriginX + GetCharacterXInLine(lineText, startInLine));
                        var endX = Math.Round(lineOriginX + GetCharacterXInLine(lineText, endInLine));
                        var underlineY = y + lineHeight - 2;

                        // Draw wavy underline
                        DrawWavyLine(dc, errorPen, startX, endX, underlineY);
                    }
                }
            }
        }
    }

    private void DrawWavyLine(DrawingContext dc, Pen pen, double startX, double endX, double y)
    {
        // Wavy underline rendered as a single zigzag PolyLineSegment instead
        // of N individual dc.DrawLine calls. Each spell-error error region
        // typically expands to 25–100 short segments — issuing them as
        // separate DrawLine commands burned an N× P/Invoke + native call
        // multiplier per frame (the dominant draw-time cost in TextBox).
        // One DrawGeometry call submits the whole zigzag and lets the native
        // path cache reuse a single rasterized result for any error region of
        // the same length.
        const double waveHeight = 2;
        const double waveWidth = 4;

        if (endX <= startX) return;

        int segCount = (int)Math.Ceiling((endX - startX) / waveWidth);
        if (segCount <= 0) return;

        var pts = new List<Point>(segCount);
        double x = startX;
        for (int i = 0; i < segCount; i++)
        {
            double nextX = Math.Min(x + waveWidth, endX);
            // Endpoint y alternates: iter 0 ends at y, iter 1 at y-h, ...
            // (start point is at y-h; original code's first segment was
            // (x, y-h) → (nextX, y), so endpoint pattern is y, y-h, y, y-h, ...)
            double yEnd = (i % 2 == 0) ? y : y - waveHeight;
            pts.Add(new Point(nextX, yEnd));
            x = nextX;
        }

        var figure = new PathFigure
        {
            StartPoint = new Point(startX, y - waveHeight),
            IsFilled = false,
            IsClosed = false,
        };
        figure.Segments.Add(new PolyLineSegment(pts, true));

        var geom = new PathGeometry();
        geom.Figures.Add(figure);

        dc.DrawGeometry(null, pen, geom);
    }

    private void DrawSelection(DrawingContext dc, Rect contentRect, double lineHeight, Brush? forcedBrush = null)
    {
        using var presentation = MacOSWritingToolsPresentation.PushHidden(this, dc, HasContentHost ? GetTextContentOrigin() : Point.Zero);
        var selectionBrush = forcedBrush ?? ResolveSelectionBrush();
        if (selectionBrush == null)
            return;

        var text = Text;
        var selectionEnd = _selectionStart + _selectionLength;
        // Round scroll offsets to prevent sub-pixel jittering
        var roundedVerticalOffset = Math.Round(_verticalOffset);
        var roundedHorizontalOffset = Math.Round(_horizontalOffset);

        // Keep y-accounting aligned with DrawText when wrapping is on — each
        // logical line may span multiple visual rows so we walk the same
        // cumulative offset instead of i * lineHeight.
        var wrapWidth = Math.Max(0, contentRect.Width);
        EnsureVisualLineCounts(wrapWidth, lineHeight);
        double accumulatedY = 0;
        for (int i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            var lineEnd = line.StartIndex + line.Length;
            int visualRows = i < _lineVisualCounts.Count ? _lineVisualCounts[i] : 1;
            if (visualRows < 1) visualRows = 1;
            double lineBlockHeight = visualRows * lineHeight;
            var y = Math.Round(contentRect.Y + accumulatedY - roundedVerticalOffset);
            accumulatedY += lineBlockHeight;

            // Skip lines outside visible area
            if (y + lineBlockHeight < contentRect.Y || y > contentRect.Y + contentRect.Height)
                continue;

            // Check if selection intersects this line
            if (_selectionStart <= lineEnd && selectionEnd >= line.StartIndex)
            {
                var startInLine = Math.Max(0, _selectionStart - line.StartIndex);
                var endInLine = Math.Min(line.Length, selectionEnd - line.StartIndex);

                if (endInLine > startInLine)
                {
                    var lineText = text.Substring(line.StartIndex, line.Length);

                    if (GetMacOSAlignedLayout(lineText, wrapWidth)?.Selection(startInLine, endInLine - startInLine) is { } fragments)
                    {
                        foreach (var fragment in fragments)
                        {
                            double left = Math.Round(contentRect.X + fragment.X - roundedHorizontalOffset);
                            double right = Math.Round(contentRect.X + fragment.X + fragment.Width - roundedHorizontalOffset);
                            dc.DrawRectangle(selectionBrush, null, new Rect(left, Math.Round(y + InputRowY(fragment.Y, fragment.Height)),
                                Math.Max(1, right - left), Math.Max(1, InputEmphasis.Active ? lineHeight : fragment.Height)));
                        }
                    }
                    else if (GetFallbackBidiSelection(lineText, startInLine, endInLine, contentRect, y, lineHeight, visualRows) is { } bidiRegions)
                    {
                        foreach (var region in bidiRegions)
                            dc.DrawRectangle(selectionBrush, null, region);
                    }
                    else if (visualRows > 1)
                    {
                        // Wrapped paragraph: ask DirectWrite for the real (x, y)
                        // of both selection endpoints inside the wrapped layout,
                        // then paint one rect per visual row — first row from
                        // startCaret to the right edge, middle rows full width,
                        // last row from the left edge to endCaret. This matches
                        // the glyph extents exactly, so there is no trailing
                        // whitespace tail on the final wrapped row.
                        var fontFamily = FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName;
                        var fontSize = FontSize;
                        var fontWeight = FontWeight.ToOpenTypeWeight();
                        var fontStyle = FontStyle.ToOpenTypeStyle();
                        float wrapWidthF = (float)wrapWidth;

                        bool gotStart = TextMeasurement.HitTestTextPositionWrapped(
                            lineText, fontFamily, fontSize, fontWeight, fontStyle,
                            wrapWidthF, (uint)startInLine, false, out var startHit);
                        bool gotEnd = TextMeasurement.HitTestTextPositionWrapped(
                            lineText, fontFamily, fontSize, fontWeight, fontStyle,
                            wrapWidthF, (uint)Math.Max(0, endInLine - 1), true, out var endHit);

                        if (gotStart && gotEnd)
                        {
                            double rowHeight = InputEmphasis.Active ? lineHeight : endHit.CaretHeight > 0 ? endHit.CaretHeight : lineHeight;
                            double startRowTop = y + InputRowY(startHit.CaretY, startHit.CaretHeight);
                            double endRowTop = y + InputRowY(endHit.CaretY, endHit.CaretHeight);
                            double leftEdge = contentRect.X;
                            double rightEdge = contentRect.X + contentRect.Width;

                            if (Math.Abs(endHit.CaretY - startHit.CaretY) < 0.5)
                            {
                                // Selection stays on one wrapped row.
                                double left = Math.Round(contentRect.X + startHit.CaretX - roundedHorizontalOffset);
                                double right = Math.Round(contentRect.X + endHit.CaretX - roundedHorizontalOffset);
                                if (right < left) (left, right) = (right, left);
                                var selRect = new Rect(left, Math.Round(startRowTop), Math.Max(right - left, 1), rowHeight);
                                dc.DrawRectangle(selectionBrush, null, selRect);
                            }
                            else
                            {
                                // First wrapped row: from start caret to right edge.
                                double firstLeft = Math.Round(contentRect.X + startHit.CaretX - roundedHorizontalOffset);
                                var firstRect = new Rect(
                                    firstLeft,
                                    Math.Round(startRowTop),
                                    Math.Max(rightEdge - firstLeft, 1),
                                    rowHeight);
                                dc.DrawRectangle(selectionBrush, null, firstRect);

                                // Middle rows: full content width. Step by
                                // rowHeight between startRowTop and endRowTop.
                                for (double rowTop = startRowTop + rowHeight; rowTop < endRowTop - 0.5; rowTop += rowHeight)
                                {
                                    var midRect = new Rect(
                                        leftEdge,
                                        Math.Round(rowTop),
                                        Math.Max(rightEdge - leftEdge, 1),
                                        rowHeight);
                                    dc.DrawRectangle(selectionBrush, null, midRect);
                                }

                                // Last wrapped row: from left edge to end caret.
                                double lastRight = Math.Round(contentRect.X + endHit.CaretX - roundedHorizontalOffset);
                                if (lastRight > leftEdge)
                                {
                                    var lastRect = new Rect(
                                        leftEdge,
                                        Math.Round(endRowTop),
                                        Math.Max(lastRight - leftEdge, 1),
                                        rowHeight);
                                    dc.DrawRectangle(selectionBrush, null, lastRect);
                                }
                            }
                        }
                        else
                        {
                            // Native hit-test unavailable — fall back to a
                            // block-fill covering the paragraph so the user
                            // still sees selection, just without per-row
                            // precision on the trailing edge.
                            var selRect = new Rect(contentRect.X, y, contentRect.Width, lineBlockHeight);
                            dc.DrawRectangle(selectionBrush, null, selRect);
                        }
                    }
                    else
                    {
                        var lineOriginX = contentRect.X - roundedHorizontalOffset + GetFallbackLineAlignmentOffset(lineText, wrapWidth, visualRows);
                        var startX = Math.Round(lineOriginX + GetCharacterXInLine(lineText, startInLine));
                        var endX = Math.Round(lineOriginX + GetCharacterXInLine(lineText, endInLine));
                        var selRect = new Rect(startX, y, Math.Max(endX - startX, 1), lineHeight);
                        dc.DrawRectangle(selectionBrush, null, selRect);
                    }
                }

                // Selection extends past line end (include newline in selection visual)
                if (selectionEnd > lineEnd && i < _lines.Count - 1)
                {
                    var lineText = text.Substring(line.StartIndex, line.Length);
                    double caretX = GetCharacterXInLine(lineText, lineText.Length), caretY = 0;
                    if (GetMacOSAlignedLayout(lineText, wrapWidth) is { } aligned && aligned.Caret((uint)lineText.Length, false, out var endHit))
                    { caretX = endHit.CaretX; caretY = InputRowY(endHit.CaretY, endHit.CaretHeight); }
                    else
                        caretX += GetFallbackLineAlignmentOffset(lineText, wrapWidth, visualRows);
                    var startX = Math.Round(contentRect.X + caretX - roundedHorizontalOffset);
                    var selRect = new Rect(startX, Math.Round(y + caretY), Math.Round(FontSize * 0.3), lineHeight);
                    dc.DrawRectangle(selectionBrush, null, selRect);
                }
            }
        }
    }

    private List<Rect>? GetFallbackBidiSelection(
        string text, int start, int end, Rect content, double y, double lineHeight, int visualRows)
    {
        if (RenderContext.Current is not { IsValid: true } || !TextBlock.NeedsBidiParagraph(text))
            return null;

        var family = FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName;
        var size = FontSize;
        var weight = FontWeight.ToOpenTypeWeight();
        var style = FontStyle.ToOpenTypeStyle();
        float width = TextWrapping == TextWrapping.NoWrap ? float.PositiveInfinity : (float)Math.Max(1, content.Width);
        double originX = content.X + GetFallbackLineAlignmentOffset(text, content.Width, visualRows) - Math.Round(_horizontalOffset);
        var emphasis = InputEmphasis;
        var fragments = new List<Rect>();

        // The logical endpoints of a bidi range can enclose unselected glyphs.
        // Use both visual edges of each selected grapheme, then join adjacent boxes.
        for (int index = start; index < end; index = GraphemeClusters.NextBoundary(text, index))
        {
            if (!TextMeasurement.HitTestTextPositionWrapped(text, family, size, weight, style,
                    width, (uint)index, false, out var leading) ||
                !TextMeasurement.HitTestTextPositionWrapped(text, family, size, weight, style,
                    width, (uint)index, true, out var trailing))
                return null;

            double left = Math.Round(originX + Math.Min(leading.CaretX, trailing.CaretX));
            double right = Math.Round(originX + Math.Max(leading.CaretX, trailing.CaretX));
            if (right <= left) continue;
            double top = Math.Round(y + emphasis.RowY(leading.CaretY, leading.CaretHeight));
            double height = emphasis.Active || leading.CaretHeight <= 0 ? lineHeight : leading.CaretHeight;
            fragments.Add(new Rect(left, top, right - left, height));
        }

        fragments.Sort(static (a, b) => a.Y == b.Y ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        var regions = new List<Rect>();
        foreach (var fragment in fragments)
        {
            if (regions.Count == 0 || regions[^1].Top != fragment.Top || regions[^1].Right < fragment.Left)
            {
                regions.Add(fragment);
                continue;
            }

            var previous = regions[^1];
            regions[^1] = new Rect(previous.X, previous.Y, Math.Max(previous.Right, fragment.Right) - previous.X,
                Math.Max(previous.Height, fragment.Height));
        }

        return regions;
    }

    private void DrawImeComposition(DrawingContext dc, Rect contentRect, double lineHeight)
    {
        if (string.IsNullOrEmpty(_imeCompositionString))
            return;

        Rect anchor = GetRectFromCharacterIndex(Math.Clamp(_imeCompositionStart, 0, Text.Length));
        Point origin = HasContentHost ? GetTextContentOrigin() : Point.Zero;
        var x = anchor.X - origin.X;
        var y = anchor.Y - origin.Y;
        float width = GetImeCompositionWidth(anchor);

        // Decoration follows every visible row of the same shaped layout.
        var fragments = new List<Rect>();
        for (int offset = 0; offset < _imeCompositionString.Length;)
        {
            if (!((IImeSupport)this).TryGetImeTextRangeGeometry(offset, _imeCompositionString.Length - offset,
                true, out var fragment) || fragment.Length <= 0) break;
            Rect row = fragment.Rectangle;
            fragments.Add(new Rect(row.X - origin.X, row.Y - origin.Y, row.Width, row.Height));
            offset += fragment.Length;
        }
        foreach (Rect row in fragments)
            dc.DrawRectangle(s_compositionBgBrush, null, row);

        // Draw composition text
        var compositionText = new FormattedText(_imeCompositionString, FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName, FontSize)
        {
            Foreground = s_compositionTextBrush,
            FontWeight = FontWeight.ToOpenTypeWeight(),
            FontStyle = FontStyle.ToOpenTypeStyle(),
            MaxTextWidth = width
        };
        var tracking = ImeTextGeometry.GetManagedCompositionLayout(this, _imeCompositionString, width);
        if (!InputEmphasis.Draw(dc, compositionText, new Point(x, y - InputEmphasis.Above),
            tracking is null ? null : tracking.Row, tracking is null ? null : tracking.Range,
            drawText: tracking is null ? null : tracking.Draw))
        {
            if (tracking is not null) tracking.Draw(dc, compositionText, new Point(x, y));
            else dc.DrawText(compositionText, new Point(x, y));
        }

        // Draw underline for composition string
        foreach (Rect row in fragments)
            dc.DrawLine(s_compositionUnderlinePen, new Point(row.Left, row.Bottom - 2), new Point(row.Right, row.Bottom - 2));

        // Draw cursor within composition string
        if (_imeCompositionCursor >= 0 && _imeCompositionCursor <= _imeCompositionString.Length)
        {
            Rect cursor = GetImeCompositionCaret(ImeTextEncoding.SnapToGraphemeBoundary(_imeCompositionString,
                _imeCompositionCursor, forward: false), false);
            var cursorPen = s_compositionCursorPen;
            dc.DrawLine(cursorPen, new Point(cursor.X - origin.X, cursor.Y - origin.Y + 2),
                new Point(cursor.X - origin.X, cursor.Bottom - origin.Y - 2));
        }
    }

    private void DrawCaret(DrawingContext dc, Rect contentRect, double lineHeight)
    {
        if (MacOSWritingToolsPresentation.IsPresenting(this)) return;
        // Update and get the current caret opacity first (needed for animation to progress)
        var caretOpacity = UpdateCaretAnimation();

        // Note: Caret animation is handled by the timer in TextBoxBase.StartCaretTimer()
        // which calls InvalidateVisual() at regular intervals. No fallback needed here.

        var caretBrush = ResolveCaretBrush();
        if (caretBrush == null)
            return;

        // During IME composition, don't draw regular caret
        if (_isImeComposing)
            return;

        // Skip drawing if fully transparent
        if (caretOpacity < 0.01)
            return;

        var (lineIndex, columnIndex) = GetLineColumnFromCharIndex(_caretIndex);

        // Ensure valid indices
        if (lineIndex < 0) lineIndex = 0;
        if (columnIndex < 0) columnIndex = 0;

        var lineText = GetLineTextInternal(lineIndex);
        var clampedColumn = Math.Clamp(columnIndex, 0, lineText.Length);

        // Round scroll offsets to prevent sub-pixel jittering
        var roundedHorizontalOffset = Math.Round(_horizontalOffset);
        var roundedVerticalOffset = Math.Round(_verticalOffset);

        var wrapWidthForCaret = Math.Max(0, contentRect.Width);
        EnsureVisualLineCounts(wrapWidthForCaret, lineHeight);
        var visualRowOffset = GetVisualRowsBeforeLogicalLine(lineIndex);
        var paragraphTop = contentRect.Y + visualRowOffset * lineHeight - roundedVerticalOffset;

        double caretX;
        double caretY;
        double caretHeight = lineHeight;

        var aligned = GetMacOSAlignedLayout(lineText, wrapWidthForCaret);
        double lineOriginX = contentRect.X - roundedHorizontalOffset;
        if (aligned is null)
            lineOriginX += GetFallbackLineAlignmentOffset(lineText, wrapWidthForCaret, _lineVisualCounts[lineIndex]);

        var activeEdge = GetActiveCaretEdge(lineText, clampedColumn);
        if (aligned is not null && aligned.Caret(activeEdge.position, activeEdge.trailing, out var alignedHit))
        {
            caretX = Math.Round(lineOriginX + alignedHit.CaretX);
            caretY = Math.Round(paragraphTop + InputBodyY(alignedHit.CaretY, alignedHit.CaretHeight));
            if (alignedHit.CaretHeight > 0) caretHeight = alignedHit.CaretHeight;
        }
        else if (lineText.Length > 0)
        {
            // Query the actual glyph edge, including a preceding-row caret at
            // a soft break and secondary carets at bidi run boundaries.
            var fontFamily = FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName;
            var fontSize = FontSize;
            var fontWeight = FontWeight.ToOpenTypeWeight();
            var fontStyle = FontStyle.ToOpenTypeStyle();
            if (TextMeasurement.HitTestTextPositionWrapped(
                    lineText, fontFamily, fontSize, fontWeight, fontStyle,
                    TextWrapping == TextWrapping.NoWrap ? float.PositiveInfinity : (float)Math.Max(1, wrapWidthForCaret),
                    activeEdge.position, activeEdge.trailing, out var caretHit))
            {
                caretX = Math.Round(lineOriginX + caretHit.CaretX);
                caretY = Math.Round(paragraphTop + InputBodyY(caretHit.CaretY, caretHit.CaretHeight));
                if (caretHit.CaretHeight > 0) caretHeight = caretHit.CaretHeight;
            }
            else
            {
                caretX = Math.Round(lineOriginX + GetCharacterXInLine(lineText, clampedColumn));
                caretY = Math.Round(paragraphTop + InputEmphasis.Above);
            }
        }
        else
        {
            caretX = Math.Round(lineOriginX);
            caretY = Math.Round(paragraphTop + InputEmphasis.Above);
        }

        var x = caretX;
        var y = caretY;

        // Create a brush with the animated opacity
        Brush caretBrushWithOpacity;
        if (caretBrush is SolidColorBrush solidBrush)
        {
            var color = solidBrush.Color;
            var alpha = (byte)(color.A * caretOpacity);
            caretBrushWithOpacity = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
        }
        else
        {
            caretBrushWithOpacity = caretBrush;
        }

        const double caretThickness = 1.5;
        var caretShape = Styling.CssCaretShapeProperties.Get(this);
        if (caretShape != Styling.CssCaretShape.Auto)
        {
            var advance = CssCaretPainter.NextAdvance(lineText, clampedColumn,
                index => GetCharacterXInLine(lineText, index), MeasureTextWidth("0"));
            _lastRenderedCaretRect = CssCaretPainter.Draw(dc, caretBrushWithOpacity,
                caretShape, x, y, caretHeight, advance, caretThickness);
            return;
        }

        // Keep the bar inside the clip when the insertion point is on its right edge.
        if (x == Math.Round(contentRect.Right))
            x = Math.Max(contentRect.X, contentRect.Right - caretThickness / 2);

        if (_caretPen == null || _caretPenBrush != caretBrushWithOpacity || _caretPenOpacity != caretOpacity)
        {
            _caretPen = new Pen(caretBrushWithOpacity, caretThickness);
            _caretPenBrush = caretBrushWithOpacity;
            _caretPenOpacity = caretOpacity;
        }
        dc.DrawLine(_caretPen, new Point(x, y), new Point(x, y + caretHeight));

        // Publish the caret rect (inflated for the 1.5-wide stroke + AA fringe)
        // so the blink timer in TextBoxBase can invalidate only this region
        // instead of the whole control. Rect is in LOCAL coordinates — exactly
        // what InvalidateVisual(Rect) expects.
        _lastRenderedCaretRect = new Rect(x - 2, y - 1, 5, caretHeight + 2);
    }

    #endregion

    #region Overrides

    /// <inheritdoc />
    protected override void InsertText(string textToInsert)
    {
        if (IsReadOnly || string.IsNullOrEmpty(textToInsert))
            return;
        int start = Math.Clamp(_selectionLength > 0 ? _selectionStart : _caretIndex, 0, Text.Length);
        int length = Math.Clamp(_selectionLength, 0, Text.Length - start);
        // Keyboard, paste and IME share casing, grapheme-safe length limits,
        // one replacement notification and the final selection/caret state.
        ((IImeSupport)this).TryReplaceImeText(start, length, textToInsert);
    }

    /// <inheritdoc />
    protected override void OnSelectionChanged()
    {
        base.OnSelectionChanged();
    }

    /// <summary>Gets or sets decorations applied to the text.</summary>
    public TextDecorationCollection? TextDecorations
    {
        get => (TextDecorationCollection?)GetValue(TextDecorationsProperty);
        set => SetValue(TextDecorationsProperty, value);
    }

    /// <summary>Gets the OpenType typography settings for this text box.</summary>
    public Documents.Typography Typography => new(this);

    /// <summary>
    /// Applies the current <see cref="CharacterCasing"/> rule to a fragment of
    /// text that is about to be inserted. Casing uses the current culture so
    /// locale-sensitive mappings (e.g. Turkish dotted/dotless i) behave the
    /// same way the platform keyboard would.
    /// </summary>
    private string ApplyCharacterCasing(string value)
    {
        if (string.IsNullOrEmpty(value))
            return value;

        return CharacterCasing switch
        {
            CharacterCasing.Upper => value.ToUpper(System.Globalization.CultureInfo.CurrentCulture),
            CharacterCasing.Lower => value.ToLower(System.Globalization.CultureInfo.CurrentCulture),
            _ => value,
        };
    }

    #endregion

    #region Property Changed Callbacks

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBox textBox)
        {
            // Retire the old revision before layout invalidation or user callbacks.
            textBox._textWidthCache.Clear();
            textBox.ClearMacOSAlignedLayouts();
            textBox._caretHasBackwardAffinity = false;
            textBox._linesDirty = true;
            textBox._renderLineCache = null;
            textBox.InvalidateMeasure();
            textBox.InvalidateTextContentMeasure();

            var newText = (string)(e.NewValue ?? string.Empty);

            // Ensure caret is within bounds
            if (textBox._caretIndex < 0)
            {
                textBox._caretIndex = 0;
            }
            else if (textBox._caretIndex > newText.Length)
            {
                textBox._caretIndex = newText.Length;
            }

            int previousStart = textBox._selectionStart;
            int previousLength = textBox._selectionLength;
            textBox._selectionStart = Math.Clamp(previousStart, 0, newText.Length);
            if (previousLength > newText.Length - textBox._selectionStart)
            {
                textBox._selectionLength = 0;
            }
            else if (previousLength > 0)
            {
                var (start, length) = GraphemeClusters.SnapSelectionRange(newText, textBox._selectionStart, previousLength);
                if (start != previousStart || length != previousLength)
                {
                    bool movingLeft = textBox._caretIndex <= previousStart;
                    textBox._selectionStart = start;
                    textBox._selectionLength = length;
                    textBox._caretIndex = movingLeft ? start : start + length;
                    textBox._selectionAnchor = movingLeft ? start + length : start;
                }
            }
            bool selectionChanged = textBox._selectionStart != previousStart || textBox._selectionLength != previousLength;
            if (textBox._horizontalOffset > 0)
                textBox.EnsureCaretVisible();

            // Invalidate spell check
            if (textBox.IsSpellCheckEnabled)
            {
                textBox.PerformSpellCheck();
            }
            else
            {
                textBox._spellingErrors.Clear();
            }

            // Raise TextChanged with the compact changed range used by WPF.
            string oldText = (string)(e.OldValue ?? string.Empty);
            TextChange change = CreateTextChange(oldText, newText);
            var eventArgs = new TextChangedEventArgs(
                TextChangedEvent,
                textBox.CurrentUndoAction,
                new[] { change });
            textBox.OnTextChanged(eventArgs);
            if (selectionChanged)
                textBox.OnSelectionChanged();
        }
    }

    private static TextChange CreateTextChange(string oldText, string newText)
    {
        int prefixLength = 0;
        int commonLength = Math.Min(oldText.Length, newText.Length);
        while (prefixLength < commonLength && oldText[prefixLength] == newText[prefixLength])
        {
            prefixLength++;
        }

        int oldSuffix = oldText.Length;
        int newSuffix = newText.Length;
        while (oldSuffix > prefixLength
            && newSuffix > prefixLength
            && oldText[oldSuffix - 1] == newText[newSuffix - 1])
        {
            oldSuffix--;
            newSuffix--;
        }

        return new TextChange
        {
            Offset = prefixLength,
            RemovedLength = oldSuffix - prefixLength,
            AddedLength = newSuffix - prefixLength,
        };
    }

    internal void OnSpellCheckSettingChanged(bool isEnabled)
    {
        if (isEnabled)
        {
            PerformSpellCheck();
        }
        else
        {
            _spellingErrors.Clear();
        }
        InvalidateVisual();
    }

    private static void OnSpellCheckConfigurationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBox { IsSpellCheckEnabled: true } textBox)
        {
            textBox.PerformSpellCheck();
        }
    }

    private static void OnFormatDetectionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBox textBox)
        {
            textBox.DetectFormattedRegions();
            textBox.InvalidateVisual();
        }
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBox textBox)
        {
            textBox._linesDirty = true;
            textBox.InvalidateMeasure();
            textBox.InvalidateTextContentMeasure();
        }
    }

    private static new void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBox textBox)
        {
            textBox.InvalidateVisual();
        }
    }

    #endregion

    #region Helper Types

    private sealed class RenderLineCache(
        string text, string fontFamily, double fontSize, int fontWeight, int fontStyle,
        TextTrimming trimming, double maxTextWidth, Brush textBrush, CultureInfo culture)
    {
        // Keep only a bounded prefix of the current visible range, never a
        // FormattedText/string for every line the user has scrolled through.
        private const int MaxLines = 256;
        private readonly List<FormattedText?> _lines = new();
        private int _firstLine = -1;

        public bool Matches(string currentText, string currentFamily, double currentSize,
            int currentWeight, int currentStyle, TextTrimming currentTrimming,
            double currentWidth, Brush currentBrush, CultureInfo currentCulture)
            => ReferenceEquals(text, currentText)
            && string.Equals(fontFamily, currentFamily, StringComparison.Ordinal)
            && fontSize.Equals(currentSize) && fontWeight == currentWeight && fontStyle == currentStyle
            && trimming == currentTrimming && maxTextWidth.Equals(currentWidth)
            && ReferenceEquals(textBrush, currentBrush) && ReferenceEquals(culture, currentCulture);

        public void BeginVisibleRange(int firstLine)
        {
            if (_firstLine == firstLine) return;
            _lines.Clear();
            _firstLine = firstLine;
        }

        public FormattedText GetLine(int index, TextLine line, double height)
        {
            int slot = index - _firstLine;
            if ((uint)slot < (uint)_lines.Count && _lines[slot] is { } cached &&
                cached.MaxTextHeight.Equals(height) && cached.HasSimpleRenderFormatting &&
                cached.MaxTextWidth.Equals(maxTextWidth) && cached.FontSize.Equals(fontSize) &&
                string.Equals(cached.FontFamily, fontFamily, StringComparison.Ordinal) &&
                cached.FontWeight == fontWeight && cached.FontStyle == fontStyle &&
                cached.FontStretch == 5 && cached.Trimming == trimming &&
                ReferenceEquals(cached.Foreground, textBrush))
                return cached;

            // Retained instances are never rewritten when style/layout changes:
            // a recording or custom context may still hold the previous value.
            var formatted = new FormattedText(text.Substring(line.StartIndex, line.Length), fontFamily, fontSize)
            {
                Foreground = textBrush,
                MaxTextWidth = maxTextWidth,
                MaxTextHeight = height,
                Trimming = trimming,
                FontWeight = fontWeight,
                FontStyle = fontStyle,
            };
            if ((uint)slot < MaxLines)
            {
                while (_lines.Count <= slot) _lines.Add(null);
                _lines[slot] = formatted;
            }
            return formatted;
        }
    }

    private struct TextLine
    {
        public int StartIndex;
        public int Length;

        public TextLine(int startIndex, int length)
        {
            StartIndex = startIndex;
            Length = length;
        }
    }

    #endregion

    #region IME Support

    /// <summary>
    /// Gets whether IME composition is currently active.
    /// </summary>
    internal bool IsImeComposing => _isImeComposing;

    /// <inheritdoc />
    internal bool IsImeAllowed => !IsReadOnly;

    /// <inheritdoc />
    internal Point GetImeCaretPosition()
    {
        return GetCaretScreenPosition();
    }

    /// <inheritdoc />
    internal Rect GetImeCaretRectangle()
    {
        Rect caret = _isImeComposing ? GetImeCompositionCaret(
            ImeTextEncoding.SnapToGraphemeBoundary(_imeCompositionString,
                Math.Clamp(_imeCompositionCursor, 0, _imeCompositionString.Length), forward: false), false) :
            GetActiveCaretRectangle();
        return new Rect(caret.X, caret.Y, 1, caret.Height);
    }

    private Rect GetActiveCaretRectangle()
    {
        int index = Math.Clamp(_caretIndex, 0, Text.Length);
        return _caretHasBackwardAffinity && index > 0 ?
            GetRectFromCharacterIndex(GraphemeClusters.PreviousBoundary(Text, index), true) :
            GetRectFromCharacterIndex(index);
    }

    private Point GetCaretScreenPosition()
    {
        Rect caret = GetImeCaretRectangle();
        return new Point(caret.X, caret.Bottom);
    }

    private float GetImeCompositionWidth(Rect anchor) => TextWrapping == TextWrapping.NoWrap ? float.PositiveInfinity :
        (float)Math.Max(1, GetTextViewportRect().Right - anchor.X);

    private Rect GetImeCompositionCaret(int index, bool trailing)
    {
        Rect anchor = GetRectFromCharacterIndex(Math.Clamp(_imeCompositionStart, 0, Text.Length));
        var rectangle = ImeTextGeometry.GetFormattedCaret(_imeCompositionString, index, trailing, new Point(anchor.X, anchor.Y),
            anchor.Height, FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName,
            FontSize, FontWeight.ToOpenTypeWeight(), FontStyle.ToOpenTypeStyle(), GetImeCompositionWidth(anchor), MeasureTextWidth, owner: this);
        return InputCompositionRect(rectangle, anchor);
    }

    bool IImeSupport.TryGetImeTextRangeGeometry(int start, int length, bool composition, out ImeTextRangeGeometry geometry)
    {
        geometry = default;
        if (composition && !_isImeComposing) return false;
        if (!composition && length == 0 && start == _caretIndex && start >= 0 && start <= Text.Length)
        {
            geometry = new ImeTextRangeGeometry(GetImeCaretRectangle(), start, 0);
            return true;
        }
        if (composition)
        {
            Rect anchor = GetRectFromCharacterIndex(Math.Clamp(_imeCompositionStart, 0, Text.Length));
            if (ImeTextGeometry.TryGetFormattedRange(_imeCompositionString, start, length, new Point(anchor.X, anchor.Y),
                FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName, FontSize,
                FontWeight.ToOpenTypeWeight(), FontStyle.ToOpenTypeStyle(), GetImeCompositionWidth(anchor), out geometry, owner: this))
            {
                geometry = new(InputCompositionRect(geometry.Rectangle, anchor), geometry.Start, geometry.Length);
                return true;
            }
        }
        else if (TryGetImeDocumentGeometry(start, length, out geometry)) return true;
        return ImeTextGeometry.TryGetFirstLineRange(composition ? _imeCompositionString : Text, start, length,
            composition ? GetImeCompositionCaret : GetRectFromCharacterIndex, out geometry);
    }

    private bool TryGetImeDocumentGeometry(int start, int length, out ImeTextRangeGeometry geometry)
    {
        geometry = default;
        if (!ImeTextEncoding.TryNormalizeUtf16Range(Text, start, length, out start, out length)) return false;
        EnsureLinesValid();
        Rect viewport = GetTextViewportRect();
        double lineHeight = Math.Max(1, Math.Round(GetLineHeight()));
        EnsureVisualLineCounts(Math.Max(0, viewport.Width), lineHeight);
        var (lineIndex, column) = GetLineColumnFromCharIndex(start);
        string text = GetLineTextInternal(lineIndex);
        column = Math.Clamp(column, 0, text.Length);
        var origin = new Point(viewport.X - Math.Round(_horizontalOffset), viewport.Y +
            ComputeVerticalContentOffset(viewport.Width, viewport.Height, lineHeight) +
            GetVisualRowsBeforeLogicalLine(lineIndex) * lineHeight - Math.Round(_verticalOffset));
        ImeTextRangeGeometry fragment;
        var aligned = GetMacOSAlignedLayout(text, viewport.Width);
        if (aligned is null)
            origin = new Point(origin.X + GetFallbackLineAlignmentOffset(text, viewport.Width, _lineVisualCounts[lineIndex]), origin.Y);
        if (aligned is not null && text.Length > 0 && aligned.Range((uint)column, (uint)Math.Min(length, text.Length - column), out var nativeRange))
            fragment = new ImeTextRangeGeometry(new Rect(origin.X + nativeRange.X, origin.Y + nativeRange.Y,
                nativeRange.Width, nativeRange.Height), (int)nativeRange.TextPosition, (int)nativeRange.Length);
        else if (!ImeTextGeometry.TryGetFormattedRange(text, column, Math.Min(length, text.Length - column), origin,
            FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName, FontSize,
            FontWeight.ToOpenTypeWeight(), FontStyle.ToOpenTypeStyle(), TextWrapping == TextWrapping.NoWrap ?
            float.PositiveInfinity : (float)Math.Max(1, viewport.Width), out fragment)) return false;
        int actualLength = fragment.Length;
        if (column + actualLength == text.Length && lineIndex + 1 < _lines.Count)
            actualLength += Math.Min(length - actualLength,
                _lines[lineIndex + 1].StartIndex - (_lines[lineIndex].StartIndex + text.Length));
        Rect rect = fragment.Rectangle;
        rect = new Rect(rect.X, origin.Y + InputBodyY(rect.Y - origin.Y, rect.Height), rect.Width, rect.Height);
        double x = Math.Round(rect.X), y = Math.Round(rect.Y);
        geometry = new(new Rect(x, y, Math.Max(0, Math.Round(rect.Right) - x),
            Math.Max(1, Math.Round(rect.Height))), start, actualLength);
        return length == 0 || actualLength > 0;
    }

    bool IImeSupport.TryGetImeCharacterIndex(Point point, bool composition, out int index)
    {
        index = -1;
        if (!GetTextViewportRect().Contains(point)) return false;
        if (!composition)
        {
            index = ImeTextEncoding.SnapToGraphemeBoundary(Text, GetCharacterIndexFromPoint(point, snapToText: true), false);
            return true;
        }
        if (!_isImeComposing) return false;
        Rect anchor = GetRectFromCharacterIndex(Math.Clamp(_imeCompositionStart, 0, Text.Length));
        if (InputEmphasis.Active)
            point = new Point(point.X, anchor.Y + InputEmphasis.NativeY(point.Y - anchor.Y + InputEmphasis.Above, anchor.Height));
        return ImeTextGeometry.TryHitTest(_imeCompositionString, point, new Point(anchor.X, anchor.Y), anchor.Height,
            FontFamily?.GetRenderingSource(this) ?? FrameworkElement.DefaultFontFamilyName,
            FontSize, FontWeight.ToOpenTypeWeight(), FontStyle.ToOpenTypeStyle(), GetImeCompositionWidth(anchor),
            MeasureTextWidth, requireTextBounds: true, out index, owner: this);
    }

    /// <inheritdoc />
    internal void OnImeCompositionStart()
    {
        _isImeComposing = true;
        // The text input event replaces the selection only when the IME commits.
        _imeCompositionStart = _selectionLength > 0 ? _selectionStart : _caretIndex;
        _imeCompositionString = string.Empty;
        _imeCompositionCursor = 0;

        InvalidateVisual();
    }

    /// <inheritdoc />
    internal void OnImeCompositionUpdate(string compositionString, int cursorPosition)
    {
        _imeCompositionString = compositionString;
        _imeCompositionCursor = cursorPosition;
        InvalidateVisual();
    }

    /// <inheritdoc />
    internal void OnImeCompositionEnd(string? resultString)
    {
        ImeTextGeometry.ClearCompositionLayout(this);
        _isImeComposing = false;
        _imeCompositionString = string.Empty;
        _imeCompositionCursor = 0;

        // Result string is already inserted via TextInput event
        InvalidateVisual();
    }

    bool IImeSupport.IsImeAllowed => IsImeAllowed;

    bool IImeSupport.TryGetImeSurroundingText(out ImeSurroundingTextSnapshot snapshot)
        => TryGetImeSurroundingTextCore(out snapshot);

    bool IImeSupport.DeleteImeSurroundingText(int beforeUtf8ByteCount, int afterUtf8ByteCount)
        => DeleteImeSurroundingTextCore(beforeUtf8ByteCount, afterUtf8ByteCount);

    bool IImeSupport.TrySetImeSelection(int start, int length) => TrySetImeSelectionCore(start, length);

    bool IImeSupport.TryReplaceImeText(int start, int length, string text)
    {
        if (IsReadOnly || !ImeTextEncoding.TryNormalizeUtf16Range(Text, start, length, out start, out length))
            return false;
        text = ApplyCharacterCasing(text);
        if (MaxLength > 0)
        {
            int available = Math.Max(0, MaxLength - (Text.Length - length));
            if (text.Length > available)
                text = text[..ImeTextEncoding.SnapToGraphemeBoundary(text, available, forward: false)];
        }
        return TryReplaceImeTextCore(start, length, text);
    }

    Point IImeSupport.GetImeCaretPosition() => GetImeCaretPosition();

    Rect IImeSupport.GetImeCaretRectangle() => GetImeCaretRectangle();

    void IImeSupport.OnImeCompositionStart() => OnImeCompositionStart();

    void IImeSupport.OnImeCompositionUpdate(string compositionString, int cursorPosition)
        => OnImeCompositionUpdate(compositionString, cursorPosition);

    void IImeSupport.OnImeCompositionEnd(string? resultString) => OnImeCompositionEnd(resultString);

    #endregion

    #region Spell Checking

    /// <summary>
    /// Performs spell checking on the text.
    /// </summary>
    internal void PerformSpellCheck()
    {
        if (!IsSpellCheckEnabled || SpellChecker.Default == null || !SpellChecker.Default.IsAvailable)
        {
            _spellingErrors.Clear();
            return;
        }
        var text = Text;
        if (string.IsNullOrEmpty(text))
        {
            _spellingErrors.Clear();
            return;
        }

        var errors = SpellChecker.Default.Check(text);
        _spellingErrors = errors
            .Select(error => error.WithHandlers(ReplaceSpellingError, IgnoreSpellingError))
            .ToList();
        InvalidateVisual();
    }

    /// <summary>
    /// Gets spelling suggestions for the word at the specified position.
    /// </summary>
    /// <param name="position">The character position.</param>
    /// <returns>The spelling error at the position, or null.</returns>
    internal SpellingError? GetSpellingErrorAtPosition(int position)
    {
        foreach (var error in _spellingErrors)
        {
            if (position >= error.StartIndex && position < error.StartIndex + error.Length)
            {
                return error;
            }
        }
        return null;
    }

    /// <summary>
    /// Replaces a misspelled word with a correction.
    /// </summary>
    /// <param name="error">The spelling error.</param>
    /// <param name="correction">The correction to apply.</param>
    internal void ReplaceSpellingError(SpellingError error, string correction)
    {
        if (IsReadOnly)
            return;

        var text = Text;
        if (error.StartIndex >= 0 && error.StartIndex + error.Length <= text.Length)
        {
            // Select the misspelled word
            _selectionStart = error.StartIndex;
            _selectionLength = error.Length;
            _caretIndex = error.StartIndex + error.Length;

            // Replace with correction
            InsertText(correction);
        }
    }

    /// <summary>
    /// Ignores a spelling error for this session.
    /// </summary>
    /// <param name="error">The spelling error to ignore.</param>
    internal void IgnoreSpellingError(SpellingError error)
    {
        SpellChecker.Default?.IgnoreWord(error.Word);
        PerformSpellCheck();
    }

    /// <summary>
    /// Adds a word to the user dictionary.
    /// </summary>
    /// <param name="error">The spelling error containing the word to add.</param>
    internal void AddToDictionary(SpellingError error)
    {
        SpellChecker.Default?.AddToDictionary(error.Word);
        PerformSpellCheck();
    }

    #endregion

    #region Auto-Formatting

    /// <summary>
    /// Detects formatted regions (URLs, emails, etc.) in the text.
    /// </summary>
    internal void DetectFormattedRegions()
    {
        if (!DetectUrls)
        {
            _formattedRegions.Clear();
            return;
        }

        var formatter = TextInputFormatter.Default;
        formatter.DetectUrls = DetectUrls;
        formatter.DetectEmails = DetectUrls;
        formatter.DetectPhoneNumbers = DetectUrls;
        formatter.DetectDates = DetectUrls;

        var regions = formatter.DetectFormattedRegions(Text);
        _formattedRegions = regions.ToList();
    }

    /// <summary>
    /// Gets the formatted region at the specified position.
    /// </summary>
    /// <param name="position">The character position.</param>
    /// <returns>The formatted region at the position, or null.</returns>
    internal FormattedRegion? GetFormattedRegionAtPosition(int position)
    {
        foreach (var region in _formattedRegions)
        {
            if (position >= region.StartIndex && position < region.StartIndex + region.Length)
            {
                return region;
            }
        }
        return null;
    }

    #endregion
}

/// <summary>
/// Specifies how the undo stack is affected by a text change.
/// </summary>
public enum UndoAction
{
    /// <summary>
    /// No undo action.
    /// </summary>
    None = 0,

    /// <summary>
    /// The undo action should be merged with the previous action.
    /// </summary>
    Merge = 1,

    /// <summary>
    /// The change was caused by an undo operation.
    /// </summary>
    Undo = 2,

    /// <summary>
    /// The change was caused by a redo operation.
    /// </summary>
    Redo = 3,

    /// <summary>
    /// The undo stack should be cleared.
    /// </summary>
    Clear = 4,

    /// <summary>
    /// A new undo unit should be created.
    /// </summary>
    Create = 5,
}

/// <summary>
/// Provides data for the TextChanged event.
/// </summary>
public class TextChangedEventArgs : RoutedEventArgs
{
    private static readonly ICollection<TextChange> s_emptyChanges = Array.Empty<TextChange>();

    /// <summary>
    /// Initializes a new instance with the specified undo action.
    /// </summary>
    public TextChangedEventArgs(RoutedEvent id, UndoAction action)
        : this(id, action, s_emptyChanges)
    {
    }

    /// <summary>
    /// Initializes a new instance with the changed text ranges.
    /// </summary>
    public TextChangedEventArgs(RoutedEvent id, UndoAction action, ICollection<TextChange> changes)
        : base(id ?? throw new ArgumentNullException(nameof(id)))
    {
        ValidateUndoAction(action, nameof(action));
        UndoAction = action;
        Changes = changes;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TextChangedEventArgs"/> class.
    /// </summary>
    public TextChangedEventArgs(RoutedEvent routedEvent, object source)
        : base(routedEvent, source)
    {
        Changes = s_emptyChanges;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TextChangedEventArgs"/> class with the specified undo action.
    /// </summary>
    public TextChangedEventArgs(RoutedEvent routedEvent, object source, UndoAction undoAction)
        : base(routedEvent, source)
    {
        ValidateUndoAction(undoAction, nameof(undoAction));
        UndoAction = undoAction;
        Changes = s_emptyChanges;
    }

    /// <summary>
    /// Gets the undo action associated with this text change.
    /// </summary>
    public UndoAction UndoAction { get; }

    /// <summary>
    /// Gets the changed text ranges, ordered by document offset.
    /// </summary>
    public ICollection<TextChange> Changes { get; }

    protected override void InvokeEventHandler(Delegate handler, object target)
    {
        if (handler is TextChangedEventHandler textChangedHandler)
        {
            textChangedHandler(target, this);
            return;
        }

        base.InvokeEventHandler(handler, target);
    }

    private static void ValidateUndoAction(UndoAction action, string parameterName)
    {
        if (action < UndoAction.None || action > UndoAction.Create)
        {
            throw new System.ComponentModel.InvalidEnumArgumentException(
                parameterName,
                (int)action,
                typeof(UndoAction));
        }
    }
}

/// <summary>
/// Delegate for handling TextChanged events.
/// </summary>
public delegate void TextChangedEventHandler(object sender, TextChangedEventArgs e);
