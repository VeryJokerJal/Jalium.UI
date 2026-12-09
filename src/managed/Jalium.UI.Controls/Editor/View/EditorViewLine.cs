using System.Globalization;
using Jalium.UI.Interop;
using Jalium.UI.Media;

namespace Jalium.UI.Controls.Editor;

/// <summary>
/// Cached rendering data for a single visible line in the editor viewport.
/// </summary>
internal sealed class EditorViewLine
{
    private const int MaxCachedTextRuns = 256;
    private FormattedText?[]? _textRuns;
    private CultureInfo? _textRunCulture;
    private FormattedText? _lineNumberText;
    private (int ContextGeneration, long FontEpoch, CultureInfo? Culture) _lineNumberMeasurement;
    private Dictionary<(int Position, bool Trailing), double>? _nativeCaretAdvances;
    private long _geometryFontEpoch;

    /// <summary>
    /// Gets the 1-based document line number.
    /// </summary>
    public int LineNumber { get; }

    /// <summary>
    /// Gets the document offset of this line's start.
    /// </summary>
    public int DocumentOffset { get; set; }

    /// <summary>
    /// Gets the length of this line's content.
    /// </summary>
    public int Length { get; set; }

    /// <summary>
    /// Gets or sets the Y position of this line in the viewport.
    /// </summary>
    public double Y { get; set; }

    /// <summary>
    /// Gets or sets whether this line is collapsed due to folding.
    /// </summary>
    public bool IsCollapsed { get; set; }

    /// <summary>
    /// Gets or sets the syntax highlighting data for this line.
    /// </summary>
    public HighlightedLine? Highlighting { get; set; }

    /// <summary>
    /// Gets or sets whether highlighting needs to be recalculated.
    /// </summary>
    public bool IsHighlightingDirty { get; set; } = true;

    /// <summary>
    /// Gets the cached prefix widths (column -> pixel width) for this line.
    /// </summary>
    public Dictionary<int, double> PrefixWidths { get; } = [];

    // Native bidi advances and prefix widths answer different queries.
    public Dictionary<(int Position, bool Trailing), double> NativeCaretAdvances => _nativeCaretAdvances ??= [];

    /// <summary>
    /// Gets the line text used for prefix-width cache generation.
    /// </summary>
    public string? GeometryText { get; private set; }

    /// <summary>
    /// Gets the font family used for prefix-width cache generation.
    /// </summary>
    public string? GeometryFontFamily { get; private set; }

    /// <summary>
    /// Gets the font size used for prefix-width cache generation.
    /// </summary>
    public double GeometryFontSize { get; private set; }

    public EditorViewLine(int lineNumber)
    {
        LineNumber = lineNumber;
    }

    public Span<FormattedText?> PrepareTextRuns(int count)
    {
        int cacheCount = Math.Min(count, MaxCachedTextRuns);
        var culture = CultureInfo.CurrentCulture;
        if (_textRuns?.Length != cacheCount || !ReferenceEquals(_textRunCulture, culture))
        {
            _textRuns = cacheCount == 0 ? [] : new FormattedText?[cacheCount];
            _textRunCulture = culture;
        }
        return _textRuns;
    }

    public FormattedText GetLineNumberText(string fontFamily, double fontSize, Brush foreground)
    {
        var context = RenderContext.Current;
        int generation = context is { IsValid: true } ? context.Generation : 0;
        var culture = CultureInfo.CurrentCulture;
        var measurement = (generation, TextMeasurement.FontCacheEpoch, culture);
        if (_lineNumberMeasurement == measurement && _lineNumberText is { } cached &&
            cached.FontFamily == fontFamily && cached.FontSize == fontSize && ReferenceEquals(cached.Foreground, foreground))
        {
            return cached;
        }

        var text = new FormattedText(LineNumber.ToString(culture), fontFamily, fontSize) { Foreground = foreground };
        if (TextMeasurement.MeasureText(text) || generation == 0)
        {
            _lineNumberText = text;
            _lineNumberMeasurement = measurement;
        }
        return text;
    }

    /// <summary>
    /// Invalidates the highlighting data.
    /// </summary>
    public void InvalidateHighlighting()
    {
        Highlighting = null;
        IsHighlightingDirty = true;
    }

    /// <summary>
    /// Invalidates cached text geometry for this line.
    /// </summary>
    public void InvalidateGeometry()
    {
        PrefixWidths.Clear();
        _nativeCaretAdvances?.Clear();
        GeometryText = null;
        GeometryFontFamily = null;
        GeometryFontSize = 0;
    }

    /// <summary>
    /// Ensures the geometry cache context matches the current line text and font settings.
    /// </summary>
    public void EnsureGeometryContext(string lineText, string fontFamily, double fontSize, long fontEpoch)
    {
        if (string.Equals(GeometryText, lineText, StringComparison.Ordinal) &&
            string.Equals(GeometryFontFamily, fontFamily, StringComparison.Ordinal) &&
            Math.Abs(GeometryFontSize - fontSize) <= 0.001 && _geometryFontEpoch == fontEpoch)
        {
            return;
        }

        InvalidateGeometry();
        GeometryText = lineText;
        GeometryFontFamily = fontFamily;
        GeometryFontSize = fontSize;
        _geometryFontEpoch = fontEpoch;
        PrefixWidths[0] = 0;
    }
}
