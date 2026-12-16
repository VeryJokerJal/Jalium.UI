using System.ComponentModel;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Automation.Provider;
using Jalium.UI.Controls;
using Jalium.UI.Controls.DevTools;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Data;
using Jalium.UI.Input;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class DevToolsSegmentedSelectorTests
{
    public DevToolsSegmentedSelectorTests() => ScrollBarTemplateTestHelper.Register();

    [Theory]
    [InlineData("A", "B")]
    [InlineData("X", "X")]
    public void AutomationSelectionInvokesTheSelectedOccurrenceAndUpdatesItsBinding(string firstGlyph, string secondGlyph)
    {
        int firstActions = 0, secondActions = 0, changes = 0;
        var selector = new DevToolsSegmentedSelector()
            .AddSegment(firstGlyph, "First option", () => firstActions++)
            .AddSegment(secondGlyph, "Second option", () => secondActions++);
        selector.SetSelectedSilent(0);
        var model = BindSelection(selector);
        Layout(selector);
        selector.SelectionChanged += (_, _) => changes++;
        var first = Assert.IsType<DevToolsSegmentItem>(selector.Items[0]);
        var second = Assert.IsType<DevToolsSegmentItem>(selector.Items[1]);
        var provider = Assert.IsAssignableFrom<ISelectionItemProvider>(
            second.GetAutomationPeer()!.GetPattern(PatternInterface.SelectionItem));

        provider.Select();

        Assert.Equal(1, selector.SelectedIndex);
        Assert.Equal(secondGlyph, selector.SelectedItem);
        Assert.Equal(1, model.SelectedIndex);
        Assert.Same(second, selector.ItemContainerGenerator.ContainerFromIndex(1));
        Assert.True(second.IsSelected);
        Assert.False(first.IsSelected);
        Assert.Equal(0, firstActions);
        Assert.Equal(1, secondActions);
        Assert.Equal(1, changes);

        selector.SetSelectedSilent(0);
        Assert.Equal(0, model.SelectedIndex);
        Assert.Equal(0, firstActions);
        Assert.Equal(1, secondActions);
        Assert.Equal(2, changes);
        Assert.NotNull(BindingOperations.GetBindingExpression(selector, Selector.SelectedIndexProperty));
    }

    [Theory]
    [InlineData(FlowDirection.LeftToRight, Key.Right)]
    [InlineData(FlowDirection.RightToLeft, Key.Left)]
    public void KeyboardSelectionInvokesTheSegmentAndPreservesItsBoundIndex(FlowDirection direction, Key forward)
    {
        int firstActions = 0, secondActions = 0;
        var selector = new DevToolsSegmentedSelector { FlowDirection = direction };
        selector.AddSegment("X", "First option", () => firstActions++);
        selector.AddSegment("X", "Second option", () => secondActions++);
        selector.SetSelectedSilent(0);
        var model = BindSelection(selector);
        Layout(selector);
        var key = new KeyEventArgs(UIElement.PreviewKeyDownEvent, forward, ModifierKeys.None, true, false, 0);

        selector.RaiseEvent(key);

        Assert.True(key.Handled);
        Assert.Equal(1, selector.SelectedIndex);
        Assert.Equal(1, model.SelectedIndex);
        Assert.Equal(0, firstActions);
        Assert.Equal(1, secondActions);
        Assert.True(Assert.IsType<DevToolsSegmentItem>(selector.Items[1]).IsSelected);

        selector.SetSelectedSilent(0);
        Assert.Equal(0, model.SelectedIndex);
        Assert.Equal(0, firstActions);
        Assert.Equal(1, secondActions);
        Assert.NotNull(BindingOperations.GetBindingExpression(selector, Selector.SelectedIndexProperty));
    }

    [Fact]
    public void SilentSynchronizationSuppressesOnlyTheCallbackAndRetainsSourceNotifications()
    {
        int firstActions = 0, secondActions = 0, changes = 0;
        var selector = new DevToolsSegmentedSelector()
            .AddSegment("A", "First option", () => firstActions++)
            .AddSegment("B", "Second option", () => secondActions++);
        selector.SetSelectedSilent(0);
        var model = BindSelection(selector);
        Layout(selector);
        selector.SelectionChanged += (_, _) => changes++;

        selector.SetSelectedSilent(1);
        Assert.Equal(1, selector.SelectedIndex);
        Assert.Equal(1, model.SelectedIndex);
        Assert.Equal(0, firstActions);
        Assert.Equal(0, secondActions);
        Assert.Equal(1, changes);

        model.SelectedIndex = 0;
        Assert.Equal(0, selector.SelectedIndex);
        Assert.Equal(1, firstActions);
        Assert.Equal(0, secondActions);
        Assert.Equal(2, changes);
    }

    private static SelectionModel BindSelection(DevToolsSegmentedSelector selector)
    {
        var model = new SelectionModel();
        selector.SetBinding(Selector.SelectedIndexProperty, new Binding(nameof(SelectionModel.SelectedIndex))
        {
            Source = model,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        return model;
    }

    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(240, 60));
        element.Arrange(new Rect(0, 0, 240, 60));
        element.UpdateLayout();
    }

    private sealed class SelectionModel : INotifyPropertyChanged
    {
        private int _selectedIndex;
        public int SelectedIndex
        {
            get => _selectedIndex;
            set
            {
                if (_selectedIndex == value) return;
                _selectedIndex = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedIndex)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
