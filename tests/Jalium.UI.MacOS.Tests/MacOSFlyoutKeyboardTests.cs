using System.Reflection;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;

namespace Jalium.UI.Tests;

[Collection("macOS Window globals")]
public sealed class MacOSFlyoutKeyboardTests
{
    public MacOSFlyoutKeyboardTests()
    {
        // Keyboard traversal requires the presenter's template-owned items host.
        // Declare this dependency instead of inheriting another test's theme state.
        LegacyMenuTemplateTestHelper.Register();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MenuWithoutEnabledItems_StillEscapesAndReturnsFocus(bool disabledItem)
    {
        var target = new Button { Content = "菜单入口" };
        var window = new DisplayedTestWindow { Width = 320, Height = 200, Content = target };
        var menu = new MenuFlyout();
        if (disabledItem) menu.Items.Add(new MenuFlyoutItem { Text = "不可用", IsEnabled = false });
        try
        {
            window.Measure(new Size(320, 200)); window.Arrange(new Rect(0, 0, 320, 200));
            Assert.True(target.Focus());
            menu.ShowAt(target); Dispatcher.GetForCurrentThread().ProcessQueue();
            var focused = Assert.IsAssignableFrom<UIElement>(Keyboard.FocusedElement);
            Assert.NotSame(target, focused);
            focused.RaiseEvent(new KeyEventArgs(UIElement.KeyDownEvent, Key.Escape, ModifierKeys.None, true, false, 0));
            Dispatcher.GetForCurrentThread().ProcessQueue();
            Assert.False(menu.IsOpen);
            Assert.Same(target, Keyboard.FocusedElement);
        }
        finally { menu.Hide(); window.Close(); }
    }

    [Fact]
    public void ContextMenu_TakesInitialFocusSkipsDisabledItemsAndEscapesToItsOwner()
    {
        var target = new Button { Content = "文件树位置" };
        var window = new DisplayedTestWindow { Width = 320, Height = 200, Content = target };
        var menu = new MenuFlyout();
        var first = new MenuFlyoutItem { Text = "不可用", IsEnabled = false };
        var second = new MenuFlyoutItem { Text = "属性" };
        var third = new MenuFlyoutItem { Text = "新建" };
        menu.Items.Add(first); menu.Items.Add(second); menu.Items.Add(third);
        try
        {
            window.Measure(new Size(320, 200)); window.Arrange(new Rect(0, 0, 320, 200));
            Assert.True(target.Focus());
            menu.ShowAt(target);
            Dispatcher.GetForCurrentThread().ProcessQueue();
            Assert.True(menu.IsOpen);
            Assert.Same(second, Keyboard.FocusedElement);
            Assert.Same(second.VisualParent, third.VisualParent);
            Assert.IsAssignableFrom<Panel>(second.VisualParent);
            second.RaiseEvent(new KeyEventArgs(UIElement.KeyDownEvent, Key.Down, ModifierKeys.None, true, false, 0));
            Assert.Same(third, Keyboard.FocusedElement);
            third.RaiseEvent(new KeyEventArgs(UIElement.KeyDownEvent, Key.Escape, ModifierKeys.None, true, false, 0));
            Dispatcher.GetForCurrentThread().ProcessQueue();
            Assert.False(menu.IsOpen);
            Assert.Same(target, Keyboard.FocusedElement);

            menu.ShowAt(target); menu.Hide();
            Dispatcher.GetForCurrentThread().ProcessQueue();
            Assert.Same(target, Keyboard.FocusedElement); // A closed menu must not steal focus later.
        }
        finally { menu.Hide(); window.Close(); }
    }

    [Fact]
    public void MenuInsideAToolAlignsToItsOwnerAndInvokesWithoutClosingTheTool()
    {
        var owner = new Button { Content = "更多操作", Width = 80, Height = 24 };
        var panel = new Canvas { Width = 280, Height = 178 };
        panel.Children.Add(owner);
        Canvas.SetLeft(owner, 195);
        Canvas.SetTop(owner, 10);
        var content = new Canvas();
        var window = new DisplayedTestWindow { Width = 440, Height = 360, Content = content };
        var tool = new Popup
        {
            Child = panel, PlacementTarget = content, Placement = PlacementMode.Relative,
            HorizontalOffset = 62, VerticalOffset = 48, StaysOpen = true, ShouldConstrainToRootBounds = true,
        };
        var leaf = new ToggleMenuFlyoutItem { Text = "只显示变更", IsChecked = false };
        var branch = new MenuFlyoutSubItem { Text = "显示与筛选" };
        branch.Items.Add(leaf);
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        menu.Items.Add(branch);
        var renderLayout = typeof(Window).GetMethod("UpdateLayoutForRender", BindingFlags.Instance | BindingFlags.NonPublic)!;
        try
        {
            Pump();
            tool.IsOpen = true;
            Pump();
            Assert.Equal(80, owner.ActualWidth);
            Assert.True(owner.Focus());
            menu.ShowAt(owner, new FlyoutShowOptions { PlacementBoundary = panel });
            Pump();
            var root = FindPopupRoot(branch);
            Assert.Equal(owner.TranslatePoint(new Point(owner.ActualWidth, 0), window).X,
                Canvas.GetLeft(root) + root.Width, 1);
            Assert.Equal(owner.TranslatePoint(new Point(0, owner.ActualHeight), window).Y,
                Canvas.GetTop(root), 1);
            Assert.Same(branch, Keyboard.FocusedElement);

            Press(branch, Key.Right);
            Pump();
            Assert.Same(leaf, Keyboard.FocusedElement);
            var childRoot = FindPopupRoot(leaf);
            var panelLocation = panel.TranslatePoint(new Point(), window);
            Assert.InRange(Canvas.GetLeft(childRoot), panelLocation.X, panelLocation.X + panel.ActualWidth - childRoot.Width + .1);
            Assert.InRange(Canvas.GetTop(childRoot), panelLocation.Y, panelLocation.Y + panel.ActualHeight - childRoot.Height + .1);

            Press(leaf, Key.Escape);
            Pump();
            Assert.False(branch.IsSubMenuOpen);
            Assert.True(menu.IsOpen);
            Assert.Same(branch, Keyboard.FocusedElement);

            Press(branch, Key.Right);
            Pump();
            Press(leaf, Key.Enter);
            Pump();
            Assert.True(leaf.IsChecked);
            Assert.False(branch.IsSubMenuOpen);
            Assert.False(menu.IsOpen);
            Assert.True(tool.IsOpen);
            Assert.Same(owner, Keyboard.FocusedElement);
        }
        finally
        {
            menu.Hide();
            tool.IsOpen = false;
            window.Close();
        }

        static PopupRoot FindPopupRoot(UIElement element)
        {
            for (var parent = element.VisualParent; parent != null; parent = parent.VisualParent)
                if (parent is PopupRoot root) return root;
            throw new InvalidOperationException("The menu is missing its popup host.");
        }

        void Pump()
        {
            for (var pass = 0; pass < 3; pass++)
            {
                renderLayout.Invoke(window, null);
                Dispatcher.GetForCurrentThread().ProcessQueue();
            }
        }

        static void Press(UIElement element, Key key) => element.RaiseEvent(new KeyEventArgs(
            UIElement.KeyDownEvent, key, ModifierKeys.None, true, false, 0));
    }
}
