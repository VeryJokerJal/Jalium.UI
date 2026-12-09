using System.Globalization;
using Jalium.UI.Media;
using Jalium.UI.Styling;

namespace Jalium.UI.Controls;

public partial class TextBlock
{
    private IEnumerable<(DependencyObject Source, int Start, int End)> EmphasisCharacters(int start, int length)
    {
        if (length <= 0) return [];

        var end = start + length;
        if (_inlines is not { Count: > 0 })
        {
            var owner = AutospaceStyleSource(this);
            return CssTextEmphasis.Style(owner).Mark.Length > 0
                ? EnumerateEmphasisCharacters(start, end, [(owner, start, end)])
                : [];
        }

        List<(DependencyObject Source, int Start, int End)>? sources = null;
        foreach (var range in GetInlineTextRanges())
        {
            if (range.Start >= end) break;
            if (range.End > start && CssTextEmphasis.Style(range.Run).Mark.Length > 0)
                (sources ??= new()).Add((range.Run, Math.Max(start, range.Start), Math.Min(end, range.End)));
        }
        return sources is null ? [] : EnumerateEmphasisCharacters(start, end, sources);
    }

    private IEnumerable<(DependencyObject Source, int Start, int End)> EnumerateEmphasisCharacters(
        int start, int end, IReadOnlyList<(DependencyObject Source, int Start, int End)> sources)
    {
        var boundaries = StringInfo.ParseCombiningCharacters(_displayText);
        var sourceIndex = 0;
        for (var index = 0; index < boundaries.Length; index++)
        {
            var first = boundaries[index];
            if (first < start) continue;
            if (first >= end) yield break;

            while (sourceIndex < sources.Count && sources[sourceIndex].End <= first)
                sourceIndex++;
            if (sourceIndex == sources.Count) yield break;

            var source = sources[sourceIndex];
            var characterEnd = index + 1 < boundaries.Length ? boundaries[index + 1] : _displayText.Length;
            if (source.Start <= first && CssTextEmphasis.ShouldMark(_displayText.AsSpan(first, characterEnd - first)))
                yield return (source.Source, first, characterEnd);
        }
    }

    private bool HasCssTextEmphasis=>EmphasisCharacters(0,_displayText.Length).Any();

    private void EmphasisLineBounds(int start,int length,ref double above,ref double below)
    {
        foreach(var source in EmphasisCharacters(start,length).Select(range=>range.Source).Distinct())
        {
            if(CssTextEmphasisPainter.Create(source,FontSize,Foreground) is not { } mark)continue;
            if(mark.Under)below=Math.Max(below,mark.Descent+mark.Height);
            else above=Math.Max(above,mark.Ascent+mark.Height);
        }
    }

    private void DrawTextEmphasis(DrawingContext context,in TextLayoutLine line,double lineOriginX,double lineY)
    {
        Dictionary<DependencyObject, CssTextEmphasisPainter.Mark?>? marks = null;
        foreach(var (source,start,end) in EmphasisCharacters(line.StartIndex,line.Length))
        {
            marks ??= new();
            if(!marks.TryGetValue(source,out var mark))marks[source]=mark=CssTextEmphasisPainter.Create(source,FontSize,Foreground);
            if(mark is null)continue;
            var capture=new CssSelectionPainter.GeometryCapture(context);DrawSelection(capture,start,end-start,Brushes.Black);
            // Retained source-range geometry handles bidi, ligatures, spacing,
            // shared paragraphs and font fallback without reshaping prefixes.
            var lineTop=TextLineTop(line,lineY);
            var rects=capture.Rectangles.Where(rect=>Math.Abs(rect.Top-lineTop)<.01).ToArray();
            if(rects.Length==0)
            {
                var a=GetInlineBoundaryX(line,lineOriginX,start);var b=GetInlineBoundaryX(line,lineOriginX,Math.Min(end,line.StartIndex+line.Length));
                CssTextEmphasisPainter.Draw(context,mark,(a+b)/2,lineY+line.Baseline);
            }
            else foreach(var rect in rects)CssTextEmphasisPainter.Draw(context,mark,rect.Left+rect.Width/2,lineY+line.Baseline);
        }
    }
}
