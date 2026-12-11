using System.ComponentModel;
using Jalium.UI.Controls;
using Jalium.UI.Data;
using Xunit;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class GridViewBindingLifecycleTests : IDisposable
{
    public GridViewBindingLifecycleTests() => ScrollBarTemplateTestHelper.Register();

    public void Dispose() => ScrollBarTemplateTestHelper.Reset();

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void DefaultTemplateBuildsColumnsAfterPreparationAndKeepsEachRowBound(int kind)
    {
        var first = new Row { Name = "Ada" };
        var second = new Row { Name = "Grace" };
        var binding = CreateBinding(kind);
        var column = new GridViewColumn { Header = "Name", Width = 220, DisplayMemberBinding = binding };
        var view = new GridView();
        view.Columns.Add(column);
        var list = new ListView { View = view, ItemsSource = new[] { first, second }, Width = 500, Height = 200 };

        Layout(list);

        var firstCell = Cell(list, 0);
        var secondCell = Cell(list, 1);
        Assert.Equal("Ada", firstCell.Text);
        Assert.Equal("Grace", secondCell.Text);
        Assert.Same(first, firstCell.DataContext);
        Assert.Same(second, secondCell.DataContext);
        Assert.Same(binding, BindingOperations.GetBindingBase(firstCell, TextBlock.TextProperty));
        Assert.Same(binding, BindingOperations.GetBindingBase(secondCell, TextBlock.TextProperty));

        first.Name = "Augusta";
        Layout(list);
        Assert.Equal("Augusta", firstCell.Text);
        Assert.Equal("Grace", secondCell.Text);

        // Header changes rebuild cells through the existing column path. The
        // replacement cells must retain the same declaration and row ownership.
        column.Header = "Updated header";
        Layout(list);
        firstCell = Cell(list, 0);
        secondCell = Cell(list, 1);
        second.Name = "Hopper";
        Layout(list);
        Assert.Equal("Augusta", firstCell.Text);
        Assert.Equal("Hopper", secondCell.Text);
        Assert.Same(binding, BindingOperations.GetBindingBase(secondCell, TextBlock.TextProperty));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void RowPresenterBindsUpdatesAndRebindsWhenContentChanges(int kind)
    {
        var first = new Row { Name = "First row" };
        var binding = CreateBinding(kind);
        var presenter = new GridViewRowPresenter
        {
            Columns = new GridViewColumnCollection
            {
                new() { Header = "Name", Width = 220, DisplayMemberBinding = binding }
            },
            Content = first
        };
        Layout(presenter);
        var firstCell = Assert.IsType<TextBlock>(presenter.GetVisualChild(0));
        Assert.Equal("First row", firstCell.Text);
        Assert.Same(binding, BindingOperations.GetBindingBase(firstCell, TextBlock.TextProperty));
        first.Name = "Updated first row";
        Assert.Equal("Updated first row", firstCell.Text);

        var second = new Row { Name = "Second row" };
        presenter.Content = second;
        Layout(presenter);
        var current = Assert.IsType<TextBlock>(presenter.GetVisualChild(0));
        Assert.NotSame(firstCell, current);
        Assert.Same(second, current.DataContext);
        Assert.Equal("Second row", current.Text);
        first.Name = "Retired row";
        Assert.Equal("Second row", current.Text);
        second.Name = "Updated second row";
        Assert.Equal("Updated second row", current.Text);
        Assert.True(current.RenderSize.Width > 0 && current.RenderSize.Height > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PriorityBindingPreservesAValidNullAndReselectsWhenThePreferredValueIsUnset(bool standalonePresenter)
    {
        var row = new Row { Name = "Fallback row" };
        var binding = new PriorityBinding
        {
            Bindings = { new Binding(nameof(Row.Preferred)), new Binding(nameof(Row.Name)) }
        };
        var column = new GridViewColumn { Header = "Name", Width = 220, DisplayMemberBinding = binding };
        FrameworkElement host;
        TextBlock cell;
        if (standalonePresenter)
        {
            var presenter = new GridViewRowPresenter
            {
                Columns = new GridViewColumnCollection { column }, Content = row
            };
            host = presenter;
            Layout(host);
            cell = Assert.IsType<TextBlock>(presenter.GetVisualChild(0));
        }
        else
        {
            var view = new GridView();
            view.Columns.Add(column);
            var list = new ListView { View = view, ItemsSource = new[] { row }, Width = 500, Height = 200 };
            host = list;
            Layout(host);
            cell = Cell(list, 0);
        }

        var expression = Assert.IsType<PriorityBindingExpression>(BindingOperations.GetBindingExpressionBase(cell, TextBlock.TextProperty));
        Assert.Equal("Fallback row", cell.Text);
        Assert.Same(expression.BindingExpressions[1], expression.ActiveBindingExpression);
        row.Preferred = "Preferred row";
        Assert.Equal("Preferred row", cell.Text);
        Assert.Same(expression.BindingExpressions[0], expression.ActiveBindingExpression);
        row.Preferred = null;
        Assert.Equal(string.Empty, cell.Text);
        Assert.Same(expression.BindingExpressions[0], expression.ActiveBindingExpression);
        row.Name = "Updated fallback row";
        Assert.Equal(string.Empty, cell.Text);
        row.Preferred = DependencyProperty.UnsetValue;
        Layout(host);
        Assert.Equal("Updated fallback row", cell.Text);
        Assert.Same(expression.BindingExpressions[1], expression.ActiveBindingExpression);
        Assert.True(cell.RenderSize.Width > 0 && cell.RenderSize.Height > 0);
    }

    private static BindingBase CreateBinding(int kind) => kind switch
    {
        0 => new Binding(nameof(Row.Name)),
        1 => new MultiBinding { StringFormat = "{0}", Bindings = { new Binding(nameof(Row.Name)) } },
        // Missing paths use the binding's FallbackValue; an explicit UnsetValue
        // keeps that branch unavailable without changing valid-null semantics.
        2 => new PriorityBinding
        {
            Bindings =
            {
                new Binding("MissingValue") { FallbackValue = DependencyProperty.UnsetValue },
                new Binding(nameof(Row.Name))
            }
        },
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static TextBlock Cell(ListView list, int index)
    {
        var container = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromIndex(index));
        Assert.NotNull(container.TemplateRootInternal);
        var panel = Assert.IsType<StackPanel>(container.FindName("PART_CellsPanel"));
        var cell = Assert.IsType<TextBlock>(Assert.Single(panel.Children));
        Assert.True(cell.RenderSize.Width > 0 && cell.RenderSize.Height > 0);
        return cell;
    }

    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(500, 240));
        element.Arrange(new Rect(0, 0, 500, 240));
    }

    private sealed class Row : INotifyPropertyChanged
    {
        private string _name = string.Empty;
        private object? _preferred = DependencyProperty.UnsetValue;
        public string Name
        {
            get => _name;
            set { _name = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name))); }
        }
        public object? Preferred
        {
            get => _preferred;
            set { _preferred = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Preferred))); }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
