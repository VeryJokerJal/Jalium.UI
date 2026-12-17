using System.Runtime.CompilerServices;
using Jalium.UI.Controls;
using Jalium.UI.Styling;

namespace Jalium.UI.Tests;

[Collection("macOS Window globals")]
public sealed class CssSchedulerLifetimeTests
{
    private sealed class CountingPanel : StackPanel
    {
        public int Walks { get; set; }

        protected internal override System.Collections.IEnumerator LogicalChildren
        {
            get
            {
                Walks++;
                return base.LogicalChildren;
            }
        }
    }

    [Fact]
    public void FontInvalidationsCoalesceUntilTheNextRead()
    {
        var root = new CountingPanel();
        Css.SetStyleSheet(root, "@font-face { font-family: Unused; src: local(Unused); }");
        Assert.Empty(Css.GetFontLoadErrors(root));
        root.Walks = 0;
        var node = CssNode.Get(root);
        for (int i = 0; i < 64; i++)
            CssFontFaces.Invalidate(node);
        Assert.Equal(0, root.Walks);
        Assert.Empty(Css.GetFontLoadErrors(root));
        Assert.Equal(1, root.Walks);
        Assert.Empty(Css.GetFontLoadErrors(root));
        Assert.Equal(1, root.Walks);
    }

    [Fact]
    public void NestedDocumentWalkRetainsSiblingOrderAndRecoversAfterException()
    {
        var leaf = new Border();
        var branch = new Border { Child = leaf };
        var sibling = new Border();
        var root = new StackPanel { Children = { branch, sibling } };
        var node = CssNode.Get(root);
        var visited = new List<DependencyObject>();
        CssEvaluationScheduler.VisitSubtree(node, current =>
        {
            visited.Add(current.Target);
            if (current.Target == branch)
                Assert.Throws<InvalidOperationException>(() =>
                    CssEvaluationScheduler.VisitSubtree(node, nested =>
                    {
                        if (nested.Target == leaf) throw new InvalidOperationException();
                    }));
        });
        Assert.Equal(new DependencyObject[] { root, branch, leaf, sibling }, visited);
        visited.Clear();
        CssEvaluationScheduler.VisitSubtree(node, current => visited.Add(current.Target));
        Assert.Equal(new DependencyObject[] { root, branch, leaf, sibling }, visited);
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void PendingInvalidationsDoNotOwnDetachedVisualsOrTheirData(bool subtree)
    {
        var weak = EnqueueDetached(subtree);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Assert.False(weak.Visual.IsAlive); Assert.False(weak.Data.IsAlive);
    }

    [Fact]
    public void QueuedChangesStillApplyAfterCollectionWhenTheVisualTreeIsAlive()
    {
        var child = new Border(); var root = new StackPanel(); root.Children.Add(child);
        Css.SetClass(child, "queued"); Css.SetStyleSheet(root, ".queued { opacity:.25 }");
        CssEvaluationScheduler.FlushIfPending(root.Dispatcher); Assert.Equal(.25, child.Opacity);
        Css.SetStyleSheet(root, ".queued { opacity:.75 }");
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        CssEvaluationScheduler.FlushIfPending(root.Dispatcher); Assert.Equal(.75, child.Opacity);
        GC.KeepAlive(root); GC.KeepAlive(child);
    }

    [Fact]
    public void NestedWalkReleasesTheSecondTreeEvenWhenItsCallbackThrows()
    {
        var weak = WalkNestedTree();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(weak.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference WalkNestedTree()
    {
        var outer = CssNode.Get(new Border());
        var child = new Border();
        var inner = CssNode.Get(new StackPanel { Children = { new Border(), child } });
        CssEvaluationScheduler.VisitSubtree(outer, _ =>
            Assert.Throws<InvalidOperationException>(() =>
                CssEvaluationScheduler.VisitSubtree(inner, current =>
                {
                    if (current != inner)
                        throw new InvalidOperationException();
                })));
        return new WeakReference(child);
    }

    [Fact]
    public void CompletedSubtreeWalkDoesNotRetainVisualsOrTheirData()
    {
        var weak = EvaluateDetachedSubtree();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Assert.False(weak.Visual.IsAlive);
        Assert.False(weak.Data.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Visual, WeakReference Data) EvaluateDetachedSubtree()
    {
        var data = new object();
        var child = new Border { DataContext = data };
        var root = new StackPanel();
        root.Children.Add(child);
        Css.SetStyle(child, "opacity:.5");
        CssEvaluationScheduler.EvaluateSubtree(CssNode.Get(root));
        Assert.Equal(.5, child.Opacity);
        return (new WeakReference(root), new WeakReference(data));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Visual, WeakReference Data) EnqueueDetached(bool subtree)
    {
        var data = new object(); var visual = new Border { DataContext = data };
        Css.SetStyle(visual, "opacity:.5");
        if (subtree) CssEvaluationScheduler.InvalidateSubtree(CssNode.Get(visual));
        else CssEvaluationScheduler.InvalidateElement(CssNode.Get(visual));
        return (new WeakReference(visual), new WeakReference(data));
    }
}
