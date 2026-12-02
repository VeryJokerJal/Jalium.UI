using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.UI.Media.Rendering;
using Jalium.UI.Styling;
using CssStyles = Jalium.UI.Styling.Css;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class CssLayoutAllocationTests
{
    [Fact]
    public void OrdinaryPanelTraversalAllocatesNoCssIterators()
    {
        var panel = new StackPanel();
        panel.Children.Add(new Border());
        CssContentsLayout.Observe(CssDisplayMode.Contents);

        Assert.False(CssTableLayout.HasMisparentedParts(panel));
        Assert.Empty(CssTableLayout.EnumerateFlowTables(panel));
        Assert.Null(CssContentsLayout.Project(panel, includeInactive: false));

        int projectedChildren = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 128; index++)
        {
            if (CssTableLayout.HasMisparentedParts(panel)) projectedChildren++;
            foreach (var _ in CssTableLayout.EnumerateFlowTables(panel)) projectedChildren++;
            projectedChildren += CssContentsLayout.Project(panel, includeInactive: false)?.Length ?? 0;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

        Assert.Equal(0, projectedChildren);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void OrdinaryControlsAllocateNoCssPaintState()
    {
        var panel = new StackPanel();
        var child = new Border();
        panel.Children.Add(child);
        var recorder = new DrawingRecorder();

        Assert.True(HasNoCssPaintState(panel, child, recorder));

        int ordinaryControls = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 128; index++)
        {
            if (HasNoCssPaintState(panel, child, recorder))
                ordinaryControls++;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

        Assert.Equal(128, ordinaryControls);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void PositionedPaintListsReuseTheirStorageAfterWarmup()
    {
        var root = new Grid();
        var content = new StackPanel();
        root.Children.Add(content);
        for (int index = 0; index < 12; index++)
        {
            var child = new Border();
            CssStyles.SetStyle(child, "position: fixed; left: 8px; top: 8px; width: 48px; height: 32px");
            content.Children.Add(child);
        }

        CssEvaluationScheduler.FlushIfPending(root.Dispatcher);
        root.Measure(new Size(200, 120));
        root.Arrange(new Rect(0, 0, 200, 120));
        for (int index = 0; index < 2; index++)
        {
            using var warm = CssPositionedLayout.PaintChildren(root);
            Assert.NotNull(warm);
            Assert.Equal(13, warm.Count);
            Assert.True(warm[12].Promoted);
        }

        int paintedChildren = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 256; index++)
        {
            using var painted = CssPositionedLayout.PaintChildren(root);
            paintedChildren += painted!.Count;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

        Assert.Equal(13 * 256, paintedChildren);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void PositionedLayoutRefreshReusesTheSortedSnapshotAfterWarmup()
    {
        const int refreshCount = 256;
        var root = new Grid();
        var content = new StackPanel();
        root.Children.Add(content);
        for (int index = 0; index < 12; index++)
        {
            var child = new Border();
            CssStyles.SetStyle(child, "position: fixed; left: 8px; top: 8px; width: 48px; height: 32px");
            content.Children.Add(child);
        }

        CssEvaluationScheduler.FlushIfPending(root.Dispatcher);
        root.Measure(new Size(200, 120));
        root.Arrange(new Rect(0, 0, 200, 120));
        for (int index = 0; index < 32; index++)
        {
            CssPositionedLayout.BeginArrange();
            CssPositionedLayout.EndArrange(content, completed: true);
        }

        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < refreshCount; index++)
        {
            CssPositionedLayout.BeginArrange();
            CssPositionedLayout.EndArrange(content, completed: true);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

        // Fixed-position geometry still allocates. This leaves room for that work
        // while catching the old per-refresh list and sort buffers.
        Assert.InRange(allocated, 0L, 512L * refreshCount);
    }

    [Fact]
    public void AnonymousTableRemainsInFlowWhenCellsNeedAWrapper()
    {
        var panel = new StackPanel();
        var cell = new Border();
        panel.Children.Add(cell);
        CssStyles.SetStyle(cell, "display: table-cell");

        Assert.True(CssTableLayout.HasMisparentedParts(panel));
        var box = Assert.IsType<CssTableAnonymousBox>(Assert.Single(CssTableLayout.FlowChildren(panel)).Element);
        Assert.Same(box, Assert.Single(CssTableLayout.EnumerateFlowTables(panel)));
        Assert.Same(cell, Assert.Single(box.Items));

        CssStyles.SetStyle(cell, "");
        Assert.False(CssTableLayout.HasMisparentedParts(panel));
        Assert.Empty(CssTableLayout.EnumerateFlowTables(panel));
    }

    [Fact]
    public void ContentsChildrenStillProjectIntoTheirPanelsInOrder()
    {
        var panel = new StackPanel();
        var contents = new StackPanel();
        var first = new Border();
        var last = new Border();
        contents.Children.Add(first);
        panel.Children.Add(contents);
        panel.Children.Add(last);
        CssStyles.SetStyle(contents, "display: contents");

        Assert.Collection(CssContentsLayout.Project(panel, includeInactive: false)!,
            child => Assert.Same(first, child),
            child => Assert.Same(last, child));
    }

    private static bool HasNoCssPaintState(StackPanel panel, Border child, DrawingContext context)
    {
        using var positioned = CssPositionedLayout.PaintChildren(panel);
        bool tableBackgroundPainted = false;
        bool tableBorderPainted = false;
        CssTableLayout.PaintGridBeforeChild(panel, child, context, ref tableBackgroundPainted, ref tableBorderPainted);
        return !tableBackgroundPainted && !tableBorderPainted
            && !CssTableLayout.CollapsedDecoration(child)
            && CssTableLayout.GridChildClip(panel, child) is null
            && CssTableLayout.CaptionPaintChildren(panel) is null
            && positioned is null
            && CssMaskPainter.Begin(panel, context) is null;
    }
}
