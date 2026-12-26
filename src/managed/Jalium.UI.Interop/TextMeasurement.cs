using Jalium.UI.Styling;
using System.Collections.Concurrent;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Media;

namespace Jalium.UI.Interop;

/// <summary>
/// Provides text measurement services using native DirectWrite font metrics.
/// </summary>
public static partial class TextMeasurement
{
    /// <summary>
    /// Builds an opaque, reusable font source for <see cref="FormattedText"/>, line layout, and hit testing.
    /// Enables or disables standard and contextual ligatures and contextual alternates. Required shaping
    /// features for complex scripts remain active. Keep the original family for display or persistence.
    /// </summary>
    public static string GetLigatureFontSource(string fontFamily, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(fontFamily);
        uint flag = enabled ? 1u : 0u;
        return FontFeatureRenderingSource.Wrap(fontFamily,
        [
            new FontFeature(FontFeature.TagOf("calt"), flag),
            new FontFeature(FontFeature.TagOf("clig"), flag),
            new FontFeature(FontFeature.TagOf("liga"), flag)
        ]);
    }

    // Cache text formats to avoid recreating them for every measurement.
    // Keep this bounded to prevent unbounded native memory growth over long sessions.
    private const int MaxFormatCacheEntries = 256;

    private sealed class FormatCacheEntry
    {
        public FormatCacheEntry(NativeTextFormat format, LinkedListNode<FormatKey> lruNode)
        {
            Format = format;
            LruNode = lruNode;
        }

        public NativeTextFormat Format { get; }
        public LinkedListNode<FormatKey> LruNode { get; }
    }

    private readonly struct FormatKey : IEquatable<FormatKey>
    {
        public FormatKey(int contextGeneration, string fontFamily, float fontSize, int fontWeight, int fontStyle, bool noWrap, bool paragraph = false)
        {
            ContextGeneration = contextGeneration;
            FontFamily = fontFamily;
            // Preserve the former "0.###" string-key coalescing without
            // allocating the formatted string on every warm lookup. Paragraphs
            // retain exact sizes and use a separate cache entry from mutable
            // measurement formats.
            FontSize = paragraph ? fontSize : MathF.Round(fontSize, 3);
            FontWeight = fontWeight;
            FontStyle = fontStyle;
            NoWrap = noWrap;
            Paragraph = paragraph;
        }

        private int ContextGeneration { get; }
        private string FontFamily { get; }
        private float FontSize { get; }
        private int FontWeight { get; }
        private int FontStyle { get; }
        private bool NoWrap { get; }
        private bool Paragraph { get; }

        public bool Equals(FormatKey other) =>
            ContextGeneration == other.ContextGeneration &&
            FontSize.Equals(other.FontSize) &&
            FontWeight == other.FontWeight &&
            FontStyle == other.FontStyle && NoWrap == other.NoWrap && Paragraph == other.Paragraph &&
            string.Equals(FontFamily, other.FontFamily, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is FormatKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(ContextGeneration);
            hash.Add(FontFamily, StringComparer.Ordinal);
            hash.Add(FontSize);
            hash.Add(FontWeight);
            hash.Add(FontStyle);
            hash.Add(NoWrap);
            hash.Add(Paragraph);
            return hash.ToHashCode();
        }
    }

    private static readonly Dictionary<FormatKey, FormatCacheEntry> _formatCache = new();
    private static readonly LinkedList<FormatKey> _lruKeys = new();
    private static readonly object _lock = new();
    // CreateTextFormat 失败负缓存（key → 失败时刻 TickCount64，受 _lock 保护）。文本测量是每帧热路径：
    // 一个持续失败的字体配置若不记录，就会每帧重复 P/Invoke + 抛异常 + 静默吞掉，既卡顿又零证据。
    // 记录后：冷却期内直接返回 null（走近似度量回退），冷却期后允许一次重试；首次失败按 key 打一条
    // Debug.WriteLine 日志（含字体族/字号/异常消息），重试再失败不重复打。key 含 context.Generation
    // （见 BuildCacheKey），因此渲染上下文换代后负缓存自然失效、新上下文可重新尝试真实创建。
    private const int MaxFailedFormatEntries = 64;
    private const long FailedFormatRetryDelayMs = 5000;
    private static readonly Dictionary<FormatKey, long> _failedFormatKeys = new();
    // Immutable published snapshot for warm reads. Text measurement is a layout hot path, and
    // taking the format-cache monitor for every TextBlock made virtualized scrolling serialize
    // behind unrelated text work. Misses retain the bounded LRU under _lock.
    private static Dictionary<FormatKey, NativeTextFormat> _formatReadCache = new();

    // 字体度量（行高 / ascent / descent / baseline 等）对固定 (字体族, 字号, 粗细, 样式) 是常量，
    // 但底层 GetFontMetrics 每次都 P/Invoke 进 DirectWrite。TextBlock.OnRender / MeasureOverride 每帧
    // 都会调 GetLineHeight/GetFontMetrics（无结果缓存），在 UI 控件密集（如设置面板上百个 TextBlock）
    // 且首帧布局多轮迭代时，会堆出几千~上万次 native 调用 → 明显卡顿。这里按配置缓存度量结果，
    // 把重复调用降为一次 O(1) 字典命中（度量是常量，缓存安全；上限防止长会话无界增长）。
    private const int MaxMetricsCacheEntries = 512;

    private readonly struct FontMetricsKey : IEquatable<FontMetricsKey>
    {
        public FontMetricsKey(
            int contextGeneration,
            string fontFamily,
            double fontSize,
            int fontWeight,
            int fontStyle)
        {
            ContextGeneration = contextGeneration;
            FontFamily = fontFamily;
            FontSize = fontSize;
            FontWeight = fontWeight;
            FontStyle = fontStyle;
        }

        private int ContextGeneration { get; }
        private string FontFamily { get; }
        private double FontSize { get; }
        private int FontWeight { get; }
        private int FontStyle { get; }

        public bool Equals(FontMetricsKey other) =>
            ContextGeneration == other.ContextGeneration &&
            FontSize.Equals(other.FontSize) &&
            FontWeight == other.FontWeight &&
            FontStyle == other.FontStyle &&
            string.Equals(FontFamily, other.FontFamily, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is FontMetricsKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(ContextGeneration);
            hash.Add(FontFamily, StringComparer.Ordinal);
            hash.Add(FontSize);
            hash.Add(FontWeight);
            hash.Add(FontStyle);
            return hash.ToHashCode();
        }
    }

    internal static long MetricsCacheEpoch => Volatile.Read(ref _metricsCacheState).Epoch;

    private sealed class MetricsCacheState
    {
        public MetricsCacheState(long epoch, Dictionary<FontMetricsKey, TextMetrics> entries)
        {
            Epoch = epoch;
            Entries = entries;
        }

        internal long Epoch { get; }
        internal Dictionary<FontMetricsKey, TextMetrics> Entries { get; }
    }

    // Published dictionaries are never mutated. Warm hits are therefore a plain
    // lock-free dictionary lookup; rare misses copy and publish under the gate.
    private static readonly object _metricsWriteLock = new();
    private static MetricsCacheState _metricsCacheState = new(0, new());

    // 文本「测量结果」缓存。MeasureText 之前对每个 (文本, 字体, 字号, 粗细, 样式, 约束) 都要 P/Invoke 进
    // DirectWrite 做一次完整的 CreateTextLayout + 整形（昂贵）。虚拟化大列表滚动时，每个新实例化的行单元
    // 都会冷测量，回滚或重复文本更是反复测量同一串。这里按完整测量签名缓存 TextMetrics 结果：命中即 O(1)
    // 返回，免去 DWrite 整形。键用 struct 避免命中路径分配字符串；LRU 有界，唯一文本不会无界增长。
    private const int MaxMeasureCacheEntries = 8192;

    private readonly struct MeasureKey : IEquatable<MeasureKey>
    {
        public readonly int ContextGeneration;
        public readonly string Text;
        public readonly string FontFamily;
        public readonly float FontSize;
        public readonly int FontWeight;
        public readonly int FontStyle;
        public readonly float MaxWidth;
        public readonly float MaxHeight;
        public readonly bool NoWrap;

        public MeasureKey(int contextGeneration, string text, string fontFamily, float fontSize, int fontWeight, int fontStyle,
            float maxWidth, float maxHeight, bool noWrap)
        {
            ContextGeneration = contextGeneration;
            Text = text;
            FontFamily = fontFamily;
            FontSize = fontSize;
            FontWeight = fontWeight;
            FontStyle = fontStyle;
            MaxWidth = maxWidth;
            MaxHeight = maxHeight;
            NoWrap = noWrap;
        }

        public bool Equals(MeasureKey other) =>
            ContextGeneration == other.ContextGeneration
            && FontSize == other.FontSize
            && FontWeight == other.FontWeight
            && FontStyle == other.FontStyle
            && MaxWidth == other.MaxWidth
            && MaxHeight == other.MaxHeight && NoWrap == other.NoWrap
            && string.Equals(FontFamily, other.FontFamily, StringComparison.Ordinal)
            && string.Equals(Text, other.Text, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is MeasureKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(ContextGeneration);
            hash.Add(Text, StringComparer.Ordinal);
            hash.Add(FontFamily, StringComparer.Ordinal);
            hash.Add(FontSize);
            hash.Add(FontWeight);
            hash.Add(FontStyle);
            hash.Add(MaxWidth);
            hash.Add(MaxHeight);
            hash.Add(NoWrap);
            return hash.ToHashCode();
        }
    }

    private sealed class MeasureCacheEntry
    {
        public MeasureCacheEntry(TextMetrics metrics, LinkedListNode<MeasureKey> lruNode)
        {
            Metrics = metrics;
            LruNode = lruNode;
        }

        public TextMetrics Metrics { get; }
        public LinkedListNode<MeasureKey> LruNode { get; }
    }

    private static readonly ConcurrentDictionary<MeasureKey, MeasureCacheEntry> _measureCache = new();
    private static readonly LinkedList<MeasureKey> _measureLruKeys = new();
    private static readonly object _measureLock = new();
    private static long _measureCacheEpoch;
    [ThreadStatic]
    private static int t_measureCacheHits;

    /// <summary>
    /// Measures text and populates the FormattedText with accurate metrics.
    /// Uses DirectWrite for WPF-style text measurement with actual font metrics.
    /// </summary>
    /// <param name="formattedText">The formatted text to measure.</param>
    /// <returns>True if native measurement was used; false if fallback was used.</returns>
    public static bool MeasureText(FormattedText formattedText)
    {
        if (formattedText == null || string.IsNullOrEmpty(formattedText.Text))
        {
            return false;
        }

        if (formattedText.FontSize == 0)
        {
            formattedText.Width = 0;
            formattedText.WidthIncludingTrailingWhitespace = 0;
            formattedText.Height = 0;
            formattedText.LineHeight = 0;
            formattedText.Ascent = 0;
            formattedText.Descent = 0;
            formattedText.LineGap = 0;
            formattedText.Baseline = 0;
            formattedText.IsMeasured = false;
            return false;
        }

        var context = RenderContext.Current;
        if (context == null || !context.IsValid)
        {
            // No render context available, use approximate measurement
            ApproximateMeasurement(formattedText);
            return false;
        }

        var fontFamily = Jalium.UI.Styling.CssFontFaces.MaterializeSource(
            FontWidthRenderingSource.ForFormattedText(formattedText.FontFamily ?? string.Empty, formattedText.FontStretch), formattedText.Text);
        // Determine max width/height for measurement
        var maxWidth = formattedText.MaxTextWidth;
        var maxHeight = formattedText.MaxTextHeight;

        bool noWrap = IsMacOSUnboundedWidth((float)maxWidth) || OperatingSystem.IsMacOS() && maxWidth <= 0;
        if (!float.IsFinite((float)maxWidth) || maxWidth <= 0) maxWidth = 100000;
        if (!float.IsFinite((float)maxHeight) || maxHeight <= 0) maxHeight = 100000;
        // A measured result belongs to the render context that produced it.
        // Warm hits can be applied without looking up a native font handle.
        var measureKey = new MeasureKey(
            context.Generation,
            formattedText.Text,
            fontFamily,
            (float)formattedText.FontSize,
            formattedText.FontWeight,
            formattedText.FontStyle,
            (float)maxWidth,
            (float)maxHeight, noWrap);

        if (_measureCache.TryGetValue(measureKey, out var cachedEntry))
        {
            // Warm measurement hits must not wait behind another thread's cache
            // insertion/trim. Refresh LRU order periodically and only when the
            // maintenance gate is immediately available; skipping one touch can
            // at worst make eviction order approximate, never change metrics.
            if ((unchecked(++t_measureCacheHits) & 31) == 0 &&
                Monitor.TryEnter(_measureLock))
            {
                try
                {
                    if (_measureCache.TryGetValue(measureKey, out var currentEntry) &&
                        ReferenceEquals(currentEntry, cachedEntry) &&
                        ReferenceEquals(cachedEntry.LruNode.List, _measureLruKeys))
                    {
                        TouchMeasureKey(cachedEntry.LruNode);
                    }
                }
                finally
                {
                    Monitor.Exit(_measureLock);
                }
            }

            ApplyMetrics(formattedText, cachedEntry.Metrics);
            return true;
        }

        // Only misses need an epoch. Warm result hits above keep their existing
        // lock-free path and allocation profile.
        var capturedMeasureEpoch = Volatile.Read(ref _measureCacheEpoch);
        var format = GetOrCreateFormat(context, fontFamily, (float)formattedText.FontSize,
            formattedText.FontWeight, formattedText.FontStyle, noWrap);
        if (format == null || !TryInvokeFormatWithDisposedRetry(
                context,
                fontFamily,
                (float)formattedText.FontSize,
                formattedText.FontWeight,
                formattedText.FontStyle,
                format,
                (Text: formattedText.Text, MaxWidth: (float)maxWidth, MaxHeight: (float)maxHeight),
                static (candidate, request) => NormalizeTrailingWhitespaceMetrics(
                    candidate,
                    request.Text,
                    request.MaxWidth,
                    request.MaxHeight),
                out var metrics, noWrap))
        {
            ApproximateMeasurement(formattedText);
            return false;
        }

        lock (_measureLock)
        {
            if (_measureCacheEpoch == capturedMeasureEpoch &&
                !_measureCache.ContainsKey(measureKey))
            {
                var lruNode = _measureLruKeys.AddLast(measureKey);
                _measureCache[measureKey] = new MeasureCacheEntry(metrics, lruNode);
                TrimMeasureCacheIfNeeded();
            }
        }

        ApplyMetrics(formattedText, metrics);
        return true;
    }

    private static void ApplyMetrics(FormattedText formattedText, TextMetrics metrics)
    {
        var widthIncludingTrailingWhitespace = Math.Max(
            metrics.Width,
            metrics.WidthIncludingTrailingWhitespace);
        formattedText.Width = metrics.Width;
        formattedText.WidthIncludingTrailingWhitespace = widthIncludingTrailingWhitespace;
        formattedText.Height = metrics.Height;
        formattedText.LineHeight = metrics.LineHeight;
        formattedText.Ascent = metrics.Ascent;
        formattedText.Descent = metrics.Descent;
        formattedText.LineGap = metrics.LineGap;
        formattedText.Baseline = metrics.Baseline;
        formattedText.LineCount = (int)metrics.LineCount;
        formattedText.IsMeasured = true;
    }

    private static TextMetrics NormalizeTrailingWhitespaceMetrics(
        NativeTextFormat format,
        string text,
        float maxWidth,
        float maxHeight)
    {
        var metrics = format.MeasureText(text, maxWidth, maxHeight);
        var trailingStart = text.Length;
        while (trailingStart > 0 && IsTrailingLayoutWhitespace(text[trailingStart - 1]))
        {
            trailingStart--;
        }

        if (trailingStart == text.Length ||
            metrics.WidthIncludingTrailingWhitespace > metrics.Width)
        {
            return metrics;
        }

        // Older native binaries and backends that expose only one width report
        // the trailing-space-inclusive value in Width. Recover WPF's trimmed
        // Width without penalizing updated backends, which return two distinct
        // values and leave through the fast path above.
        var widthIncludingTrailingWhitespace = Math.Max(
            metrics.Width,
            metrics.WidthIncludingTrailingWhitespace);
        metrics.Width = trailingStart == 0
            ? 0
            : format.MeasureText(text[..trailingStart], maxWidth, maxHeight).Width;
        metrics.WidthIncludingTrailingWhitespace = widthIncludingTrailingWhitespace;
        return metrics;
    }

    private static bool IsTrailingLayoutWhitespace(char value)
    {
        return value is not '\r' and not '\n' and not '\u00A0' and not '\u202F' and not '\u2060' and not '\uFEFF' &&
               char.IsWhiteSpace(value);
    }

    private static void TouchMeasureKey(LinkedListNode<MeasureKey> node)
    {
        if (!ReferenceEquals(node, _measureLruKeys.Last))
        {
            _measureLruKeys.Remove(node);
            _measureLruKeys.AddLast(node);
        }
    }

    private static void TrimMeasureCacheIfNeeded()
    {
        // Insertions, evictions and clears update both collections under
        // _measureLock. The LRU count is exact here and avoids acquiring every
        // ConcurrentDictionary stripe lock just to check the capacity.
        while (_measureLruKeys.Count > MaxMeasureCacheEntries && _measureLruKeys.First is { } oldest)
        {
            _measureLruKeys.RemoveFirst();
            _measureCache.TryRemove(oldest.Value, out _);
        }
    }

    /// <summary>
    /// Gets font metrics for a specific font configuration without measuring text.
    /// Useful for determining line height before text content is known.
    /// </summary>
    /// <param name="fontFamily">The font family name.</param>
    /// <param name="fontSize">The font size in DIPs.</param>
    /// <param name="fontWeight">The font weight (400 = normal, 700 = bold).</param>
    /// <param name="fontStyle">The font style (0 = normal, 1 = italic, 2 = oblique).</param>
    /// <returns>Text metrics containing font information.</returns>
    public static TextMetrics GetFontMetrics(string fontFamily, double fontSize, int fontWeight = 400, int fontStyle = 0)
    {
        if (fontSize == 0) return default;
        fontFamily = Jalium.UI.Styling.CssFontFaces.MaterializeSource(fontFamily ?? string.Empty, null);
        // 先查度量缓存（按配置常量缓存，命中即 O(1) 返回，免去每帧 native DWrite 调用）。
        // Capture the cache state before the context. RenderContext replacement
        // publishes the new context before clearing text caches, so an in-flight
        // lookup can at worst populate a retired cache epoch.
        var capturedState = Volatile.Read(ref _metricsCacheState);
        var context = RenderContext.Current;
        FontMetricsKey key = default;
        if (context != null)
        {
            key = new FontMetricsKey(
                context.Generation,
                fontFamily,
                fontSize,
                fontWeight,
                fontStyle);
            if (capturedState.Entries.TryGetValue(key, out var hit))
            {
                return hit;
            }
        }

        if (context == null || !context.IsValid)
        {
            // 无渲染上下文：返回近似度量，且不缓存（上下文稍后可能就绪，下次应走真实度量）。
            return new TextMetrics
            {
                LineHeight = (float)(fontSize * 1.2),
                Ascent = (float)fontSize,
                Descent = (float)(fontSize * 0.2),
                LineGap = 0,
                Baseline = (float)fontSize
            };
        }

        var format = GetOrCreateFormat(context, fontFamily, (float)fontSize, fontWeight, fontStyle);
        if (!TryInvokeFormatWithDisposedRetry(
                context,
                fontFamily,
                (float)fontSize,
                fontWeight,
                fontStyle,
                format,
                state: 0,
                static (candidate, _) => candidate.GetFontMetrics(),
                out var metrics))
        {
            return new TextMetrics
            {
                LineHeight = (float)(fontSize * 1.2),
                Ascent = (float)fontSize,
                Descent = (float)(fontSize * 0.2),
                LineGap = 0,
                Baseline = (float)fontSize
            };
        }

        lock (_metricsWriteLock)
        {
            // 上限保护：配置种类极少（一个 UI 通常就几种字体×字号），正常远不到上限；满了就不再增长。
            var currentState = Volatile.Read(ref _metricsCacheState);

            // ClearCache published a newer epoch while native metrics were being
            // resolved. Never repopulate it from this stale operation.
            if (currentState.Epoch != capturedState.Epoch)
            {
                return metrics;
            }

            if (currentState.Entries.TryGetValue(key, out var winner))
            {
                return winner;
            }

            if (currentState.Entries.Count >= MaxMetricsCacheEntries)
            {
                return metrics;
            }

            var nextEntries = new Dictionary<FontMetricsKey, TextMetrics>(currentState.Entries)
            {
                [key] = metrics
            };
            Volatile.Write(
                ref _metricsCacheState,
                new MetricsCacheState(currentState.Epoch, nextEntries));
        }
        return metrics;
    }

    /// <summary>
    /// Gets the natural line height for a font.
    ///
    /// <para>
    /// Normally this is the font's own <c>LineHeight</c> (ascent + descent + line gap). But that
    /// value is a TYPOGRAPHIC recommendation, not a promise about ink: where the glyphs actually
    /// end is <c>Baseline + Descent</c> — the baseline's offset from the top of the box plus how
    /// far ink reaches below it. For most families the recommendation is the larger of the two and
    /// nothing changes; when it is not, a box sized to the recommendation is SHORTER than the text
    /// drawn inside it, and every consumer inherits the error — the layout slot, any clip derived
    /// from RenderSize, and any container that sizes to the TextBlock. The visible symptom is
    /// flat-bottomed descenders (g / y / p) that get worse as the font size grows.
    /// </para>
    ///
    /// <para>
    /// So the line box is the max of the two. This is a measurement fix, not a padding fudge:
    /// callers keep getting one number that is simply now guaranteed to contain the glyphs.
    /// </para>
    /// </summary>
    /// <param name="fontFamily">The font family name.</param>
    /// <param name="fontSize">The font size in DIPs.</param>
    /// <param name="fontWeight">The font weight (400 = normal, 700 = bold).</param>
    /// <param name="fontStyle">The font style (0 = normal, 1 = italic, 2 = oblique).</param>
    /// <returns>The natural line height in DIPs.</returns>
    public static double GetLineHeight(string fontFamily, double fontSize, int fontWeight = 400, int fontStyle = 0)
        => GetLineHeight(GetFontMetrics(fontFamily, fontSize, fontWeight, fontStyle));

    internal static double GetLineHeight(in TextMetrics metrics)
    {
        // 墨迹底边 = 基线到盒顶的距离 + 基线以下的降部。
        var inkBottom = metrics.Baseline + metrics.Descent;
        return metrics.LineHeight >= inkBottom ? metrics.LineHeight : inkBottom;
    }

    /// <summary>
    /// Hit-tests a point against a text layout to determine the character at that position.
    /// Uses DirectWrite's native hit testing for pixel-accurate results.
    /// </summary>
    /// <param name="text">The full text to test against.</param>
    /// <param name="fontFamily">The font family name.</param>
    /// <param name="fontSize">The font size in DIPs.</param>
    /// <param name="pointX">The X coordinate to test.</param>
    /// <param name="result">The hit test result.</param>
    /// <returns>True if the hit test succeeded; false if native context is unavailable.</returns>
    public static bool HitTestPoint(string text, string fontFamily, double fontSize, float pointX, out TextHitTestResult result)
        => HitTestPointWrapped(text, fontFamily, fontSize, 400, 0, float.PositiveInfinity, pointX, 0, out result);

    /// <summary>
    /// Wrap-aware variant of <see cref="HitTestPoint"/>. Pass the same
    /// <paramref name="maxWidth"/> the renderer uses so (pointX, pointY) is
    /// interpreted inside the wrapped layout — this is what makes mouse drag
    /// selection land on the character the user actually clicked when the
    /// paragraph has wrapped to multiple visual rows.
    /// </summary>
    public static bool HitTestPointWrapped(
        string text,
        string fontFamily,
        double fontSize,
        int fontWeight,
        int fontStyle,
        float maxWidth,
        float pointX,
        float pointY,
        out TextHitTestResult result)
    {
        result = default;
        if (string.IsNullOrEmpty(text))
            return false;

        var context = RenderContext.Current;
        if (context == null || !context.IsValid)
            return false;

        if (float.IsNaN(maxWidth) || float.IsNegativeInfinity(maxWidth)) return false;
        fontFamily = Jalium.UI.Styling.CssFontFaces.MaterializeSource(fontFamily, text);
        bool noWrap = IsMacOSUnboundedWidth(maxWidth);
        if (float.IsPositiveInfinity(maxWidth)) maxWidth = 100000;
        var format = GetOrCreateFormat(context, fontFamily, (float)fontSize, fontWeight, fontStyle, noWrap);
        if (!TryInvokeFormatWithDisposedRetry(
                context,
                fontFamily,
                (float)fontSize,
                fontWeight,
                fontStyle,
                format,
                (Text: text, MaxWidth: maxWidth, MaxHeight: 100000f, PointX: pointX, PointY: pointY),
                static (candidate, request) =>
                {
                    var success = candidate.HitTestPoint(
                        request.Text,
                        request.MaxWidth,
                        request.MaxHeight,
                        request.PointX,
                        request.PointY,
                        out var hit);
                    return (Success: success, Result: hit);
                },
                out var invocation, noWrap))
        {
            return false;
        }

        result = invocation.Result;
        return invocation.Success;
    }

    /// <summary>
    /// Gets the caret X position for a given character index within a text layout.
    /// Uses DirectWrite's native hit testing for pixel-accurate results.
    /// </summary>
    /// <param name="text">The full text of the layout.</param>
    /// <param name="fontFamily">The font family name.</param>
    /// <param name="fontSize">The font size in DIPs.</param>
    /// <param name="textPosition">The character index.</param>
    /// <param name="isTrailingHit">If true, returns the trailing edge of the character; otherwise the leading edge.</param>
    /// <param name="result">The hit test result with caret position.</param>
    /// <returns>True if the query succeeded; false if native context is unavailable.</returns>
    public static bool HitTestTextPosition(string text, string fontFamily, double fontSize, uint textPosition, bool isTrailingHit, out TextHitTestResult result)
        => HitTestTextPositionWrapped(text, fontFamily, fontSize, 400, 0, float.PositiveInfinity, textPosition, isTrailingHit, out result);

    /// <summary>
    /// Wrap-aware variant of <see cref="HitTestTextPosition"/>. Passing the
    /// same <paramref name="maxWidth"/> the renderer uses gives back the
    /// caret (x, y) inside the wrapped layout, so callers can paint per-row
    /// selection / caret rectangles that line up with the glyphs as the user
    /// actually sees them.
    /// </summary>
    public static bool HitTestTextPositionWrapped(
        string text,
        string fontFamily,
        double fontSize,
        int fontWeight,
        int fontStyle,
        float maxWidth,
        uint textPosition,
        bool isTrailingHit,
        out TextHitTestResult result)
    {
        result = default;
        if (string.IsNullOrEmpty(text))
            return false;

        var context = RenderContext.Current;
        if (context == null || !context.IsValid)
            return false;

        if (float.IsNaN(maxWidth) || float.IsNegativeInfinity(maxWidth)) return false;
        fontFamily = Jalium.UI.Styling.CssFontFaces.MaterializeSource(fontFamily, text);
        bool noWrap = IsMacOSUnboundedWidth(maxWidth);
        if (float.IsPositiveInfinity(maxWidth)) maxWidth = 100000;
        var format = GetOrCreateFormat(context, fontFamily, (float)fontSize, fontWeight, fontStyle, noWrap);
        if (!TryInvokeFormatWithDisposedRetry(
                context,
                fontFamily,
                (float)fontSize,
                fontWeight,
                fontStyle,
                format,
                (Text: text, MaxWidth: maxWidth, MaxHeight: 100000f, TextPosition: textPosition, IsTrailingHit: isTrailingHit),
                static (candidate, request) =>
                {
                    var success = candidate.HitTestTextPosition(
                        request.Text,
                        request.MaxWidth,
                        request.MaxHeight,
                        request.TextPosition,
                        request.IsTrailingHit,
                        out var hit);
                    return (Success: success, Result: hit);
                },
                out var invocation, noWrap))
        {
            return false;
        }

        result = invocation.Result;
        return invocation.Success;
    }

    /// <summary>Shapes once and returns the first visual line fragment of a UTF-16 range.</summary>
    public static bool HitTestTextRangeWrapped(string text, string fontFamily, double fontSize,
        int fontWeight, int fontStyle, float maxWidth, uint textPosition, uint length, out TextRangeMetrics result)
    {
        result = default;
        if (textPosition > text.Length || length > text.Length - textPosition) return false;
        var context = RenderContext.Current;
        if (context == null || !context.IsValid) return false;
        if (float.IsNaN(maxWidth) || float.IsNegativeInfinity(maxWidth)) return false;
        fontFamily = Jalium.UI.Styling.CssFontFaces.MaterializeSource(fontFamily, text);
        bool noWrap = IsMacOSUnboundedWidth(maxWidth);
        if (float.IsPositiveInfinity(maxWidth)) maxWidth = 100000;
        var format = GetOrCreateFormat(context, fontFamily, (float)fontSize, fontWeight, fontStyle, noWrap);
        if (!TryInvokeFormatWithDisposedRetry(context, fontFamily, (float)fontSize, fontWeight, fontStyle, format,
            (Text: text, MaxWidth: maxWidth, TextPosition: textPosition, Length: length),
            static (candidate, request) =>
            {
                bool success = candidate.HitTestTextRange(request.Text, request.MaxWidth, 100000f,
                    request.TextPosition, request.Length, out var range);
                return (Success: success, Result: range);
            }, out var invocation, noWrap)) return false;
        result = invocation.Result;
        return invocation.Success;
    }

    /// <summary>Shapes once to resolve a visual row and both of its insertion edges.</summary>
    public static bool TryGetVisualLineMetrics(string text, string fontFamily, double fontSize,
        int fontWeight, int fontStyle, float maxWidth, uint textPosition, bool backwardAffinity,
        out TextLineMetrics result)
    {
        result = default;
        if (textPosition > text.Length) return false;
        var context = RenderContext.Current;
        if (context == null || !context.IsValid) return false;
        if (float.IsNaN(maxWidth) || float.IsNegativeInfinity(maxWidth)) return false;
        fontFamily = Jalium.UI.Styling.CssFontFaces.MaterializeSource(fontFamily, text);
        bool noWrap = IsMacOSUnboundedWidth(maxWidth);
        if (float.IsPositiveInfinity(maxWidth)) maxWidth = 100000;
        var format = GetOrCreateFormat(context, fontFamily, (float)fontSize, fontWeight, fontStyle, noWrap);
        if (!TryInvokeFormatWithDisposedRetry(context, fontFamily, (float)fontSize, fontWeight, fontStyle, format,
            (Text: text, MaxWidth: maxWidth, TextPosition: textPosition, Backward: backwardAffinity),
            static (candidate, request) =>
            {
                bool success = candidate.GetLineMetrics(request.Text, request.MaxWidth, 100000f,
                    request.TextPosition, request.Backward, out var row);
                return (Success: success, Result: row);
            }, out var invocation, noWrap)) return false;
        result = invocation.Result;
        return invocation.Success;
    }

    private static bool TryInvokeFormatWithDisposedRetry<TState, TResult>(
        RenderContext context,
        string fontFamily,
        float fontSize,
        int fontWeight,
        int fontStyle,
        NativeTextFormat? initialFormat,
        TState state,
        Func<NativeTextFormat, TState, TResult> operation,
        out TResult result,
        bool noWrap = false)
    {
        if (initialFormat != null && initialFormat.IsValid)
        {
            try
            {
                result = operation(initialFormat, state);
                return true;
            }
            catch (ObjectDisposedException)
            {
                // ClearCache/eviction won the race after the lock-free snapshot
                // lookup. Re-resolve once while holding the cache gate below.
            }
        }

        lock (_lock)
        {
            var currentContext = RenderContext.Current;
            var retryContext = ReferenceEquals(context, currentContext)
                ? context
                : currentContext;
            if (retryContext == null || !retryContext.IsValid)
            {
                result = default!;
                return false;
            }

            var replacement = GetOrCreateFormat(
                retryContext,
                fontFamily,
                fontSize,
                fontWeight,
                fontStyle,
                noWrap);
            if (replacement == null || !replacement.IsValid)
            {
                result = default!;
                return false;
            }

            try
            {
                // ClearCache and LRU eviction use the same gate, so the retry's
                // format cannot be disposed until this native operation returns.
                result = operation(replacement, state);
                return true;
            }
            catch (ObjectDisposedException)
            {
                result = default!;
                return false;
            }
        }
    }

    /// <summary>
    /// Clears the text format cache. Call this when fonts are changed or memory needs to be freed.
    /// </summary>
    public static void ClearCache()
    {
        lock (_lock)
        {
            Volatile.Write(
                ref _formatReadCache,
                new Dictionary<FormatKey, NativeTextFormat>());
            foreach (var entry in _formatCache.Values)
            {
                entry.Format.Dispose();
            }
            _formatCache.Clear();
            _lruKeys.Clear();
            // 字体集已变化：旧的 CreateTextFormat 失败判定不再成立，清掉负缓存
            // 让新字体集立即获得一次真实创建（而不是等冷却期满）。
            _failedFormatKeys.Clear();
        }

        // Measured sizes depend on the (now-changed) fonts, so drop the result cache too.
        lock (_measureLock)
        {
            _measureCache.Clear();
            _measureLruKeys.Clear();
            Volatile.Write(
                ref _measureCacheEpoch,
                unchecked(_measureCacheEpoch + 1));
        }

        // Font-face metrics (ascent / descent / lineHeight) are font-derived as well,
        // so a "fonts changed" clear must drop them too — otherwise GetFontMetrics /
        // GetLineHeight keep serving line heights resolved from the stale font set.
        lock (_metricsWriteLock)
        {
            var currentState = Volatile.Read(ref _metricsCacheState);
            Volatile.Write(
                ref _metricsCacheState,
                new MetricsCacheState(currentState.Epoch + 1, new()));
            Volatile.Write(ref _fontUnitMetricsCache, new FontUnitCache(currentState.Epoch + 1, new()));
            Volatile.Write(ref _fontMathConstantsCache, new FontMathCache(currentState.Epoch + 1, new()));
        }
        Jalium.UI.Styling.CssFontDependency.FontsChanged();
    }

    /// <summary>
    /// Resolves a CSS-style font-family LIST to a real text format.
    ///
    /// <para>
    /// <c>FontFamily.Source</c> carries the whole stack — "Segoe UI Variable Display, Segoe UI",
    /// "Cascadia Code, Consolas, JetBrains Mono" — because that is what the markup author wrote.
    /// DirectWrite's CreateTextFormat takes ONE family name and fails on the list, and the failure
    /// was silent: the caller degraded to synthesized metrics (lineHeight = 1.2em, ascent = 1em,
    /// descent = 0.2em). Those numbers are not this font's, so every TextBlock in an app that uses
    /// font stacks — i.e. essentially every app — was laid out against a fictional font: boxes the
    /// wrong height, and a baseline sitting at 1em instead of the real ascent, which is what pushed
    /// descenders past the bottom of their own measured box.
    /// </para>
    ///
    /// <para>The first available face provides the primary metrics. On macOS, subsequent
    /// available faces form an ordered CoreText cascade for characters missing from it.
    /// The same immutable cascade is used by layout, drawing and caret queries.</para>
    /// </summary>
    internal static NativeTextFormat CreateTextFormatFromFamilyList(
        RenderContext context, string fontFamily, float fontSize, int fontWeight, int fontStyle)
    {
        fontFamily = Jalium.UI.Styling.CssFontFaces.Unblock(fontFamily);
        FontFeatureRenderingSource.TryUnwrap(fontFamily, out var features, out fontFamily, out var caps, out var capsContext);
        float width = FontWidthRenderingSource.TryUnwrap(fontFamily, out var percentage, out var source)
            ? (float)Math.Min(percentage, float.MaxValue) : 100;
        if (context.Backend != RenderBackend.Metal && !(OperatingSystem.IsMacOS() && context.Backend == RenderBackend.Software)) width = 100;
        fontFamily = source;
        if (OperatingSystem.IsMacOS() && Jalium.UI.Styling.CssFontRenderingPlan.TryDecode(fontFamily, out var plan))
            return CreateCssTextFormat(context, plan, fontSize, fontWeight, fontStyle, width, features, caps, capsContext);
        Exception? firstFailure = null;
        NativeTextFormat? primary = null;
        var fallbacks = new List<NativeTextFormat>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (string name in EnumerateFontFamilyNames(fontFamily))
            {
                FontFeatureRenderingSource.TryUnwrap(name, out var faceFeatures, out var actualFamily, out _, out var faceContext);
                if (OperatingSystem.IsMacOS())
                {
                    if (!names.Add(name)) continue;
                    try { if (NativeMethods.FontFamilyIsAvailable(actualFamily) == 0) continue; }
                    catch (EntryPointNotFoundException) { } // Older native payload keeps its fallback.
                }
                NativeTextFormat format;
                try { format = ConfigureFontFeatures(context.CreateTextFormat(actualFamily, fontSize, fontWeight, fontStyle, width),
                    features, caps, faceFeatures, capsContext, faceContext.Variations, faceContext.FaceMetrics); }
                catch (Exception ex) { firstFailure ??= ex; continue; }
                if (!format.IsValid) { format.Dispose(); continue; }
                if (!OperatingSystem.IsMacOS()) return format;
                if (primary is null) primary = format;
                else fallbacks.Add(format);
            }
            if (primary is null)
            {
                if (firstFailure != null) throw firstFailure;
                return ConfigureFontFeatures(context.CreateTextFormat(OperatingSystem.IsMacOS() ? FrameworkElement.DefaultFontFamilyName : fontFamily,
                    fontSize, fontWeight, fontStyle, width), features, caps, capsContext: capsContext);
            }
            if (fallbacks.Count > 0)
            {
                try
                {
                    var status = primary.SetFontFallbacks(fallbacks);
                    if (status is not (JaliumResult.Ok or JaliumResult.NotSupported))
                        throw new InvalidOperationException($"Cannot configure font fallback: {status}");
                }
                catch (EntryPointNotFoundException) { } // Compatibility with an older native payload.
            }
            var result = primary;
            primary = null;
            return result;
        }
        finally
        {
            primary?.Dispose();
            foreach (var fallback in fallbacks) fallback.Dispose();
        }
    }

    // Quoted family names can contain commas and escaped quotes/backslashes.
    // CSS computed families serialize those names; splitting on every comma loses them.
    internal static IEnumerable<string> EnumerateFontFamilyNames(string source)
    {
        var name = new System.Text.StringBuilder(); char quote = '\0'; bool escaped = false;
        foreach (char character in source)
        {
            if (escaped) { name.Append(character); escaped = false; continue; }
            if (character == '\\' && quote != '\0') { escaped = true; continue; }
            if (quote != '\0') { if (character == quote) quote = '\0'; else name.Append(character); continue; }
            if (character is '\'' or '"') { quote = character; continue; }
            if (character == ',')
            {
                string family = name.ToString().Trim(); if (family.Length > 0) yield return family;
                name.Clear();
            }
            else name.Append(character);
        }
        if (escaped) name.Append('\\');
        string last = name.ToString().Trim(); if (last.Length > 0) yield return last;
    }

    internal static long FontCacheEpoch => Volatile.Read(ref _metricsCacheState).Epoch;

    internal static bool TryGetFontCharacterCoverage(string family, int weight, int style, uint[] characters, out byte[] supported)
    {
        supported = new byte[characters.Length];
        var context = RenderContext.Current;
        if (!OperatingSystem.IsMacOS() || context is not { IsValid: true, Backend: RenderBackend.Metal or RenderBackend.Software }) return false;
        var format = GetOrCreateFormat(context, family, 20, weight, style);
        if (format is null) return false;
        try
        {
            // The ABI bounds each request; a document can still contain more
            // distinct Unicode scalars than one request permits.
            for (int offset = 0; offset < Math.Max(1, characters.Length); offset += 65536)
            {
                var chunk = characters.Skip(offset).Take(65536).ToArray();
                if (!format.TryGetCharacterCoverage(chunk, out var values)) return false;
                values.CopyTo(supported, offset);
            }
            return true;
        }
        catch (ObjectDisposedException) { return false; }
    }

    internal readonly record struct RenderingFont(string Family, float Size, int Weight, int Style, float Width);

    // Accessibility consumes the same primary face as drawing. In particular,
    // encoded CSS plans, quoted family lists and width keys are not font names.
    internal static bool TryGetFontInkBounds(FormattedText text, out Rect bounds)
    {
        bounds = default;
        var context = RenderContext.Current;
        if (context is not { IsValid: true } || text.FontSize <= 0) return false;
        var format = GetOrCreateFormat(context, text.FontFamily, (float)text.FontSize, text.FontWeight, text.FontStyle);
        return format is not null && format.TryGetFontInkBounds(text.Text, out bounds);
    }

    internal static double GetFontAspectMetric(string family, double size, int weight, int style, byte metric)
    {
        var context = RenderContext.Current;
        if (context is null || !context.IsValid || size <= 0) return 0;
        family = CssFontFaces.MaterializeSource(family, " ");
        var format = GetOrCreateFormat(context, family, (float)size, weight, style);
        if (format is not null && format.TryGetFontAspectMetric(metric, out double aspect)) return aspect;
        CssDiagnostics.Report("font-size-adjust", CssDiagnosticReason.LossyConversion, null, "The native backend lacks per-face aspect metrics.");
        return 0;
    }

    internal static RenderingFont? GetRenderingFont(string family, string text, double size, int weight, int style)
    {
        var context = RenderContext.Current;
        if (!OperatingSystem.IsMacOS() || context is not { IsValid: true, Backend: RenderBackend.Metal or RenderBackend.Software }) return null;
        family = Jalium.UI.Styling.CssFontFaces.MaterializeSource(family, text);
        var format = GetOrCreateFormat(context, family, (float)size, weight, style);
        return format is null ? null : new(format.FontFamily, format.UsedFontSize, format.FontWeight, format.FontStyle, format.FontWidthPercentage);
    }

    private static NativeTextFormat ConfigureFontFeatures(NativeTextFormat format, FontFeature[] features,
        CssCapsVariant caps = CssCapsVariant.Normal, FontFeature[]? faceFeatures = null, FontFeatureRenderingSource.CapsContext capsContext = default, FontVariation[]? faceVariations = null, CssFontFaceMetrics? faceMetrics = null)
    {
        try
        {
            faceMetrics ??= capsContext.FaceMetrics;
            if (faceMetrics is { IsInitial: false } && !format.TrySetFontFaceMetrics(faceMetrics))
                CssDiagnostics.Report("@font-face", CssDiagnosticReason.LossyConversion, null, "The native backend lacks font-face size and metric overrides.");
            var axes = CssFontOpticalSizing.Compose(capsContext.OpticalSizing, faceVariations ?? [], capsContext.Variations ?? []);
            if (capsContext.OpticalSizing != 0 && !format.TrySetFontOpticalVariations(axes, capsContext.OpticalSizing) &&
                (capsContext.OpticalSizing == 2 || axes.Length > 0))
                CssDiagnostics.Report("font-optical-sizing", CssDiagnosticReason.LossyConversion,
                    null, "The native backend cannot apply the requested optical sizing policy.");
            if (capsContext.OpticalSizing == 0 && axes.Length > 0 && !format.TrySetFontVariations(axes))
                CssDiagnostics.Report("font-variation-settings", CssDiagnosticReason.LossyConversion,
                    null, "The native backend lacks variable font axis selection.");
            if (capsContext.SizeAdjust is { Metric: > 0 } adjustment && !format.TrySetFontSizeAdjust(adjustment, capsContext))
                CssDiagnostics.Report("font-size-adjust", CssDiagnosticReason.LossyConversion, null, "The native backend lacks per-face font size adjustment.");
            if ((capsContext.Emoji != 0 || capsContext.EmojiAfter != 0) && !format.TrySetFontEmoji(capsContext))
                CssDiagnostics.Report("font-variant-emoji", CssDiagnosticReason.LossyConversion,
                    null, "The native backend lacks emoji presentation selection.");
            if (capsContext.Position != 0 && !format.TrySetFontPosition(capsContext, features))
            {
                features = FontFeatureRenderingSource.Merge(
                    [new(FontFeature.TagOf(capsContext.Position == 1 ? "subs" : "sups"), 1)], features);
                CssDiagnostics.Report("font-variant-position", CssDiagnosticReason.LossyConversion,
                    null, "The native backend lacks semantic position synthesis; available font features remain in use.");
            }
            if (caps != CssCapsVariant.Normal && !format.TrySetFontCaps(caps, capsContext, features))
                CssDiagnostics.Report("font-variant-caps", CssDiagnosticReason.LossyConversion,
                    null, "The native backend lacks semantic caps synthesis; available font features remain in use.");
            var variant = CssFontCaps.Features(caps);
            if (caps is CssCapsVariant.PetiteCaps or CssCapsVariant.AllPetiteCaps)
            {
                if (format.TryGetFontFeatureSupport([FontFeature.TagOf("pcap"), FontFeature.TagOf("c2pc")], out var supported))
                    variant = CssFontCaps.Resolve(caps, supported[0] != 0, supported[1] != 0);
                else
                    CssDiagnostics.Report("font-variant-caps", CssDiagnosticReason.LossyConversion,
                        null, "The native backend cannot query caps availability; the requested font features remain in use.");
            }
            features = FontFeatureRenderingSource.Merge(FontFeatureRenderingSource.Merge(faceFeatures ?? [], variant), features);
            if (features.Length == 0) return format;
            var status = format.SetFontFeatures(features);
            if (status == JaliumResult.NotSupported)
            {
                Jalium.UI.Styling.CssDiagnostics.Report("font-feature-settings", Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                    null, "The native text backend lacks OpenType feature selection; its ordinary glyphs remain available.");
                return format;
            }
            if (status != JaliumResult.Ok) throw new InvalidOperationException($"Cannot configure font features: {status}");
            return format;
        }
        catch (EntryPointNotFoundException)
        {
            Jalium.UI.Styling.CssDiagnostics.Report("font-feature-settings", Jalium.UI.Styling.CssDiagnosticReason.LossyConversion,
                null, "The installed native payload predates font feature selection; its ordinary glyphs remain available.");
            return format;
        }
        catch { format.Dispose(); throw; }
    }

    private static NativeTextFormat CreateCssTextFormat(RenderContext context, Jalium.UI.Styling.CssFontRenderingPlan plan,
        float size, int weight, int style, float width, FontFeature[] features, CssCapsVariant caps, FontFeatureRenderingSource.CapsContext capsContext)
    {
        var formats = new NativeTextFormat?[plan.Faces.Length]; NativeTextFormat? primary = null;
        void Check(JaliumResult status)
        { if (status != JaliumResult.Ok) throw new InvalidOperationException($"Cannot configure CSS font cascade: {status}"); }
        try
        {
            for (int i = 0; i < formats.Length; i++)
                if (plan.Faces[i] is { Family: { } family } face)
                {
                    var format = context.CreateTextFormat(family, size, face.Weight, style, (float)Math.Min(face.Width, float.MaxValue)); formats[i] = format;
                    Check(format.SetUnicodeRanges(face.Ranges));
                    ConfigureFontFeatures(format, features, caps, face.Features, capsContext, face.Variations, face.Metrics);
                }
            var metric = plan.MetricsFace >= 0 ? plan.Faces[plan.MetricsFace] : null;
            primary = ConfigureFontFeatures(context.CreateTextFormat(metric?.Family ?? FrameworkElement.DefaultFontFamilyName, size,
                metric?.Weight ?? weight, style, (float)Math.Min(metric?.Width ?? width, float.MaxValue)),
                features, caps, metric?.Features, capsContext, metric?.Variations, metric?.Metrics);
            // Keep the first available face's metrics. The empty primary charset
            // makes actual glyph selection use the ordered, restricted cascade.
            Check(primary.SetFontFallbacks(formats.OfType<NativeTextFormat>().ToArray()));
            Check(primary.SetUnicodeRanges([]));
            Check(primary.SetFontDisplay(plan.Faces, formats));
            var result = primary; primary = null; return result;
        }
        finally
        {
            primary?.Dispose(); foreach (var format in formats) format?.Dispose();
        }
    }

    internal static NativeTextFormat.NativeLease? AcquireParagraphFormat(RenderContext context,
        string family, float size, int weight, int style)
    {
        if (float.IsFinite(size) && size > 0 && !string.IsNullOrWhiteSpace(family))
        {
            var format = GetOrCreateFormatCore(context, family, size, weight, style, false, paragraph: true);
            if (format?.RetainForParagraph() is { } retained) return retained;
            // Eviction or a font-resource change can retire a lock-free hit
            // before it is pinned. Resolve/pin once under the cache gate.
            lock (_lock)
            {
                format = GetOrCreateFormatCore(context, family, size, weight, style, false, paragraph: true);
                if (format?.RetainForParagraph() is { } retry) return retry;
            }
        }
        // A captured context may have been replaced while remaining alive via
        // the paragraph's backend lease. Do not repopulate the global cache for
        // that generation; preserve the existing transient-format behavior.
        using var transient = CreateTextFormatFromFamilyList(context, family, size, weight, style);
        return transient.RetainForParagraph();
    }

    private static bool IsMacOSUnboundedWidth(float width) => OperatingSystem.IsMacOS() &&
        float.IsPositiveInfinity(width);

    private static NativeTextFormat? GetOrCreateFormat(RenderContext context, string fontFamily, float fontSize, int fontWeight, int fontStyle = 0, bool noWrap = false)
        => GetOrCreateFormatCore(context, fontFamily, fontSize, fontWeight, fontStyle, noWrap, paragraph: false);

    private static NativeTextFormat? GetOrCreateFormatCore(RenderContext context, string fontFamily, float fontSize,
        int fontWeight, int fontStyle, bool noWrap, bool paragraph)
    {
        if (string.IsNullOrWhiteSpace(fontFamily))
        {
            fontFamily = FrameworkElement.DefaultFontFamilyName;
        }

        if (float.IsNaN(fontSize) || float.IsInfinity(fontSize) || fontSize <= 0)
        {
            fontSize = 12;
        }

        var key = new FormatKey(context.Generation, fontFamily, fontSize, fontWeight, fontStyle, noWrap, paragraph);

        var readSnapshot = Volatile.Read(ref _formatReadCache);
        if (readSnapshot.TryGetValue(key, out var readCached) && readCached.IsValid)
        {
            return readCached;
        }

        lock (_lock)
        {
            // Every caller of this private cache captures RenderContext.Current.
            // A delayed miss from a retired generation must not repopulate the
            // process-wide cache and thereby become a new backend lifetime pin.
            if (!CanPopulateGlobalFormatCache(context))
            {
                return null;
            }

            if (_formatCache.TryGetValue(key, out var cached))
            {
                if (cached.Format.IsValid)
                {
                    TouchCachedKey(cached.LruNode);
                    return cached.Format;
                }

                RemoveCachedEntry(key, cached);
            }

            long now = Environment.TickCount64;
            if (_failedFormatKeys.TryGetValue(key, out var failedAtMs) &&
                now - failedAtMs < FailedFormatRetryDelayMs)
            {
                // 冷却期内的已知失败配置：直接走调用方的近似度量回退，不再每帧
                // 重复 P/Invoke + 抛异常。条目保留（不删除），冷却期满后放行一次
                // 真实重试；重试再失败只刷新时间戳、不重复打日志。
                return null;
            }

            try
            {
                var format = CreateTextFormatFromFamilyList(context, fontFamily, fontSize, fontWeight, fontStyle);
                try { if (noWrap) format.SetNoWrap(true); }
                catch { format.Dispose(); throw; }
                if (!CanPopulateGlobalFormatCache(context))
                {
                    format.Dispose();
                    return null;
                }

                // 冷却期满后的重试成功了（或换代后同 key 恢复）——撤销负缓存。
                _failedFormatKeys.Remove(key);
                var lruNode = _lruKeys.AddLast(key);
                _formatCache[key] = new FormatCacheEntry(format, lruNode);
                TrimCacheIfNeeded();
                PublishFormatReadCache();
                return format;
            }
            catch (Exception ex)
            {
                // Context replacement can race the native create. The old
                // generation is no longer a cache candidate, and its failure
                // must not seed a process-wide negative entry either.
                if (!CanPopulateGlobalFormatCache(context))
                {
                    return null;
                }

                bool firstFailure = !_failedFormatKeys.ContainsKey(key);
                if (firstFailure && _failedFormatKeys.Count >= MaxFailedFormatEntries)
                {
                    // 上限防御（大量不同失败配置或 generation 换代累积）：先清
                    // 过期项，仍满则整体清空。自愈型缓存，最坏代价是每 key 多一
                    // 次真实重试和一条重复日志。
                    PruneExpiredFailedFormatKeysLocked(now);
                    if (_failedFormatKeys.Count >= MaxFailedFormatEntries)
                    {
                        _failedFormatKeys.Clear();
                    }
                }

                _failedFormatKeys[key] = now;
                if (firstFailure)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[TextMeasurement] CreateTextFormat failed for '{fontFamily}' " +
                        $"{fontSize.ToString("0.###", CultureInfo.InvariantCulture)}px " +
                        $"(weight={fontWeight}, style={fontStyle}); using approximate metrics: {ex.Message}");
                }

                return null;
            }
        }
    }

    private static bool CanPopulateGlobalFormatCache(RenderContext context)
        => context.IsValid && ReferenceEquals(context, RenderContext.Current);

    /// <summary>
    /// Removes negative-cache entries whose retry cooldown has elapsed (stale
    /// generations age out here too). Caller must hold <see cref="_lock"/>.
    /// </summary>
    private static void PruneExpiredFailedFormatKeysLocked(long nowMs)
    {
        List<FormatKey>? expired = null;
        foreach (var pair in _failedFormatKeys)
        {
            if (nowMs - pair.Value >= FailedFormatRetryDelayMs)
            {
                (expired ??= new List<FormatKey>()).Add(pair.Key);
            }
        }

        if (expired != null)
        {
            foreach (var expiredKey in expired)
            {
                _failedFormatKeys.Remove(expiredKey);
            }
        }
    }

    private static void TouchCachedKey(LinkedListNode<FormatKey> node)
    {
        if (!ReferenceEquals(node, _lruKeys.Last))
        {
            _lruKeys.Remove(node);
            _lruKeys.AddLast(node);
        }
    }

    private static void TrimCacheIfNeeded()
    {
        while (_formatCache.Count > MaxFormatCacheEntries && _lruKeys.First is { } oldest)
        {
            var oldestKey = oldest.Value;
            _lruKeys.RemoveFirst();
            if (_formatCache.TryGetValue(oldestKey, out var entry))
            {
                entry.Format.Dispose();
                _formatCache.Remove(oldestKey);
            }
        }
    }

    private static void PublishFormatReadCache()
    {
        var snapshot = new Dictionary<FormatKey, NativeTextFormat>(_formatCache.Count);
        foreach (var pair in _formatCache)
        {
            snapshot[pair.Key] = pair.Value.Format;
        }

        Volatile.Write(ref _formatReadCache, snapshot);
    }

    private static void RemoveCachedEntry(FormatKey key, FormatCacheEntry entry)
    {
        _formatCache.Remove(key);
        _lruKeys.Remove(entry.LruNode);
        entry.Format.Dispose();
    }

    private static void ApproximateMeasurement(FormattedText formattedText)
    {
        // Fallback approximate measurement when native is not available
        var text = formattedText.Text;
        var fontSize = formattedText.FontSize;

        // Approximate character dimensions
        var charWidth = fontSize * 0.6;
        var lineHeight = fontSize * 1.2;

        // Count lines
        var lines = text.Split('\n');
        var maxLineWidth = 0.0;
        var maxLineWidthIncludingTrailingWhitespace = 0.0;

        foreach (var line in lines)
        {
            var trimmedLength = line.Length;
            while (trimmedLength > 0 && IsTrailingLayoutWhitespace(line[trimmedLength - 1]))
            {
                trimmedLength--;
            }

            var lineWidth = trimmedLength * charWidth;
            var lineWidthIncludingTrailingWhitespace = line.Length * charWidth;
            if (lineWidth > maxLineWidth)
                maxLineWidth = lineWidth;
            if (lineWidthIncludingTrailingWhitespace > maxLineWidthIncludingTrailingWhitespace)
                maxLineWidthIncludingTrailingWhitespace = lineWidthIncludingTrailingWhitespace;
        }

        // Apply max width constraint
        var maxWidth = formattedText.MaxTextWidth;
        if (!double.IsInfinity(maxWidth) && maxWidth > 0 && maxLineWidth > maxWidth)
        {
            // Calculate wrapped line count
            var charsPerLine = Math.Max(1, (int)(maxWidth / charWidth));
            var totalLines = 0;
            foreach (var line in lines)
            {
                if (string.IsNullOrEmpty(line))
                {
                    totalLines++;
                }
                else
                {
                    totalLines += (int)Math.Ceiling((double)line.Length / charsPerLine);
                }
            }
            formattedText.Width = Math.Min(maxLineWidth, maxWidth);
            formattedText.WidthIncludingTrailingWhitespace = Math.Min(
                maxLineWidthIncludingTrailingWhitespace, maxWidth);
            formattedText.Height = totalLines * lineHeight;
            formattedText.LineCount = totalLines;
        }
        else
        {
            formattedText.Width = maxLineWidth;
            formattedText.WidthIncludingTrailingWhitespace = maxLineWidthIncludingTrailingWhitespace;
            formattedText.Height = lines.Length * lineHeight;
            formattedText.LineCount = lines.Length;
        }

        formattedText.LineHeight = lineHeight;
        formattedText.Ascent = fontSize;
        formattedText.Descent = fontSize * 0.2;
        formattedText.LineGap = 0;
        formattedText.Baseline = fontSize;
        formattedText.IsMeasured = false;
    }
}
