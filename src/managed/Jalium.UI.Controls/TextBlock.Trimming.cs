using Jalium.UI.Documents;
using Jalium.UI.Interop;
using Jalium.UI.Media;

namespace Jalium.UI.Controls;

public partial class TextBlock
{
    private bool TryGetTrimmedLine(in TextLayoutLine line, double contentWidth,
        out TrimmedLine trimmed, bool measurePrefixWidth = false)
    {
        trimmed = default;
        var containerWidth = contentWidth;
        contentWidth -= line.StartPadding + line.EndPadding;
        if (line.Length == 0 || !double.IsFinite(contentWidth) || contentWidth <= 0 ||
            line.Width <= contentWidth + 0.001)
            return false;

        var trimming = TextTrimming;
        if (trimming == TextTrimming.None || EffectiveTextWrapping() != TextWrapping.NoWrap)
            return false;

        var fragmented = _usesInlineFontLayout || _hasWordSpacing || _hasLetterSpacing ||
            ContainsPreservedTab(line.StartIndex, line.Length) ||
            HasInlineForegroundOverrides(line);
        var tabOrigin = ResolveTextIndent(line.IndentApplies, containerWidth) +
            GetLineLeftPadding(line);
        var lineEnd = line.StartIndex + line.Length;
        var boundaries = GraphemeClusters.GetBoundaries(_visualText);
        var first = Array.BinarySearch(boundaries, line.StartIndex);
        var last = Array.BinarySearch(boundaries, lineEnd);
        if (first < 0) first = ~first;
        if (last < 0) last = ~last - 1;

        var bestLength = 0;
        FormattedText? measuredText = null;
        var low = first + 1;
        var high = last;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var length = boundaries[middle] - line.StartIndex;
            var measurement = fragmented ? default : MeasureText(TextWithEllipsis(line.StartIndex, length));
            var width = fragmented
                ? MeasureTrimmedPrefix(line.StartIndex, length, lineEnd, true, tabOrigin)
                : measurement.Width;
            if (width <= contentWidth)
            {
                bestLength = length;
                measuredText = measurement.FormattedText;
                low = middle + 1;
            }
            else
                high = middle - 1;
        }

        if (trimming == TextTrimming.WordEllipsis && bestLength > 0)
        {
            var wordEnd = line.StartIndex + bestLength;
            while (wordEnd > line.StartIndex &&
                   !IsBreakableWhitespace(_visualText[wordEnd - 1]) &&
                   !IsStandardLineBreakOpportunity(wordEnd, line.StartIndex, lineEnd))
                wordEnd = GraphemeClusters.PreviousBoundary(_visualText, wordEnd);
            while (wordEnd > line.StartIndex &&
                   IsBreakableWhitespace(_visualText[wordEnd - 1])) wordEnd--;
            var wordLength = wordEnd - line.StartIndex;
            if (bestLength != wordLength)
            {
                bestLength = wordLength;
                measuredText = null;
            }
        }

        var ellipsisRun = GetRunAtTrimBoundary(line.StartIndex, bestLength, lineEnd);
        // Plain labels paint the prefix and ellipsis as one run. Only hit testing
        // needs the separately shaped prefix advance in that case.
        var needsPrefixWidth = fragmented || measurePrefixWidth;
        var bestWidth = bestLength > 0 && needsPrefixWidth
            ? MeasureInlineRange(line.StartIndex, bestLength,
                includeTrailingWhitespace: true, forceFragmented: fragmented,
                tabOrigin: tabOrigin) +
                (_hasLetterSpacing
                    ? LetterSpacingBeforeEllipsis(line.StartIndex, bestLength, ellipsisRun,
                        MeasureEllipsis(ellipsisRun).WidthIncludingTrailingWhitespace) : 0)
            : 0;

        var partialSourceStart = -1;
        var partialSourceLength = 0;
        var partialPieceCount = 0;
        var partialStartOffset = 0.0;
        if (trimming == TextTrimming.CharacterEllipsis && line.StartIndex + bestLength < lineEnd)
        {
            var nextStart = line.StartIndex + bestLength;
            var nextEnd = Math.Min(lineEnd, GraphemeClusters.NextBoundary(_visualText, nextStart));
            if (nextEnd > nextStart)
            {
                var nextPaint = PaintSlice(nextStart, nextEnd - nextStart);
                var paintBoundaries = GraphemeClusters.GetBoundaries(nextPaint);
                if (paintBoundaries.Length > 2)
                {
                    var subRun = GetRunAtTrimBoundary(line.StartIndex, bestLength + 1, lineEnd);
                    var ellipsisWidth = MeasureEllipsis(subRun).WidthIncludingTrailingWhitespace;
                    var prefixBeforePartial = bestLength > 0
                        ? MeasureInlineRange(line.StartIndex, bestLength,
                              includeTrailingWhitespace: true, forceFragmented: true, tabOrigin: tabOrigin) +
                          WordSpacingBeforeSeparator(nextStart) +
                          LetterSpacingAtBoundary(nextStart, line.StartIndex, lineEnd)
                        : 0.0;
                    InternalPaintSpacingUnit? internalUnit = null;
                    if (fragmented)
                    {
                        var unitIndex = FirstInternalPaintUnitAtOrAfter(nextStart);
                        if (unitIndex < _internalPaintSpacingUnits.Count &&
                            _internalPaintSpacingUnits[unitIndex].Start == nextStart &&
                            _internalPaintSpacingUnits[unitIndex].End == nextEnd &&
                            ReferenceEquals(_internalPaintSpacingUnits[unitIndex].Run, subRun))
                            internalUnit = _internalPaintSpacingUnits[unitIndex];
                    }
                    for (var pieceCount = 1; pieceCount < paintBoundaries.Length - 1; pieceCount++)
                    {
                        var subPaint = nextPaint[..paintBoundaries[pieceCount]];
                        if (!fragmented)
                        {
                            var candidatePaint = PaintSlice(line.StartIndex, bestLength) + subPaint;
                            var measurement = MeasureText(candidatePaint + "…");
                            if (measurement.Width <= contentWidth)
                            {
                                measuredText = measurement.FormattedText;
                                if (needsPrefixWidth)
                                    bestWidth = MeasureTextWidth(candidatePaint, includeTrailingWhitespace: true);
                                ellipsisRun = subRun;
                            }
                            else break;
                        }
                        else
                        {
                            var partialWidth = 0.0;
                            if (internalUnit is not null && pieceCount <= internalUnit.Pieces.Length)
                            {
                                for (var piece = 0; piece < pieceCount; piece++)
                                    partialWidth += internalUnit.GapsBefore[piece] +
                                        internalUnit.Pieces[piece].WidthIncludingTrailingWhitespace;
                            }
                            else
                            {
                                partialWidth = (subRun is null ? MeasureText(subPaint) : MeasureRunText(subRun, subPaint))
                                    .WidthIncludingTrailingWhitespace;
                            }
                            var spacingBeforeEllipsis = LetterSpacingBeforeEllipsis(
                                line.StartIndex, bestLength + (nextEnd - nextStart), subRun, ellipsisWidth);
                            if (prefixBeforePartial + partialWidth + spacingBeforeEllipsis + ellipsisWidth <= contentWidth)
                            {
                                bestWidth = prefixBeforePartial + partialWidth + spacingBeforeEllipsis;
                                ellipsisRun = subRun;
                                partialSourceStart = nextStart;
                                partialSourceLength = nextEnd - nextStart;
                                partialPieceCount = pieceCount;
                                partialStartOffset = prefixBeforePartial;
                            }
                            else break;
                        }
                    }
                }
            }
        }
        trimmed = new TrimmedLine(bestLength, bestWidth, ellipsisRun, fragmented,
            measuredText, partialSourceStart, partialSourceLength, partialPieceCount, partialStartOffset);
        return true;
    }

    private bool HasInlineForegroundOverrides(in TextLayoutLine line)
    {
        if (_inlines is null) return false;
        var end = line.StartIndex + line.Length;
        foreach (var range in GetInlineTextRanges())
            if (range.End > line.StartIndex && range.Start < end &&
                !ReferenceEquals(range.Run.Foreground ?? Foreground, Foreground))
                return true;
        return false;
    }

    private double MeasureTrimmedPrefix(int start, int length, int lineEnd,
        bool fragmented, double tabOrigin)
    {
        if (!fragmented)
            return MeasureTextWidth(TextWithEllipsis(start, length));
        var run = GetRunAtTrimBoundary(start, length, lineEnd);
        var ellipsisWidth = MeasureEllipsis(run).WidthIncludingTrailingWhitespace;
        return MeasureInlineRange(start, length,
            includeTrailingWhitespace: true, forceFragmented: true,
            tabOrigin: tabOrigin) +
            LetterSpacingBeforeEllipsis(start, length, run, ellipsisWidth) +
            ellipsisWidth;
    }

    private string TextWithEllipsis(int start, int length)
    {
        if (length <= 0) return "…";
        var offsets = _paintOffsets;
        var paintStart = offsets is null ? start : offsets[start];
        var paintEnd = offsets is null ? start + length : offsets[start + length];
        return string.Concat(_paintText.AsSpan(paintStart, paintEnd - paintStart), "…");
    }

    private Run? GetRunAtTrimBoundary(int start, int prefixLength, int end)
    {
        var index = prefixLength > 0 ? start + prefixLength - 1 : start;
        if (index >= end) index = end - 1;
        foreach (var range in GetInlineTextRanges())
            if (range.Start <= index && index < range.End) return range.Run;
        return null;
    }

    private TextMeasurementCacheEntry MeasureEllipsis(Run? run)
    {
        if (run is null) return MeasureText("…");
        var size = GetRunFontSize(run);
        var formatted = new FormattedText("…", GetRunFontFamily(run), size)
        {
            FontWeight = run.FontWeight.ToOpenTypeWeight(),
            FontStyle = run.FontStyle.ToOpenTypeStyle(),
            FontStretch = run.FontStretch.ToOpenTypeStretch(),
        };
        var width = TextMeasurement.MeasureText(formatted) && formatted.IsMeasured
            ? formatted.WidthIncludingTrailingWhitespace
            : EstimateTextWidth("…", size);
        return new TextMeasurementCacheEntry(width, width, formatted);
    }

    private void DrawTrimmedLine(DrawingContext context, in TextLayoutLine line,
        double originX, double lineY, in TrimmedLine trimmed)
    {
        if (trimmed.Fragmented)
        {
            if (trimmed.PrefixLength > 0)
                DrawStyledInlineLine(context, line, originX, lineY,
                    line.StartIndex + trimmed.PrefixLength);
            if (trimmed.PartialPieceCount > 0 && trimmed.PartialSourceStart >= 0)
            {
                var partialX = originX + trimmed.PartialStartOffset;
                var nextStart = trimmed.PartialSourceStart;
                var nextEnd = nextStart + trimmed.PartialSourceLength;
                var paintStart = _paintOffsets is not null ? _paintOffsets[nextStart] : nextStart;
                var unitIndex = FirstInternalPaintUnitAtOrAfter(nextStart);
                if (unitIndex < _internalPaintSpacingUnits.Count &&
                    _internalPaintSpacingUnits[unitIndex] is { } unit &&
                    unit.Start == nextStart && unit.End == nextEnd &&
                    ReferenceEquals(unit.Run, trimmed.EllipsisRun) &&
                    trimmed.PartialPieceCount <= unit.Pieces.Length)
                {
                    var nextPaint = PaintSlice(nextStart, trimmed.PartialSourceLength);
                    var paintBoundaries = GraphemeClusters.GetBoundaries(nextPaint);
                    for (var piece = 0; piece < trimmed.PartialPieceCount; piece++)
                    {
                        partialX += unit.GapsBefore[piece];
                        DrawMeasuredFragment(context, unit.Run, unit.Pieces[piece], ref partialX,
                            lineY, line, nextStart, trimmed.PartialSourceLength,
                            paintStart + paintBoundaries[piece]);
                    }
                }
                else
                {
                    var nextPaint = PaintSlice(nextStart, trimmed.PartialSourceLength);
                    var paintBoundaries = GraphemeClusters.GetBoundaries(nextPaint);
                    var subPaint = nextPaint[..paintBoundaries[trimmed.PartialPieceCount]];
                    var measured = trimmed.EllipsisRun is null
                        ? MeasureText(subPaint)
                        : MeasureRunText(trimmed.EllipsisRun, subPaint);
                    DrawMeasuredFragment(context, trimmed.EllipsisRun, measured, ref partialX,
                        lineY, line, nextStart, trimmed.PartialSourceLength, paintStart);
                }
            }

            var run = trimmed.EllipsisRun;
            var formatted = MeasureEllipsis(run).FormattedText!;
            var size = run is null ? FontSize : GetRunFontSize(run);
            var metrics = TextMeasurement.GetFontMetrics(
                run is null ? FontFamily.GetRenderingSource(this) : GetRunFontFamily(run),
                size,
                run?.FontWeight.ToOpenTypeWeight() ?? FontWeight.ToOpenTypeWeight(),
                run?.FontStyle.ToOpenTypeStyle() ?? FontStyle.ToOpenTypeStyle());
            var ascent = metrics.Ascent > 0 ? metrics.Ascent : size * 0.8;
            formatted.Foreground = run?.Foreground ?? Foreground;
            formatted.SetLayoutConstraints(double.MaxValue, Math.Max(line.Height, size * 2));
            formatted.ApplyTextOptionsFrom(this);
            DrawDocumentGlyphs(context, formatted, UsesCssLineMetrics
                ? TextPaintOrigin(formatted, line, originX + trimmed.PrefixWidth, lineY)
                : new Point(originX + trimmed.PrefixWidth, lineY + line.Baseline - ascent), line.StartIndex + trimmed.PrefixLength, 0);
            return;
        }

        var formattedLine = trimmed.MeasuredText ??
            MeasureText(TextWithEllipsis(line.StartIndex, trimmed.PrefixLength)).FormattedText!;
        formattedLine.Foreground = Foreground;
        formattedLine.SetLayoutConstraints(double.MaxValue, TextPaintHeight(line));
        formattedLine.ApplyTextOptionsFrom(this);
        DrawDocumentGlyphs(context, formattedLine, TextPaintOrigin(formattedLine, line, originX, lineY), line.StartIndex, trimmed.PrefixLength);
    }

    private readonly record struct TrimmedLine(
        int PrefixLength,
        double PrefixWidth,
        Run? EllipsisRun,
        bool Fragmented,
        FormattedText? MeasuredText = null,
        int PartialSourceStart = -1,
        int PartialSourceLength = 0,
        int PartialPieceCount = 0,
        double PartialStartOffset = 0);
}
