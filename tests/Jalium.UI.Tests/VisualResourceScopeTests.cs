using Jalium.UI.Controls;
using Jalium.UI.Media;
using Xunit;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class VisualResourceScopeTests
{
    [Fact]
    public void MovingVisualSubtreeInvalidatesCachedHitsAndMisses()
    {
        const string key = "SubtreeAccent";
        var first = new VisualHost();
        var second = new VisualHost();
        var a = new SolidColorBrush(Color.FromRgb(1, 2, 3));
        var b = new SolidColorBrush(Color.FromRgb(4, 5, 6));
        first.Resources[key] = a;
        second.Resources[key] = b;
        var leaf = new Border();
        var tree = new VisualHost();
        tree.Attach(leaf);
        leaf.SetResourceReference(Border.BackgroundProperty, key);

        Assert.Null(leaf.TryFindResource(key));
        Assert.Null(leaf.Background);
        first.Attach(tree);
        Assert.Same(a, leaf.TryFindResource(key));
        Assert.Same(a, leaf.Background);

        first.Detach(tree);
        Assert.Null(leaf.TryFindResource(key));
        second.Attach(tree);
        Assert.Same(b, leaf.TryFindResource(key));
        Assert.Same(b, leaf.Background);
        second.Detach(tree);
        first.Attach(tree);
        Assert.Same(a, leaf.TryFindResource(key));
        Assert.Same(a, leaf.Background);
    }

    private sealed class VisualHost : FrameworkElement
    {
        public void Attach(Visual visual) => AddVisualChild(visual);
        public void Detach(Visual visual) => RemoveVisualChild(visual);
    }
}
