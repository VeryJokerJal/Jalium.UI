using Jalium.UI.Controls;

namespace Jalium.UI.Styling;

internal sealed partial class CssFlowLayout
{
    private Snapshot ComputeFloats(List<Entry> entries, Size containing, Thickness insets, bool sharesParent,
        long version, CssFloatEnvironment exclusions)
    {
        var space = new CssFloatSpace(exclusions.Offset(-insets.Left, -insets.Top));
        var height = PreferredBlockSize;
        var autoHeight = double.IsNaN(height) && !HasIntrinsicBlockSize;
        var bounds = BlockBounds(containing.Height);
        var minHeight = bounds.Min;
        var maxHeight = bounds.Max;
        var topEscapes = sharesParent && insets.Top == 0;
        var canBottomEscape = sharesParent && insets.Bottom == 0 && autoHeight;
        var canThrough = sharesParent && insets.Top == 0 && insets.Bottom == 0 && minHeight == 0 &&
            (autoHeight || height == 0);
        var cursor = 0d; var width = 0d; var firstBaseline = double.NaN; var baseline = double.NaN;
        var pending = default(CssMarginStrut); var before = default(CssMarginStrut); var after = default(CssMarginStrut);
        var inlineLines = new List<InlineLine>();
        var atStart = true; var lastClearEmpty = false;
        for (var i = 0; i < entries.Count;)
        {
            var item = entries[i];
            if (item.Inline || item.Float != CssFloatSide.None)
            {
                var start = i;
                while (i < entries.Count && (entries[i].Inline || entries[i].Float != CssFloatSide.None)) i++;
                if (entries.GetRange(start, i - start).Any(static entry =>
                    entry.Float == CssFloatSide.None && TextBlock.CssTextFlowLayout.HasNestedBlocks(entry.Box.Element)))
                {
                    var nested = FormatSharedRun(entries.GetRange(start, i - start), containing.Width, cursor,
                        atStart, true, null, inlineLines, space, new(containing, pending, atStart && topEscapes));
                    var split = entries.GetRange(start, i - start).Select(static entry => entry.InlineParagraph?.Layout.SplitFlow)
                        .First(static result => result is not null)!.Value;
                    before = before.Merge(split.Before); pending = split.Pending;
                    width = Math.Max(width, nested.Width); cursor = nested.Bottom;
                    if (!double.IsFinite(firstBaseline) && double.IsFinite(nested.FirstBaseline)) firstBaseline = nested.FirstBaseline + insets.Top;
                    if (double.IsFinite(nested.Baseline)) baseline = nested.Baseline + insets.Top;
                    atStart &= split.Through;
                    if (!split.Through) lastClearEmpty = split.LastClearEmpty;
                    continue;
                }
                var lineY = atStart && topEscapes ? cursor : cursor + pending.Value;
                var run = PlaceInlineAndFloats(entries, start, i, containing.Width, lineY, space,
                    atStart, inlineLines);
                width = Math.Max(width, run.Width);
                if (run.HasInline)
                {
                    if (atStart && topEscapes) before = before.Merge(pending);
                    if (!double.IsFinite(firstBaseline)) firstBaseline = run.FirstBaseline + insets.Top;
                    cursor = run.Bottom; baseline = run.Baseline + insets.Top;
                    pending = default; atStart = false; lastClearEmpty = false;
                }
                continue;
            }

            item = PlaceBlockBesideFloats(item, containing, space, cursor, pending, atStart && topEscapes);
            entries[i] = item;
            NoteBlockBaseline(item, insets.Top, ref firstBaseline, ref baseline);
            var adjoining = pending.Merge(item.Before);
            width = Math.Max(width, item.Width + item.Margin.Left + item.Margin.Right);
            space.NoteSourceTop(item.Rect.Y - item.Margin.Top);
            if (item.Box.Element is FrameworkElement panel && CssDisplayLayout.IsFlow(panel) && !CssFloatProperties.IsIndependentBox(panel))
                space.AddRange(ExportedRegions(panel).Select(region => region.Offset(item.Rect.X, item.Rect.Y)));
            if (item.Through && !item.HasClearance)
                pending = adjoining.Merge(item.After);
            else
            {
                if (atStart && topEscapes) before = before.Merge(item.HasClearance ? pending : adjoining);
                cursor = item.Rect.Y + item.Height;
                pending = item.After; atStart = false;
                lastClearEmpty = item.HasClearance && item.Height == 0;
            }
            i++;
        }
        var group = CompleteInlineGroup(inlineLines, entries);
        var through = canThrough && atStart;
        if (atStart && topEscapes)
        {
            before = before.Merge(pending);
            if (through) after = before;
        }
        else if (canBottomEscape && !lastClearEmpty)
        {
            var innerMinHeight = Math.Max(0, minHeight - insets.Top - insets.Bottom);
            var innerMaxHeight = Math.Max(innerMinHeight, maxHeight - insets.Top - insets.Bottom);
            if (cursor >= innerMinHeight && cursor <= innerMaxHeight) after = pending;
            else cursor = Math.Clamp(cursor, innerMinHeight, innerMaxHeight);
        }
        else cursor += pending.Value;
        if (!sharesParent) { if (!CssLineClampProperties.Active(owner)) cursor = Math.Max(cursor, space.OwnBottom); through = false; }
        foreach (var region in space.OwnRegions) width = Math.Max(width, Math.Max(region.Width, region.Right));
        if (double.IsPositiveInfinity(containing.Width)) width = Math.Max(width, space.OwnIntrinsicWidth);
        if (!owner.CssIntrinsicMeasure && !owner.CssInlineOuter && CssFloatProperties.ActiveSide(owner) == CssFloatSide.None && double.IsFinite(containing.Width) &&
            (!owner.HasLocalOrAnimatedValue(FrameworkElement.HorizontalAlignmentProperty) || owner.HorizontalAlignment == HorizontalAlignment.Stretch))
            width = containing.Width;
        return new(containing, insets, new Size(Math.Max(0, width), Math.Max(0, cursor)), entries.ToArray(), before, after,
            through, firstBaseline, baseline, sharesParent, version, exclusions,
            space.OwnRegions.Select(region => region.Offset(insets.Left, insets.Top)).ToArray(),
            group.Lines, group.Padding, group.Remaining, owner.CssIntrinsicMeasure);
    }

    private Entry PlaceBlockBesideFloats(Entry item, Size containing, CssFloatSpace space, double cursor,
        CssMarginStrut pending, bool topEscapes)
    {
        // The entry was already measured at this containing width. With no
        // preceding exclusions a second measure cannot change its placement,
        // but can rebuild a deferred first-line projection before installation.
        if (!space.HasFloats)
        {
            var y = topEscapes ? 0 : cursor + pending.Merge(item.Before).Value;
            item.Rect = new(item.X, y, item.Width, item.Height);
            return item;
        }
        var independent = CssFloatProperties.IsIndependentBox(item.Box.Element);
        double? previousY = null;
        for (var pass = 0; pass < 8; pass++)
        {
            var adjoining = pending.Merge(item.Before);
            var hypothetical = topEscapes ? 0 : cursor + adjoining.Value;
            var clearBottom = Math.Max(space.ClearBottom(item.Clear), space.InitialBottom(independent ? CssClearSide.Both : item.Clear));
            var clearance = clearBottom > hypothetical + 0.000001;
            var uncollapsed = topEscapes ? cursor + item.Before.Value : cursor + adjoining.Value;
            var y = clearance ? Math.Max(uncollapsed, clearBottom) : hypothetical;
            var x = item.X;
            if (independent)
            {
                while (true)
                {
                    var band = space.Band(containing.Width, y, item.Height);
                    var left = Math.Max(item.Margin.Left, band.Left);
                    var right = Math.Min(containing.Width - item.Margin.Right, band.Right);
                    var available = Math.Max(0, right - left);
                    var measured = Measure(item.Box, containing, widthLimit: available);
                    if (measured.Width <= available + 0.000001 || !band.Obstructed)
                    {
                        item = measured;
                        x = owner.FlowDirection == FlowDirection.RightToLeft ? right - item.Width : left;
                        // Preserve horizontal auto-margin positioning when the full containing block is available.
                        if (!band.Obstructed) x = item.X;
                        break;
                    }
                    var next = space.NextBottom(y);
                    if (!double.IsFinite(next)) break;
                    y = next;
                }
            }
            else
            {
                var environment = space.At(x, y);
                var measured = Measure(item.Box, containing, environment);
                var nextAdjoining = pending.Merge(measured.Before);
                var nextHypothetical = topEscapes ? 0 : cursor + nextAdjoining.Value;
                var nextClearance = clearBottom > nextHypothetical + 0.000001;
                var nextUncollapsed = topEscapes ? cursor + measured.Before.Value : cursor + nextAdjoining.Value;
                var nextY = nextClearance ? Math.Max(nextUncollapsed, clearBottom) : nextHypothetical;
                item = measured;
                if (Math.Abs(nextY - y) > 0.000001 && previousY != nextY)
                { previousY = y; continue; }
            }
            item.HasClearance = clearance;
            item.Rect = new Rect(x, y, item.Width, item.Height);
            return item;
        }
        var fallback = cursor + pending.Merge(item.Before).Value;
        item.Rect = new(item.X, Math.Max(fallback, space.ClearBottom(item.Clear)), item.Width, item.Height);
        return item;
    }

    private void PlaceFloat(Entry item, double containingWidth, double lineY, CssFloatSpace space,
        double occupiedInlineWidth = 0, double lineHeight = 0)
    {
        var y = Math.Max(0, Math.Max(lineY, Math.Max(space.LastTop,
            Math.Max(space.ClearBottom(item.Clear), space.InitialFloatBottom(item.Float, lineY)))));
        CssMultiColumnLayout.AdjustFloatTop(owner, item.Box.Element, ref y);
        var shape = CssShapeOutsideProperties.Resolve(item.Box.Element, new(item.Width, item.Height), item.Margin, containingWidth);
        while (true)
        {
            var band = space.Band(containingWidth, y, item.OuterHeight);
            var reserve = Math.Abs(y - lineY) < 0.000001 ? occupiedInlineWidth : 0;
            var x = item.Float == CssFloatSide.Right && double.IsFinite(band.Right) ? band.Right - item.OuterWidth : band.Left;
            var regionHeight = CssMultiColumnLayout.AdjustFloatRegionHeight(owner, item.Box.Element, y, item.OuterHeight);
            var candidate = new CssFloatRegion(item.Float, x, y, item.OuterWidth, regionHeight, shape);
            var inlineBand = reserve == 0 ? default : space.Band(containingWidth, lineY, lineHeight,
                useShapes: true, additional: candidate);
            // Margin boxes position floats; the resulting contours decide
            // whether preceding inline content still fits on its source line.
            if ((item.OuterWidth <= band.Right - band.Left + 0.000001 || !band.Obstructed) &&
                (reserve == 0 || reserve <= inlineBand.Right - inlineBand.Left + .000001))
            {
                item.Rect = new(x + item.Margin.Left, y + item.Margin.Top, item.Width, item.Height);
                space.Add(candidate);
                return;
            }
            var next = space.NextBottom(y);
            if (reserve != 0 && lineHeight > 0) next = Math.Min(next, lineY + lineHeight);
            if (!double.IsFinite(next) || next <= y)
            {
                x = item.Float == CssFloatSide.Right && double.IsFinite(containingWidth) ? containingWidth - item.OuterWidth : 0;
                item.Rect = new(x + item.Margin.Left, y + item.Margin.Top, item.Width, item.Height);
                var fallbackRegionHeight = CssMultiColumnLayout.AdjustFloatRegionHeight(owner, item.Box.Element, y, item.OuterHeight);
                space.Add(new(item.Float, x, y, item.OuterWidth, fallbackRegionHeight, shape));
                return;
            }
            y = next;
        }
    }

    private (double Bottom, double FirstBaseline, double Baseline, double Width, bool HasInline) PlaceInlineAndFloats(
        List<Entry> entries, int start, int end, double available, double y, CssFloatSpace space,
        bool firstFormattedLine, List<InlineLine> inlineLines)
    {
        if (entries.GetRange(start, end - start).Any(static item => item.Inline) &&
            (CssLineClampLayout.Participates(owner) ||
            entries.GetRange(start, end - start).Any(static item => TextBlock.CssTextFlowLayout.IsFragmentable(item.Box.Element))))
        {
            var result = FormatSharedRun(entries.GetRange(start, end - start), available, y,
                firstFormattedLine, true, available, inlineLines, space);
            return (result.Bottom, result.FirstBaseline, result.Baseline, result.Width, double.IsFinite(result.FirstBaseline));
        }
        var noWrap = owner.GetValueSourceInternal(TextBlock.TextWrappingProperty).BaseValueSource != BaseValueSource.Default &&
            (TextWrapping)owner.GetValue(TextBlock.TextWrappingProperty)! == TextWrapping.NoWrap;
        var textIndent = (CssTextIndent)owner.GetValue(CssFlowProperties.TextIndentProperty)!;
        var linePadding = CssFlowProperties.UsedLinePadding(owner);
        var firstLineOfRun = firstFormattedLine;
        double CurrentIndent()
        {
            if (!textIndent.Applies(firstLineOfRun, false)) return 0;
            var indent = textIndent.Resolve(available);
            return double.IsFinite(indent) ? indent : 0;
        }
        var buffer = new List<Entry>();
        var placedLines = new List<(Entry[] Items, double Free)>();
        var firstBaseline = double.NaN; var baseline = double.NaN; var maximumWidth = 0d; var hadInline = false;
        void Flush()
        {
            if (buffer.Count == 0) return;
            var metrics = InlineMetrics(buffer);
            var band = space.Band(available, y, metrics.Height, useShapes: true);
            var bandWidth = Math.Max(0, band.Right - band.Left);
            var lineAvailable = bandWidth - CurrentIndent() - 2 * linePadding;
            var free = double.IsFinite(lineAvailable)
                ? lineAvailable - buffer.Sum(entry => entry.OuterWidth) : 0;
            if (!double.IsFinite(free)) free = 0;
            var result = PlaceInline(buffer, 0, buffer.Count, bandWidth, y,
                firstFormattedLine: firstLineOfRun, useTextIndent: true,
                indentBasis: available);
            foreach (var entry in buffer) entry.Rect = new(entry.Rect.X + band.Left, entry.Rect.Y, entry.Rect.Width, entry.Rect.Height);
            placedLines.Add((buffer.ToArray(), free));
            space.NoteSourceTop(y);
            y = result.Bottom;
            if (!double.IsFinite(firstBaseline)) firstBaseline = result.FirstBaseline;
            baseline = result.Baseline;
            maximumWidth = Math.Max(maximumWidth, result.Width + band.Left);
            buffer.Clear();
            firstLineOfRun = false;
        }
        for (var i = start; i < end; i++)
        {
            var item = entries[i];
            if (item.Float != CssFloatSide.None)
            {
                var occupied = buffer.Count == 0 ? 0 : Math.Max(0,
                    buffer.Sum(entry => entry.OuterWidth) + CurrentIndent() + 2 * linePadding);
                PlaceFloat(item, available, y, space, occupied, buffer.Count == 0 ? 0 : InlineMetrics(buffer).Height);
                maximumWidth = Math.Max(maximumWidth, Math.Max(item.OuterWidth, item.Rect.Right + item.Margin.Right));
                continue;
            }
            hadInline = true;
            while (true)
            {
                buffer.Add(item);
                var metrics = InlineMetrics(buffer);
                var used = buffer.Sum(entry => entry.OuterWidth);
                var band = space.Band(available, y, metrics.Height, useShapes: true);
                if (used <= band.Right - band.Left - CurrentIndent() - 2 * linePadding + 0.000001 ||
                    noWrap && buffer.Count > 1 || !band.Obstructed && buffer.Count == 1) break;
                buffer.RemoveAt(buffer.Count - 1);
                if (buffer.Count > 0) { Flush(); continue; }
                var next = space.NextFit(available, y, metrics.Height, used + CurrentIndent() + 2 * linePadding);
                if (!double.IsFinite(next)) { buffer.Add(item); break; }
                y = next;
            }
        }
        Flush();
        if (placedLines.Count > 0)
        {
            var initialAlignment = CssFlowProperties.LineAlignment(owner, isLast: true);
            for (var index = 0; index < placedLines.Count; index++)
            {
                var line = placedLines[index];
                var alignment = CssFlowProperties.LineAlignment(owner,
                    isLast: index == placedLines.Count - 1);
                inlineLines.Add(new InlineLine(line.Items, line.Free, alignment,
                    initialAlignment));
            }
        }
        return (y, firstBaseline, baseline, maximumWidth, hadInline);
    }

    private (double Height, double Ascent) InlineMetrics(List<Entry> entries)
    {
        var parent = CssFlowProperties.LineMetrics(owner);
        var ascent = parent.Baseline; var descent = parent.Height - parent.Baseline; var aligned = 0d;
        foreach (var item in entries)
        {
            var baseline = Baseline(item);
            var alignment = (CssInlineVerticalAlign)item.Box.Element.GetValue(CssFlowProperties.VerticalAlignProperty)!;
            var shift = CssFlowProperties.InlineShift(owner, item.Box.Element, alignment,
                baseline, item.OuterHeight, parent.Height, parent.Ascent, parent.Descent);
            if (alignment.Kind is CssInlineAlignment.Top or CssInlineAlignment.Bottom or CssInlineAlignment.Center)
                aligned = Math.Max(aligned, item.OuterHeight);
            else { ascent = Math.Max(ascent, baseline + shift); descent = Math.Max(descent, item.OuterHeight - baseline - shift); }
        }
        return (Math.Max(aligned, ascent + descent), ascent);
    }
}
