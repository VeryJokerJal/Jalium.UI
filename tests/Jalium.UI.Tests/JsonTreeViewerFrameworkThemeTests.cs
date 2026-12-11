using System.Text.Json;
using Jalium.UI.Controls;
using Jalium.UI.Data;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class JsonTreeViewerFrameworkThemeTests
{
    public JsonTreeViewerFrameworkThemeTests() => ScrollBarTemplateTestHelper.Register();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FrameworkThemeCreatesEditorsWhenJsonArrivesBeforeOrAfterTheTemplate(bool populateBeforeTemplate)
    {
        var viewer = new JsonTreeViewer { IsEditable = true };
        if (!populateBeforeTemplate) Layout(viewer);

        viewer.JsonText = "{\"count\":7,\"label\":\"JSON source\"}";
        viewer.ExpandAll();
        Layout(viewer);

        var root = Assert.IsType<JsonTreeNode>(viewer.RootNode);
        Assert.Equal(2, root.Children.Count);
        var count = Assert.Single(root.Children, node => node.Key == "count");
        var presenter = Presenter(viewer, count);
        Assert.Same(viewer, presenter.Viewer);
        Assert.True(presenter.IsEditable);
        Assert.Equal("7", presenter.ValueText);
        Assert.True(presenter.ActualWidth > 0 && presenter.ActualHeight > 0);
        Assert.IsType<TextBox>(presenter.FindName("PART_ValueEditor"));
        var rootItem = Assert.Single(Descendants<TreeViewItem>(viewer), item => ReferenceEquals(item.Tag, root));
        Assert.True(rootItem.IsExpanded);
        rootItem.SetCurrentValue(TreeViewItem.IsExpandedProperty, false);
        Assert.False(root.IsExpanded);
        root.IsExpanded = true;
        Assert.True(rootItem.IsExpanded);
        Assert.NotNull(BindingOperations.GetBindingExpression(rootItem, TreeViewItem.IsExpandedProperty));
    }

    [Fact]
    public void FrameworkThemeEditorCommitsThroughItsTextPartAndPreservesTheBoundJsonTree()
    {
        var source = new TextBox { Text = "{\"count\":7,\"label\":\"JSON source\"}" };
        var viewer = new JsonTreeViewer { IsEditable = true };
        viewer.SetBinding(JsonTreeViewer.JsonTextProperty, new Binding(nameof(TextBox.Text))
        {
            Source = source, Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        Layout(viewer);
        var root = Assert.IsType<JsonTreeNode>(viewer.RootNode);
        var count = Assert.Single(root.Children, node => node.Key == "count");
        var presenter = Presenter(viewer, count);
        var editor = Assert.IsType<TextBox>(presenter.FindName("PART_ValueEditor"));

        Assert.True(viewer.BeginEditNode(count));
        editor.SetCurrentValue(TextBox.TextProperty, "invalid");
        Assert.False(presenter.CommitEdit());
        Assert.True(presenter.HasError);
        Assert.Equal(7L, count.Value);
        editor.SetCurrentValue(TextBox.TextProperty, "42");
        Assert.True(presenter.CommitEdit());
        Layout(viewer);

        Assert.Same(root, viewer.RootNode);
        Assert.Same(presenter, Presenter(viewer, count));
        Assert.Equal(42L, count.Value);
        using var json = JsonDocument.Parse(source.Text);
        Assert.Equal(42, json.RootElement.GetProperty("count").GetInt32());
        Assert.Equal("JSON source", json.RootElement.GetProperty("label").GetString());
        Assert.NotNull(BindingOperations.GetBindingExpression(viewer, JsonTreeViewer.JsonTextProperty));
        Assert.True(presenter.BeginEdit());
        editor.SetCurrentValue(TextBox.TextProperty, "99");
        presenter.CancelEdit();
        Assert.Equal(42L, count.Value);
        Assert.Equal("42", presenter.ValueText);
    }

    private static JsonTreeNodePresenter Presenter(JsonTreeViewer viewer, JsonTreeNode node)
    {
        var rows = Descendants<JsonTreeNodePresenter>(viewer).ToArray();
        var matches = rows.Where(row => ReferenceEquals(row.Node, node)).ToArray();
        Assert.True(matches.Length == 1,
            $"Expected a presenter for {node.Key}; NodeTemplate={viewer.NodeTemplate != null}; " +
            $"containers=[{string.Join("; ", Descendants<TreeViewItem>(viewer).Select(item =>
                $"header={item.Header?.GetType().Name}, expanded={item.IsExpanded}, template={item.HeaderTemplate != null}, root={item.TemplateRootInternal != null}"))}]; " +
            $"presenters=[{string.Join("; ", rows.Select(row => $"node={row.Node?.Key}, context={row.DataContext?.GetType().Name}"))}]");
        return matches[0];
    }

    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(600, 700));
        element.Arrange(new Rect(0, 0, 600, 700));
        element.UpdateLayout();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index)!;
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
