using Jalium.UI;
using Jalium.UI.Controls.Editor;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

public class EditorFeatureTests
{
    [Fact]
    public void EditorView_GetOffsetFromPoint_NegativeX_ShouldClampToLineStart()
    {
        var doc = new TextDocument("abcd\nefgh");
        var view = new EditorView { Document = doc };
        view.UpdateLayout("Cascadia Code", 14);

        int offset = view.GetOffsetFromPoint(new Point(-100, 0), showLineNumbers: false);

        Assert.Equal(0, offset);
    }

    [Fact]
    public void EditorView_GetOffsetFromPoint_LargeX_ShouldClampToLineEnd()
    {
        var doc = new TextDocument("abcd\nefgh");
        var view = new EditorView { Document = doc };
        view.UpdateLayout("Cascadia Code", 14);

        int offset = view.GetOffsetFromPoint(new Point(10000, 0), showLineNumbers: false);

        Assert.Equal(4, offset);
    }

    [Fact]
    public void EditorView_GetOffsetFromPoint_ExactTrailingEdge_ShouldReturnUtf16LineEnd()
    {
        var doc = new TextDocument("A😀");
        var view = new EditorView { Document = doc };
        view.UpdateLayout("Segoe UI", 14);

        Point lineEnd = view.GetPointFromOffset(doc.TextLength, showLineNumbers: false);
        int offset = view.GetOffsetFromPoint(lineEnd, showLineNumbers: false);

        Assert.Equal(doc.TextLength, offset);
    }

    [Fact]
    public void EditorView_GetOffsetFromPoint_LargeY_ShouldClampToLastLine()
    {
        var doc = new TextDocument("a\nbb\nccc");
        var view = new EditorView { Document = doc };
        view.UpdateLayout("Cascadia Code", 14);

        int offset = view.GetOffsetFromPoint(new Point(0, 10000), showLineNumbers: false);
        var line = doc.GetLineByOffset(offset);
        Assert.Equal(3, line.LineNumber);
    }

    [Fact]
    public void EditorView_WhenLineHeightIsZero_ShouldExposeSafeVisibleLines()
    {
        var doc = new TextDocument("a\nb\nc");
        var view = new EditorView { Document = doc };

        Assert.Equal(1, view.FirstVisibleLineNumber);
        Assert.Equal(3, view.LastVisibleLineNumber);
        Assert.True(view.VisibleLineCount >= 1);
    }

    [Fact]
    public void EditorView_TotalContentHeight_WhenLineHeightIsZero_ShouldStillBePositive()
    {
        var doc = new TextDocument("a\nb\nc");
        var view = new EditorView { Document = doc };

        Assert.True(view.TotalContentHeight > 0);
    }

    [Fact]
    public void FindReplaceManager_FindNext_ShouldWrap()
    {
        var doc = new TextDocument("foo bar foo");
        var mgr = new FindReplaceManager
        {
            Document = doc,
            SearchText = "foo"
        };

        var r1 = mgr.FindNext(0);
        var r2 = mgr.FindNext(4);
        var r3 = mgr.FindNext(100);

        Assert.Equal(0, r1!.Value.Offset);
        Assert.Equal(8, r2!.Value.Offset);
        Assert.Equal(0, r3!.Value.Offset);
    }

    [Fact]
    public void FindReplaceManager_FindPrevious_ShouldWrap()
    {
        var doc = new TextDocument("foo bar foo");
        var mgr = new FindReplaceManager
        {
            Document = doc,
            SearchText = "foo"
        };

        var r1 = mgr.FindPrevious(8);
        var r2 = mgr.FindPrevious(0);

        Assert.Equal(0, r1!.Value.Offset);
        Assert.Equal(8, r2!.Value.Offset);
    }

    [Fact]
    public void FindReplaceManager_ReplaceAll_ShouldReturnCount()
    {
        var doc = new TextDocument("a a a");
        var mgr = new FindReplaceManager
        {
            Document = doc,
            SearchText = "a"
        };

        int replaced = mgr.ReplaceAll("b");

        Assert.Equal(3, replaced);
        Assert.Equal("b b b", doc.Text);
    }

    [Fact]
    public void BraceFoldingStrategy_ShouldCreateSectionsForMultilineBraces()
    {
        var doc = new TextDocument("{\n  x\n}\n");
        var strategy = new BraceFoldingStrategy();

        var sections = strategy.CreateFoldings(doc).ToList();

        Assert.Single(sections);
        Assert.Equal(1, sections[0].StartLine);
        Assert.Equal(3, sections[0].EndLine);
    }

    [Fact]
    public void BraceFoldingStrategy_ShouldCaptureStartColumnAndTrimFoldTitle()
    {
        var doc = new TextDocument("else {\n  x\n}\n");
        var strategy = new BraceFoldingStrategy();

        var sections = strategy.CreateFoldings(doc).ToList();

        Assert.Single(sections);
        Assert.Equal(5, sections[0].StartColumn);
        Assert.Equal("else", sections[0].Title);
    }

    [Fact]
    public void BraceFoldingStrategy_AllmanBraceLine_ShouldAnchorToPreviousDeclarationLine()
    {
        var doc = new TextDocument("public class MainWindow\n{\n    int x;\n}\n");
        var strategy = new BraceFoldingStrategy();

        var sections = strategy.CreateFoldings(doc).ToList();

        Assert.Single(sections);
        Assert.Equal(1, sections[0].StartLine);
        Assert.Equal(4, sections[0].EndLine);
        Assert.Equal("public class MainWindow".Length, sections[0].StartColumn);
        Assert.Equal(2, sections[0].GuideStartLine);
        Assert.Equal(4, sections[0].GuideEndLine);
    }

    [Fact]
    public void BraceFoldingStrategy_ShouldCreateSectionsForRegionDirectives()
    {
        var doc = new TextDocument("class C\n{\n    #region Test Region\n    int value;\n    #endregion\n}\n");
        var strategy = new BraceFoldingStrategy();

        var sections = strategy.CreateFoldings(doc).ToList();

        FoldingSection? region = null;
        for (int i = 0; i < sections.Count; i++)
        {
            if (sections[i].StartLine == 3 && sections[i].EndLine == 5)
            {
                region = sections[i];
                break;
            }
        }

        Assert.NotNull(region);
        Assert.Equal(4, region!.StartColumn);
        Assert.Equal("#region Test Region", region.Title);
        Assert.Equal(3, region.GuideStartLine);
        Assert.Equal(5, region.GuideEndLine);
    }

    [Fact]
    public void BraceFoldingStrategy_ShouldSupportNestedRegionDirectives()
    {
        var doc = new TextDocument("#region A\n#region B\nx\n#endregion\n#endregion\n");
        var strategy = new BraceFoldingStrategy();

        var sections = strategy.CreateFoldings(doc).ToList();

        bool hasOuter = false;
        bool hasInner = false;
        for (int i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            if (section.StartLine == 1 && section.EndLine == 5)
                hasOuter = true;
            if (section.StartLine == 2 && section.EndLine == 4)
                hasInner = true;
        }

        Assert.True(hasOuter);
        Assert.True(hasInner);
    }

    [Fact]
    public void XmlFoldingStrategy_ShouldCreateSectionsForNestedElements()
    {
        var doc = new TextDocument("<Grid>\n  <StackPanel>\n    <TextBlock />\n  </StackPanel>\n</Grid>\n");
        var strategy = new XmlFoldingStrategy();

        var sections = strategy.CreateFoldings(doc).ToList();

        Assert.Equal(2, sections.Count);
        var outer = sections.Single(s => s.StartLine == 1 && s.EndLine == 5);
        var inner = sections.Single(s => s.StartLine == 2 && s.EndLine == 4);

        Assert.Equal(0, outer.StartColumn);
        Assert.Equal(1, outer.GuideStartLine);
        Assert.Equal(5, outer.GuideEndLine);
        Assert.Equal(2, inner.StartColumn);
    }

    [Fact]
    public void XmlFoldingStrategy_MultiLineStartTag_ShouldSetGuideStartToTagCloseLine()
    {
        var doc = new TextDocument("<Grid\n    Margin=\"12\">\n    <TextBlock />\n</Grid>\n");
        var strategy = new XmlFoldingStrategy();

        var sections = strategy.CreateFoldings(doc).ToList();

        Assert.Single(sections);
        var section = sections[0];
        Assert.Equal(1, section.StartLine);
        Assert.Equal(4, section.EndLine);
        Assert.Equal(2, section.GuideStartLine);
        Assert.Equal(4, section.GuideEndLine);
    }

    [Fact]
    public void XmlFoldingStrategy_ShouldIgnoreSelfClosingElements()
    {
        var doc = new TextDocument("<Root>\n  <Item />\n</Root>\n");
        var strategy = new XmlFoldingStrategy();

        var sections = strategy.CreateFoldings(doc).ToList();

        Assert.Single(sections);
        Assert.Equal(1, sections[0].StartLine);
        Assert.Equal(3, sections[0].EndLine);
    }

    [Fact]
    public void XmlFoldingStrategy_ShouldFoldMultilineComments()
    {
        var doc = new TextDocument("<!--\n  line\n-->\n");
        var strategy = new XmlFoldingStrategy();

        var sections = strategy.CreateFoldings(doc).ToList();

        Assert.Single(sections);
        Assert.Equal(1, sections[0].StartLine);
        Assert.Equal(3, sections[0].EndLine);
        Assert.Equal(0, sections[0].StartColumn);
    }

    [Fact]
    public void JalxamlSyntaxHighlighter_NumericAttributeValues_ShouldUseNumberClassification()
    {
        var highlighter = JalxamlSyntaxHighlighter.Create();
        const string line = "<Grid Margin=\"0,0\" Width=\"0\" Text=\"Hello\" />";

        var (tokens, _) = highlighter.HighlightLine(1, line, highlighter.GetInitialState());

        Assert.Contains(tokens, t =>
            t.Classification == TokenClassification.Number &&
            line.AsSpan(t.StartOffset, t.Length).SequenceEqual("0,0"));
        Assert.Contains(tokens, t =>
            t.Classification == TokenClassification.Number &&
            line.AsSpan(t.StartOffset, t.Length).SequenceEqual("0"));
    }

    [Fact]
    public void JalxamlSyntaxHighlighter_NonNumericAttributeValue_ShouldRemainString()
    {
        var highlighter = JalxamlSyntaxHighlighter.Create();
        const string line = "<Grid Margin=\"0,Auto\" />";

        var (tokens, _) = highlighter.HighlightLine(1, line, highlighter.GetInitialState());

        Assert.DoesNotContain(tokens, t =>
            t.Classification == TokenClassification.Number &&
            line.AsSpan(t.StartOffset, t.Length).SequenceEqual("0,Auto"));
    }

    [Fact]
    public void FoldingManager_ToggleFold_ShouldChangeState()
    {
        var doc = new TextDocument("{\n  x\n}\n");
        var strategy = new BraceFoldingStrategy();
        var manager = new FoldingManager { Document = doc };
        manager.UpdateFoldings(strategy);

        bool toggled = manager.ToggleFold(1);
        Assert.True(toggled);

        var section = manager.GetFoldingAt(1);
        Assert.NotNull(section);
        Assert.True(section!.IsFolded);
    }

    [Fact]
    public void FoldingManager_Version_ShouldIncreaseWhenStructureOrStateChanges()
    {
        var doc = new TextDocument("{\n  x\n}\n");
        var strategy = new BraceFoldingStrategy();
        var manager = new FoldingManager { Document = doc };

        int initialVersion = manager.Version;
        manager.UpdateFoldings(strategy);
        int afterBuild = manager.Version;
        Assert.True(afterBuild > initialVersion);

        Assert.True(manager.ToggleFold(1));
        int afterToggle = manager.Version;
        Assert.True(afterToggle > afterBuild);

        manager.ExpandAll();
        int afterExpand = manager.Version;
        Assert.True(afterExpand > afterToggle);
    }

    [Fact]
    public void EditorView_GetOffsetFromPoint_WithLineNumbersInGutter_ShouldClampToLineStart()
    {
        var doc = new TextDocument("abcd\nefgh");
        var view = new EditorView { Document = doc };
        view.UpdateLayout("Cascadia Code", 14);

        int offset = view.GetOffsetFromPoint(new Point(0, 0), showLineNumbers: true);

        Assert.Equal(0, offset);
    }

    [Fact]
    public void EditorView_GetPointFromOffset_WithoutLayout_ShouldReturnZero()
    {
        var doc = new TextDocument("abcd");
        var view = new EditorView { Document = doc };

        var point = view.GetPointFromOffset(2, showLineNumbers: false);

        Assert.Equal(Point.Zero, point);
    }

    [Fact]
    public void EditorView_GetPointFromOffset_AfterLayout_ShouldIncreaseYAcrossLines()
    {
        var doc = new TextDocument("a\nb");
        var view = new EditorView { Document = doc };
        view.UpdateLayout("Cascadia Code", 14);

        var firstLinePoint = view.GetPointFromOffset(0, showLineNumbers: false);
        var secondLinePoint = view.GetPointFromOffset(2, showLineNumbers: false);

        Assert.True(secondLinePoint.Y > firstLinePoint.Y);
    }

    [Fact]
    public void EditorView_PointOffsetRoundTrip_WithMixedVariableWidthText_ShouldBeStable()
    {
        var doc = new TextDocument("iiii WWWW 中文😀\tTab");
        var view = new EditorView { Document = doc };
        view.UpdateLayout("Segoe UI", 14);

        var line = doc.GetLineByNumber(1);
        var lineText = doc.GetLineText(1);
        for (int column = 0; column <= line.Length; column++)
        {
            // A caret cannot occupy the middle of one UTF-16 surrogate pair: DirectWrite maps
            // both code units to the same glyph cluster boundary. Verify all valid caret stops.
            if (column > 0
                && column < lineText.Length
                && char.IsSurrogatePair(lineText[column - 1], lineText[column]))
            {
                continue;
            }

            int offset = line.Offset + column;
            Point p = view.GetPointFromOffset(offset, showLineNumbers: false);
            int roundTrip = view.GetOffsetFromPoint(p, showLineNumbers: false);
            Assert.Equal(offset, roundTrip);
        }
    }

    [Fact]
    public void EditorView_GetOffsetFromPoint_NearCharacterBoundary_ShouldPickNearestColumn()
    {
        var doc = new TextDocument("iW");
        var view = new EditorView { Document = doc };
        view.UpdateLayout("Segoe UI", 16);

        Point p1 = view.GetPointFromOffset(1, showLineNumbers: false);
        Point p2 = view.GetPointFromOffset(2, showLineNumbers: false);
        double boundary = (p1.X + p2.X) * 0.5;
        double epsilon = Math.Max(0.05, Math.Min(0.5, (p2.X - p1.X) * 0.25));

        int left = view.GetOffsetFromPoint(new Point(boundary - epsilon, p1.Y), showLineNumbers: false);
        int right = view.GetOffsetFromPoint(new Point(boundary + epsilon, p1.Y), showLineNumbers: false);

        Assert.Equal(1, left);
        Assert.Equal(2, right);
    }

    [Fact]
    public void EditorView_VisibleLineCount_WithoutDocument_ShouldBeOne()
    {
        var view = new EditorView();
        Assert.Equal(1, view.VisibleLineCount);
    }

    [Fact]
    public void FindReplaceManager_CaseSensitive_ShouldRespectCase()
    {
        var doc = new TextDocument("Foo foo");
        var mgr = new FindReplaceManager
        {
            Document = doc,
            SearchText = "foo",
            CaseSensitive = true
        };

        mgr.FindAll();

        Assert.Single(mgr.Results);
        Assert.Equal(4, mgr.Results[0].Offset);
    }

    [Fact]
    public void FindReplaceManager_WholeWord_ShouldExcludePartials()
    {
        var doc = new TextDocument("cat scatter cat");
        var mgr = new FindReplaceManager
        {
            Document = doc,
            SearchText = "cat",
            WholeWord = true
        };

        mgr.FindAll();

        Assert.Equal(2, mgr.Results.Count);
        Assert.Equal(0, mgr.Results[0].Offset);
        Assert.Equal(12, mgr.Results[1].Offset);
    }

    [Fact]
    public void FindReplaceManager_UseRegex_ShouldMatchPattern()
    {
        var doc = new TextDocument("a1 a22 b333");
        var mgr = new FindReplaceManager
        {
            Document = doc,
            SearchText = "a\\d+",
            UseRegex = true
        };

        mgr.FindAll();

        Assert.Equal(2, mgr.Results.Count);
        Assert.Equal(0, mgr.Results[0].Offset);
        Assert.Equal(3, mgr.Results[1].Offset);
    }

    [Fact]
    public void FindReplaceManager_ReplaceCurrent_ShouldReplaceOnlyCurrentMatch()
    {
        var doc = new TextDocument("foo foo");
        var mgr = new FindReplaceManager
        {
            Document = doc,
            SearchText = "foo"
        };

        mgr.FindAll();
        bool replaced = mgr.ReplaceCurrent("bar");

        Assert.True(replaced);
        Assert.Equal("bar foo", doc.Text);
    }

    [Fact]
    public void FindReplaceManager_DocumentMutation_ShouldInvalidateCachedResults()
    {
        var doc = new TextDocument("x x");
        var mgr = new FindReplaceManager
        {
            Document = doc,
            SearchText = "x"
        };

        mgr.FindAll();
        Assert.Equal(2, mgr.Results.Count);

        doc.Insert(0, "x ");

        Assert.Empty(mgr.Results);
        Assert.Null(mgr.CurrentResult);
    }

    [Fact]
    public void FoldingManager_CollapseExpandAll_ShouldToggleHasFoldedSections()
    {
        var doc = new TextDocument("{\n  x\n}\n");
        var manager = new FoldingManager { Document = doc };
        manager.UpdateFoldings(new BraceFoldingStrategy());

        manager.CollapseAll();
        Assert.True(manager.HasFoldedSections);

        manager.ExpandAll();
        Assert.False(manager.HasFoldedSections);
    }

    [Fact]
    public void FoldingManager_UpdateFoldings_ShouldPreserveFoldedState()
    {
        var doc = new TextDocument("{\n  x\n}\n");
        var manager = new FoldingManager { Document = doc };
        var strategy = new BraceFoldingStrategy();

        manager.UpdateFoldings(strategy);
        Assert.True(manager.ToggleFold(1));
        Assert.True(manager.GetFoldingAt(1)!.IsFolded);

        manager.UpdateFoldings(strategy);

        Assert.True(manager.GetFoldingAt(1)!.IsFolded);
    }

    [Fact]
    public void FoldingManager_IsLineHidden_ShouldRespectFoldState()
    {
        var doc = new TextDocument("{\n  x\n}\n");
        var manager = new FoldingManager { Document = doc };
        manager.UpdateFoldings(new BraceFoldingStrategy());

        Assert.True(manager.ToggleFold(1));
        Assert.False(manager.IsLineHidden(1));
        Assert.True(manager.IsLineHidden(2));
        Assert.True(manager.IsLineHidden(3));
    }

    [Fact]
    public void EditorView_GetPointFromOffset_WhenLineHidden_ShouldProjectToFoldHeader()
    {
        var doc = new TextDocument("{\n  x\n}\nnext");
        var manager = new FoldingManager { Document = doc };
        manager.UpdateFoldings(new BraceFoldingStrategy());
        Assert.True(manager.ToggleFold(1));

        var view = new EditorView
        {
            Document = doc,
            Folding = manager
        };
        view.UpdateLayout("Cascadia Code", 14);

        var headerPoint = view.GetPointFromOffset(doc.GetLineByNumber(1).Offset, showLineNumbers: false);
        var hiddenPoint = view.GetPointFromOffset(doc.GetLineByNumber(2).Offset, showLineNumbers: false);
        Assert.Equal(headerPoint.Y, hiddenPoint.Y);

        int nextVisibleLine = manager.GetFoldingAt(1)!.EndLine + 1;
        var nextVisiblePoint = view.GetPointFromOffset(doc.GetLineByNumber(nextVisibleLine).Offset, showLineNumbers: false);
        Assert.True(nextVisiblePoint.Y > hiddenPoint.Y);
    }

    [Fact]
    public void EditorView_GetOffsetFromPoint_WhenLineHidden_ShouldMapToFoldHeaderAnchor()
    {
        var doc = new TextDocument("{\n  x\n}\nnext");
        var manager = new FoldingManager { Document = doc };
        manager.UpdateFoldings(new BraceFoldingStrategy());
        Assert.True(manager.ToggleFold(1));

        var view = new EditorView
        {
            Document = doc,
            Folding = manager
        };
        view.UpdateLayout("Cascadia Code", 14);

        var hiddenLine = doc.GetLineByNumber(2);
        Point hiddenPoint = view.GetPointFromOffset(hiddenLine.Offset, showLineNumbers: false);
        int mappedOffset = view.GetOffsetFromPoint(hiddenPoint, showLineNumbers: false);

        var headerLine = doc.GetLineByNumber(1);
        int expectedAnchorOffset = headerLine.Offset + headerLine.Length;
        Assert.Equal(expectedAnchorOffset, mappedOffset);
    }

    [Fact]
    public void EditorView_InvalidateFromLine_ShouldPreserveEarlierHighlightState()
    {
        var doc = new TextDocument("a\nb\nc\nd");
        var highlighter = new CountingSyntaxHighlighter();
        var view = new EditorView
        {
            Document = doc,
            Highlighter = highlighter
        };
        view.UpdateLayout("Cascadia Code", 14);

        int line4Offset = doc.GetLineByNumber(4).Offset;
        Assert.True(view.TryGetTokenAtOffset(line4Offset, out _, out _, out _));
        int firstPassCalls = highlighter.HighlightCallCount;
        Assert.True(firstPassCalls >= 4);

        Assert.True(view.TryGetTokenAtOffset(line4Offset, out _, out _, out _));
        Assert.Equal(firstPassCalls, highlighter.HighlightCallCount);

        view.InvalidateFromLine(3);
        Assert.True(view.TryGetTokenAtOffset(line4Offset, out _, out _, out _));
        int delta = highlighter.HighlightCallCount - firstPassCalls;
        Assert.InRange(delta, 2, 3);
    }

    [Fact]
    public void EditorView_RenderSyntaxHighlightedPreviewLine_ShouldColorTokensAndKeepPrefixNeutral()
    {
        var doc = new TextDocument("alpha beta");
        var keywordBrush = new SolidColorBrush(Color.FromRgb(220, 40, 40));
        var stringBrush = new SolidColorBrush(Color.FromRgb(40, 120, 220));
        var neutralBrush = new SolidColorBrush(Color.FromRgb(210, 210, 210));
        var view = new EditorView
        {
            Document = doc,
            Highlighter = new PreviewSyntaxHighlighter(),
            ClassificationBrushResolver = (classification, fallback) => classification switch
            {
                TokenClassification.Keyword => keywordBrush,
                TokenClassification.String => stringBrush,
                _ => fallback,
            }
        };
        var drawingContext = new TextRecordingDrawingContext();

        view.RenderSyntaxHighlightedPreviewLine(
            drawingContext,
            1,
            ">1 ",
            doc.GetLineText(1),
            new Point(0, 0),
            "Cascadia Code",
            13,
            neutralBrush);

        Assert.Contains(drawingContext.Texts, item => item.Text == ">1 " && ReferenceEquals(item.Foreground, neutralBrush));
        Assert.Contains(drawingContext.Texts, item => item.Text == "alpha" && ReferenceEquals(item.Foreground, keywordBrush));
        Assert.Contains(drawingContext.Texts, item => item.Text == " beta" && ReferenceEquals(item.Foreground, stringBrush));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditorView_ReusesTextRunsUntilTheirDrawInputsChange(bool highlight)
    {
        var document = new TextDocument("alpha beta");
        var keywordBrush = Brushes.Red;
        var view = new EditorView
        {
            Document = document,
            Highlighter = highlight ? new PreviewSyntaxHighlighter() : null,
            ClassificationBrushResolver = (classification, fallback) =>
                classification == TokenClassification.Keyword ? keywordBrush : fallback,
        };
        var caret = new CaretManager();
        var selection = new SelectionManager();

        FormattedText[] Draw(double size, Brush brush)
        {
            var context = new TextRecordingDrawingContext();
            view.UpdateLayout("Cascadia Code", size);
            view.Render(context, new Size(500, 40), caret, selection,
                showLineNumbers: false, highlightCurrentLine: false,
                brush, brush, brush, brush, brush, brush,
                "Cascadia Code", size, FontWeights.Normal, FontStyles.Normal, suppressCaret: true);
            return context.Texts.ToArray();
        }

        var first = Draw(14, Brushes.Black);
        view.HorizontalOffset = 2;
        var scrolled = Draw(14, Brushes.Black);
        Assert.Equal(highlight ? 2 : 1, first.Length);
        for (int i = 0; i < first.Length; i++)
            Assert.Same(first[i], scrolled[i]);

        keywordBrush = Brushes.Blue;
        var recolored = Draw(14, Brushes.Green);
        Assert.Same(highlight ? Brushes.Blue : Brushes.Green, recolored[0].Foreground);
        Assert.Same(highlight ? Brushes.Red : Brushes.Black, first[0].Foreground);

        document.Replace(0, 5, "delta");
        var edited = Draw(14, Brushes.Green);
        Assert.Equal(highlight ? "delta" : "delta beta", edited[0].Text);
        Assert.Equal(highlight ? "alpha" : "alpha beta", first[0].Text);

        var resized = Draw(18, Brushes.Green);
        Assert.Equal(18, resized[0].FontSize);
        Assert.Equal(14, edited[0].FontSize);
    }

    [Fact]
    public void EditorView_LineNumberCacheIsSharedByBothGutterPassesAndTracksAppearance()
    {
        const string family = "Cascadia Code";
        var view = new EditorView { Document = new TextDocument("alpha\nbeta"), ViewportHeight = 80 };
        view.UpdateLayout(family, 14);
        var caret = new CaretManager();
        using var combined = new TextRecordingDrawingContext();
        view.Render(combined, new Size(500, 80), caret, new SelectionManager(),
            showLineNumbers: true, highlightCurrentLine: false, Brushes.Black, Brushes.Black,
            Brushes.Black, Brushes.Red, Brushes.White, Brushes.White,
            family, 14, FontWeights.Normal, FontStyles.Normal, suppressCaret: true);
        var original = Assert.Single(combined.Texts, text => text.Text == "2");

        view.VerticalOffset = 3;
        using var gutter = new TextRecordingDrawingContext();
        view.RenderLineNumbers(gutter, caret, Brushes.Black, Brushes.Red, family, 14);
        Assert.Same(original, Assert.Single(gutter.Texts, text => text.Text == "2"));

        view.UpdateLayout(family, 16);
        using var updated = new TextRecordingDrawingContext();
        view.RenderLineNumbers(updated, caret, Brushes.Black, Brushes.Blue, family, 16);
        var changed = Assert.Single(updated.Texts, text => text.Text == "2");
        Assert.Equal(16, changed.FontSize);
        Assert.Same(Brushes.Blue, changed.Foreground);
        Assert.Equal(14, original.FontSize);
        Assert.Same(Brushes.Red, original.Foreground);
    }

    [Fact]
    public void MinimapRenderer_LineStripsTrackPositionDocumentChangesAndSize()
    {
        var document = new TextDocument("abc\n  defgh");
        var view = new EditorView { Document = document };
        var renderer = new MinimapRenderer();

        Rect[] Draw(Rect bounds)
        {
            using var context = new TextRecordingDrawingContext();
            renderer.Render(context, document, view, null, bounds, Brushes.White, Brushes.Black, Brushes.Blue);
            return context.Rectangles.Where(item => ReferenceEquals(item.Brush, Brushes.Black)).Select(item => item.Bounds).ToArray();
        }

        var first = Draw(new Rect(10, 3, 60, 100));
        var moved = Draw(new Rect(30, 13, 60, 100));
        Assert.Equal(2, first.Length);
        Assert.Equal(new Rect(first[0].X + 20, first[0].Y + 10, first[0].Width, first[0].Height), moved[0]);

        document.Replace(0, 3, " abcdef");
        var edited = Draw(new Rect(30, 13, 60, 100));
        Assert.True(edited[0].X > moved[0].X);
        Assert.True(edited[0].Width > moved[0].Width);

        var resized = Draw(new Rect(30, 13, 4, 120));
        Assert.True(resized[0].Width < edited[0].Width);
        Assert.True(resized[1].Y > edited[1].Y);
    }

    [Fact]
    public void RegexHighlighter_RechecksOverlappingMatchAfterHigherPriorityRule()
    {
        var highlighter = new RegexSyntaxHighlighter();
        highlighter.Rules.Add(new HighlightingRule("xa", TokenClassification.Keyword));
        highlighter.Rules.Add(new HighlightingRule("ab|bc", TokenClassification.String));

        var (tokens, _) = highlighter.HighlightLine(1, " xabc", highlighter.GetInitialState());

        Assert.Equal(new SyntaxToken[]
        {
            new(0, 1, TokenClassification.PlainText),
            new(1, 2, TokenClassification.Keyword),
            new(3, 2, TokenClassification.String),
        }, tokens);
    }

    [Fact]
    public void RegexHighlighter_UsesCurrentStartOffsetAndContinuesMultilineSpans()
    {
        var highlighter = new RegexSyntaxHighlighter();
        highlighter.Rules.Add(new HighlightingRule(@"\Gx", TokenClassification.Keyword));
        highlighter.SpanRules.Add(new SpanRule(@"/\*", @"\*/", TokenClassification.Comment));

        var (first, state) = highlighter.HighlightLine(1, "  x /* open", highlighter.GetInitialState());
        var (second, endState) = highlighter.HighlightLine(2, "continued */  x", state);

        Assert.Equal(new SyntaxToken[]
        {
            new(0, 2, TokenClassification.PlainText),
            new(2, 1, TokenClassification.Keyword),
            new(3, 1, TokenClassification.PlainText),
            new(4, 7, TokenClassification.Comment),
        }, first);
        Assert.Equal(new SyntaxToken[]
        {
            new(0, 12, TokenClassification.Comment),
            new(12, 2, TokenClassification.PlainText),
            new(14, 1, TokenClassification.Keyword),
        }, second);
        Assert.Equal(highlighter.GetInitialState(), endState);
    }

    [Fact]
    public void BracketMatcher_FindMatchingBracketPair_WhenCaretAfterOpen_ShouldReturnPair()
    {
        var doc = new TextDocument("a(b)c");

        var pair = BracketMatcher.FindMatchingBracketPair(doc, 2);

        Assert.True(pair.HasValue);
        Assert.Equal(1, pair.Value.bracketOffset);
        Assert.Equal(3, pair.Value.matchOffset);
    }

    [Fact]
    public void BracketMatcher_FindMatchingBracketPair_WhenCaretOnClose_ShouldReturnPair()
    {
        var doc = new TextDocument("a(b)c");

        var pair = BracketMatcher.FindMatchingBracketPair(doc, 3);

        Assert.True(pair.HasValue);
        Assert.Equal(3, pair.Value.bracketOffset);
        Assert.Equal(1, pair.Value.matchOffset);
    }

    [Fact]
    public void BracketMatcher_FindMatchingBracketPair_WhenNoBracketNearby_ShouldReturnNull()
    {
        var doc = new TextDocument("abc");

        var pair = BracketMatcher.FindMatchingBracketPair(doc, 1);

        Assert.False(pair.HasValue);
    }

    private sealed class CountingSyntaxHighlighter : ISyntaxHighlighter
    {
        public int HighlightCallCount { get; private set; }

        public object? GetInitialState() => null;

        public (SyntaxToken[] tokens, object? stateAtLineEnd) HighlightLine(int lineNumber, string lineText, object? stateAtLineStart)
        {
            HighlightCallCount++;
            if (lineText.Length == 0)
                return ([], null);

            return ([new SyntaxToken(0, lineText.Length, TokenClassification.PlainText)], null);
        }
    }

    private sealed class PreviewSyntaxHighlighter : ISyntaxHighlighter
    {
        public object? GetInitialState() => null;

        public (SyntaxToken[] tokens, object? stateAtLineEnd) HighlightLine(int lineNumber, string lineText, object? stateAtLineStart)
        {
            return ([
                new SyntaxToken(0, 5, TokenClassification.Keyword),
                new SyntaxToken(5, lineText.Length - 5, TokenClassification.String),
            ], null);
        }
    }

    private sealed class TextRecordingDrawingContext : DrawingContextAdapter
    {
        public List<FormattedText> Texts { get; } = [];
        public List<(Brush? Brush, Rect Bounds)> Rectangles { get; } = [];

        public override void DrawLine(Pen pen, Point point0, Point point1) { }
        public override void DrawRectangle(Brush? brush, Pen? pen, Rect rectangle) => Rectangles.Add((brush, rectangle));
        public override void DrawRoundedRectangle(Brush? brush, Pen? pen, Rect rectangle, double radiusX, double radiusY) { }
        public override void DrawEllipse(Brush? brush, Pen? pen, Point center, double radiusX, double radiusY) { }
        public override void DrawText(FormattedText formattedText, Point origin) => Texts.Add(formattedText);
        public override void DrawGeometry(Brush? brush, Pen? pen, Geometry geometry) { }
        public override void DrawImage(ImageSource imageSource, Rect rectangle) { }
        public override void DrawBackdropEffect(Rect rectangle, IBackdropEffect effect, CornerRadius cornerRadius) { }
        public override void PushTransform(Transform transform) { }
        public override void PushClip(Geometry clipGeometry) { }
        public override void PushOpacity(double opacity) { }
        public override void Pop() { }
        public override void Close() { }
    }
}
