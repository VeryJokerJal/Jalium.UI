using Jalium.UI.Media;
using Jalium.UI.Media.Effects;
using Jalium.UI.Styling;

namespace Jalium.UI.Controls;

public partial class TextBlock
{
    private readonly record struct InlineShadowSegment(int Start, int End, Effect? Effect);

    private List<InlineShadowSegment>? GetInlineShadowSegments(DrawingContext context, in TextLayoutLine line)
    {
        if (_inlines is null || line.Length == 0 ||
            context is not IEffectDrawingContext
                { IsElementEffectCaptureEnabled: true, SupportsCssTextShadowsOnly: true } ||
            context is not IOffsetDrawingContext)
            return null;

        var rootEffect = CssTextShadowProperties.Value(this);
        var lineStart = line.StartIndex;
        var lineEnd = lineStart + line.Length;
        List<InlineShadowSegment>? segments = null;
        void Add(int start, int end, Effect? effect)
        {
            if (end <= start) return;
            if (segments is null)
            {
                if (ReferenceEquals(effect, rootEffect)) return;
                segments = new List<InlineShadowSegment>();
                if (start > lineStart)
                    segments.Add(new(lineStart, start, rootEffect));
            }
            if (segments.Count > 0 && segments[^1] is var previous &&
                previous.End == start && ReferenceEquals(previous.Effect, effect))
                segments[^1] = previous with { End = end };
            else
                segments.Add(new(start, end, effect));
        }

        var cursor = lineStart;
        var ranges = GetInlineTextRanges();
        var low = 0;
        var high = ranges.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (ranges[middle].End <= lineStart) low = middle + 1;
            else high = middle;
        }
        for (var index = low; index < ranges.Count; index++)
        {
            var range = ranges[index];
            if (range.Start >= lineEnd) break;
            var start = Math.Max(range.Start, lineStart);
            var end = Math.Min(range.End, lineEnd);
            if (end <= start) continue;
            Add(cursor, start, rootEffect);
            Add(start, end, CssTextShadowProperties.Value(range.Run));
            cursor = end;
        }
        Add(cursor, lineEnd, rootEffect);
        return segments;
    }
}
