using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Controls.Automation.MacOS;
using Jalium.UI.Threading;

namespace Jalium.UI.Tests;

[Collection("macOS Window globals")]
public sealed unsafe class MacOSComboBoxAccessibilityTests
{
    [Theory]
    [InlineData(6, false)]
    [InlineData(650, false)]
    [InlineData(650, true)]
    public void OpenComboRetainsWindowAndSelectorInformation(int count, bool ownContainers)
    {
        var template = new ControlTemplate(typeof(ComboBox));
        template.SetVisualTree(static () =>
        {
            var popup = new Popup
            {
                Name = "PART_Popup", StaysOpen = false,
                Child = new Border
                {
                    Child = new ScrollViewer { MaxHeight = 200, Content = new ItemsPresenter() },
                },
            };
            return new Grid { Children = { new Border { Height = 32 }, popup } };
        });
        var combo = new ComboBox { Width = 220, Height = 32, Template = template };
        for (int i = 0; i < count; i++)
            combo.Items.Add(ownContainers ? new ComboBoxItem { Content = $"Process {i}" } : $"Process {i}");
        var window = new DisplayedTestWindow
        {
            TitleBarStyle = WindowTitleBarStyle.Native,
            Width = 400, Height = 300,
            Content = new StackPanel { Children = { combo } },
        };
        try
        {
            window.Measure(new Size(400, 300));
            window.Arrange(new Rect(0, 0, 400, 300));
            window.UpdateLayout();
            var tree = new MacOSAccessibilityTree(window);
            Assert.True(tree.TryGetId(combo.GetAutomationPeer()!, out var selector));
            AssertInfo(tree, 1, AutomationControlType.Window);
            var info = AssertInfo(tree, selector, AutomationControlType.ComboBox);
            Assert.True(info.Flags.HasFlag(MacOSAXFlags.Pressable));
            var press = new MacOSAXRequest { NodeId = selector, Operation = MacOSAXOperation.Action, Index = (int)MacOSAXAction.Press };
            Assert.True(tree.Handle(ref press));
            window.UpdateLayout();
            Assert.True(combo.IsDropDownOpen);
            AssertInfo(tree, 1, AutomationControlType.Window);
            Assert.True(AssertInfo(tree, selector, AutomationControlType.ComboBox).Flags.HasFlag(MacOSAXFlags.Expanded));
            Assert.True(tree.Handle(ref press));
            window.UpdateLayout();
            Assert.False(combo.IsDropDownOpen);
            AssertInfo(tree, 1, AutomationControlType.Window);
            Assert.False(AssertInfo(tree, selector, AutomationControlType.ComboBox).Flags.HasFlag(MacOSAXFlags.Expanded));

            combo.IsEnabled = false;
            Assert.False(tree.Handle(ref press));
            Assert.False(combo.IsDropDownOpen);
        }
        finally { window.Close(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DropDownKeepsTheSelectedItemInView(bool virtualizing)
    {
        var viewer = new ScrollViewer
        {
            MaxHeight = 180,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new ItemsPresenter(),
        };
        var template = new ControlTemplate(typeof(ComboBox));
        template.SetVisualTree(() => new Grid
        {
            Children =
            {
                new Popup
                {
                    Name = "PART_Popup", Width = 220,
                    ShouldConstrainToRootBounds = true,
                    PopupAnimation = PopupAnimation.None,
                    Child = new Border
                    {
                        MaxHeight = 180, Margin = new Thickness(0, 3, 0, 0),
                        BorderThickness = new Thickness(1), Child = viewer,
                    },
                },
            },
        });
        var combo = new ComboBox { Width = 220, Height = 32, Template = template };
        if (virtualizing)
        {
            var panel = new ItemsPanelTemplate();
            panel.SetVisualTree(() => new VirtualizingStackPanel());
            combo.ItemsPanel = panel;
            VirtualizingPanel.SetIsVirtualizing(combo, true);
        }
        for (int i = 0; i < 40; i++)
            combo.Items.Add(new ComboBoxItem { Content = $"Option {i}", Height = 24 });
        combo.SelectedIndex = 29;
        var window = new DisplayedTestWindow
        {
            Width = 400, Height = 300,
            Content = new StackPanel { Children = { combo } },
        };
        try
        {
            Layout();
            combo.IsDropDownOpen = true;
            Layout();
            AssertSelectedItemInView();

            viewer.ScrollToTop();
            Layout();
            Assert.Equal(0, viewer.VerticalOffset, 4);
            Assert.Equal(29, combo.SelectedIndex);

            combo.SelectedIndex++;
            Layout();
            AssertSelectedItemInView();

            viewer.MaxHeight = 84;
            Layout();
            Assert.InRange(viewer.ViewportHeight, 1, 84.5);
            AssertSelectedItemInView();
        }
        finally { window.Close(); }

        void Layout()
        {
            for (int i = 0; i < 4; i++)
            {
                window.Measure(new Size(400, 300));
                window.Arrange(new Rect(0, 0, 400, 300));
                window.UpdateLayout();
                Dispatcher.CurrentDispatcher.ProcessQueue();
            }
        }

        void AssertSelectedItemInView()
        {
            var row = Assert.IsType<ComboBoxItem>(combo.ItemContainerGenerator.ContainerFromIndex(combo.SelectedIndex));
            Assert.True(row.IsSelected);
            var top = row.TranslatePoint(default, viewer).Y;
            Assert.InRange(top, -.5, viewer.ViewportHeight - row.ActualHeight + .5);
        }
    }

    private static MacOSAXRequest AssertInfo(MacOSAccessibilityTree tree, ulong id, AutomationControlType role)
    {
        var request = new MacOSAXRequest { NodeId = id, Operation = MacOSAXOperation.Info };
        Assert.True(tree.Handle(ref request));
        Assert.Equal((int)role, request.Role);
        Assert.True(request.Width > 0);
        Assert.True(request.Height > 0);
        return request;
    }
}
