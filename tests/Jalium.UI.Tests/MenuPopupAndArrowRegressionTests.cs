using System.Reflection;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

public class MenuPopupAndArrowRegressionTests
{
    public MenuPopupAndArrowRegressionTests() => LegacyMenuTemplateTestHelper.Register();

    [Fact]
    public void MenuItem_NavigationDuringOpen_ShouldCloseThePopupOnce()
    {
        var root = LegacyMenuTemplateTestHelper.Apply(new MenuItem { Header = "File" });
        root.Items.Add(new MenuItem { Header = "Open" });
        root.SetLoadedState(true);
        var closed = 0;
        root.SubmenuOpened += (_, _) => root.SetLoadedState(false);
        root.SubmenuClosed += (_, _) => closed++;
        root.IsSubmenuOpen = true;
        Assert.Equal(1, closed);
        Assert.False(root.IsSubmenuOpen);
        Assert.False(Assert.IsType<Popup>(root.GetTemplateChild("PART_Popup")).IsOpen);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MenuItem_OwnerLeavesPage_ShouldCloseSubmenu(bool unload)
    {
        var root = LegacyMenuTemplateTestHelper.Apply(new MenuItem { Header = "File" });
        root.Items.Add(new MenuItem { Header = "Open" });
        var page = new StackPanel { Children = { root } };
        page.SetLoadedState(true);
        root.IsSubmenuOpen = true;
        Assert.True(root.IsSubmenuOpen);
        if (unload)
            page.SetLoadedState(false);
        else
            page.Visibility = Visibility.Collapsed;
        Assert.False(root.IsSubmenuOpen);
        Assert.False(Assert.IsType<Popup>(root.GetTemplateChild("PART_Popup")).IsOpen);
    }

    [Fact]
    public void MenuItem_HiddenPopup_ShouldBuildScrollPartsOnlyOnFirstOpen()
    {
        var root = LegacyMenuTemplateTestHelper.Apply(new MenuItem { Header = "File" });
        var first = new MenuItem { Header = "Open" };
        root.Items.Add(first);
        root.Measure(new Size(220, 120));
        root.Arrange(new Rect(0, 0, 220, 40));
        var host = Assert.IsType<MenuPopupScrollHost>(root.GetTemplateChild("PART_ScrollHost"));
        Assert.NotNull(host.Template);
        Assert.Null(host.TemplateRootInternal);

        root.IsSubmenuOpen = true;
        var parts = host.TemplateRootInternal;
        Assert.NotNull(parts);
        var panel = Assert.IsAssignableFrom<Panel>(host.GetTemplateChild("PART_ItemsPanel"));
        Assert.Same(first, Assert.Single(panel.Children));
        root.IsSubmenuOpen = false;

        var replacement = new MenuItem { Header = "Save" };
        root.Items.Clear();
        root.Items.Add(replacement);
        root.IsSubmenuOpen = true;
        Assert.Same(parts, host.TemplateRootInternal);
        Assert.Same(replacement, Assert.Single(panel.Children));
        root.IsSubmenuOpen = false;
    }

    [Fact]
    public void MenuPopupScrollHost_LocalTemplate_ShouldStillApplyImmediately()
    {
        var styled = new MenuPopupScrollHost { Style = (Style)MenuFlyoutTemplateTestHelper.Themes.Value[typeof(MenuPopupScrollHost)]! };
        Assert.NotNull(styled.Template);
        Assert.Null(styled.TemplateRootInternal);
        var host = new MenuPopupScrollHost { Template = styled.Template };
        Assert.NotNull(host.TemplateRootInternal);
    }

    [Fact]
    public void MenuPopupScrollHost_RepeatedMeasure_PreservesFiniteScrollViewport()
    {
        var host = CreateOverflowingMenuPopupHost(out var hostType);
        var viewer = GetPrivateField<ScrollViewer>(hostType, host, "_scrollViewer");
        var panel = GetPrivateField<StackPanel>(hostType, host, "_itemsPanel");

        for (var pass = 0; pass < 3; pass++)
        {
            host.InvalidateMeasure();
            host.Measure(new Size(220, 120));
            host.Arrange(new Rect(0, 0, 220, 120));

            Assert.True(double.IsFinite(panel.ViewportHeight));
            Assert.Equal(viewer.ViewportHeight, panel.ViewportHeight);
            Assert.True(panel.ExtentHeight > panel.ViewportHeight);
            viewer.ScrollToVerticalOffset(32 * (pass + 1));
            Assert.True(viewer.VerticalOffset > 0);
            Assert.Equal(viewer.VerticalOffset, panel.VerticalOffset);
        }
    }

    [Fact]
    public void MenuPopupScrollHost_NativeWheelRoute_AppliesEachDeltaOnce()
    {
        var host = CreateOverflowingMenuPopupHost(out var hostType);
        var viewer = GetPrivateField<ScrollViewer>(hostType, host, "_scrollViewer");
        var panel = GetPrivateField<StackPanel>(hostType, host, "_itemsPanel");
        var step = ScrollViewer.LineScrollAmount * 2;

        // Follow PopupWindow: preview first; bubble only when the preview is unhandled.
        var preview = CreateMouseWheel(new Point(20, 30), delta: -120, timestamp: 1);
        preview.RoutedEvent = UIElement.PreviewMouseWheelEvent;
        panel.Children[0].RaiseEvent(preview);
        if (!preview.Handled)
            panel.Children[0].RaiseEvent(CreateMouseWheel(new Point(20, 30), delta: -120, timestamp: 1));

        Assert.True(preview.Handled);
        Assert.Equal(step, viewer.VerticalOffset);
    }

    [Fact]
    public void MenuPopupScrollHost_ArrowClicksAfterRemeasure_ScrollAndUpdateBoundaryState()
    {
        var host = CreateOverflowingMenuPopupHost(out var hostType);
        var viewer = GetPrivateField<ScrollViewer>(hostType, host, "_scrollViewer");
        var up = GetPrivateField<RepeatButton>(hostType, host, "_scrollUpButton");
        var down = GetPrivateField<RepeatButton>(hostType, host, "_scrollDownButton");
        host.InvalidateMeasure();
        host.Measure(new Size(220, 120));
        host.Arrange(new Rect(0, 0, 220, 120));

        Assert.False(up.IsEnabled);
        Assert.True(down.IsEnabled);
        down.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.True(viewer.VerticalOffset > 0);
        Assert.True(up.IsEnabled);
        viewer.ScrollToVerticalOffset(viewer.ScrollableHeight);
        Assert.False(down.IsEnabled);
        var bottom = viewer.VerticalOffset;
        up.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.True(viewer.VerticalOffset < bottom);
        Assert.True(down.IsEnabled);
    }

    [Fact]
    public void MenuPopupScrollHost_GrowingViewportToFitContent_RemovesScrollArrows()
    {
        var host = CreateOverflowingMenuPopupHost(out var hostType);
        var viewer = GetPrivateField<ScrollViewer>(hostType, host, "_scrollViewer");
        var up = GetPrivateField<RepeatButton>(hostType, host, "_scrollUpButton");
        var down = GetPrivateField<RepeatButton>(hostType, host, "_scrollDownButton");
        viewer.ScrollToVerticalOffset(32);

        host.Measure(new Size(220, 1000));
        host.Arrange(new Rect(0, 0, 220, 1000));

        Assert.Equal(0, viewer.VerticalOffset);
        Assert.Equal(Visibility.Collapsed, up.Visibility);
        Assert.Equal(Visibility.Collapsed, down.Visibility);
    }

    [Fact]
    public void MenuPopupScrollHost_MouseWheelHandledByRepeatButton_ShouldStillScroll()
    {
        var host = CreateOverflowingMenuPopupHost(out var hostType);
        var scrollViewer = GetPrivateField<ScrollViewer>(hostType, host, "_scrollViewer");
        var downButton = GetPrivateField<RepeatButton>(hostType, host, "_scrollDownButton");

        downButton.AddHandler(
            UIElement.MouseWheelEvent,
            new MouseWheelEventHandler((_, args) => args.Handled = true));

        var before = scrollViewer.VerticalOffset;
        downButton.RaiseEvent(CreateMouseWheel(new Point(6, 6), delta: -120, timestamp: 1));

        Assert.True(scrollViewer.VerticalOffset > before);
    }

    [Fact]
    public void MenuFlyoutSubItem_ZeroSize_ShouldNotDrawArrowAtOrigin()
    {
        var item = new MenuFlyoutSubItem();
        MenuFlyoutTemplateTestHelper.Apply(item);
        item.Measure(new Size(0, 0));
        item.Arrange(new Rect(0, 0, 0, 0));

        var dc = new RecordingDrawingContext();
        item.Render(dc);

        Assert.Equal(0, dc.DrawGeometryCalls);
    }

    [Fact]
    public void MenuItem_ZeroSizeWithSubmenu_ShouldNotDrawArrowAtOrigin()
    {
        var item = new MenuItem { Header = "Root" };
        item.Items.Add(new MenuItem { Header = "Child" });
        item.Measure(new Size(0, 0));
        item.Arrange(new Rect(0, 0, 0, 0));

        var dc = new RecordingDrawingContext();
        item.Render(dc);

        Assert.Equal(0, dc.DrawGeometryCalls);
    }

    [Fact]
    public void MenuFlyoutPresenterPopup_ShouldPreferExternalWindow()
    {
        var flyout = new MenuFlyout();
        flyout.Items.Add(new MenuFlyoutItem { Text = "Open" });

        var anchor = new Border();
        flyout.ShowAt(anchor);

        var popup = GetPrivateField<Popup>(typeof(FlyoutBase), flyout, "_popup");
        // MenuFlyout 按 Win32/WPF/WinUI 上下文菜单语义总是独立顶层窗口：不受父窗口根边界
        // 约束（ShouldConstrainToRootBounds == false），并优先升级为独立外部窗口
        // （PreferExternalWindow == true）。见 FlyoutBase.EnsurePopup。
        Assert.False(popup.ShouldConstrainToRootBounds);
        Assert.True(popup.PreferExternalWindow);
    }

    [Fact]
    public void MenuItemSubmenuPopup_ShouldNotForceRootConstraint()
    {
        var root = new MenuItem { Header = "Root" };
        root.Items.Add(new MenuItem { Header = "Child" });

        root.IsSubmenuOpen = true;

        var popup = GetPrivateField<Popup>(typeof(MenuItem), root, "_submenuPopup");
        Assert.False(popup.ShouldConstrainToRootBounds);
    }

    [Fact]
    public void MenuFlyoutSubItemPopup_ShouldNotForceRootConstraint()
    {
        var subItem = new MenuFlyoutSubItem();
        MenuFlyoutTemplateTestHelper.Apply(subItem);
        subItem.Items.Add(new MenuFlyoutItem { Text = "Child" });

        subItem.ShowSubMenu();

        var popup = GetPrivateField<Popup>(typeof(MenuFlyoutSubItem), subItem, "_subPopup");
        Assert.False(popup.ShouldConstrainToRootBounds);
    }

    [Fact]
    public void ContextMenuPopup_ShouldNotForceRootConstraint()
    {
        var contextMenu = LegacyMenuTemplateTestHelper.Apply(new ContextMenu());
        contextMenu.Items.Add(new MenuItem { Header = "Item" });

        contextMenu.Open(new Point(12, 18));

        var popup = GetPrivateField<Popup>(typeof(ContextMenu), contextMenu, "_popup");
        Assert.False(popup.ShouldConstrainToRootBounds);
    }

    [Fact]
    public void SwitchingTopLevelMenuBranch_ShouldCloseNestedSubmenusFromPreviousBranch()
    {
        var host = new StackPanel { Width = 480, Height = 200 };
        var menu = new Menu();
        host.Children.Add(menu);

        var recent = new MenuItem { Header = "Recent" };
        recent.Items.Add(new MenuItem { Header = "Project A" });

        var file = new MenuItem { Header = "File" };
        file.Items.Add(recent);

        var edit = new MenuItem { Header = "Edit" };
        edit.Items.Add(new MenuItem { Header = "Undo" });

        menu.Items.Add(file);
        menu.Items.Add(edit);

        host.Measure(new Size(480, 200));
        host.Arrange(new Rect(0, 0, 480, 200));

        file.IsSubmenuOpen = true;
        recent.IsSubmenuOpen = true;

        var recentPopup = GetPrivateField<Popup>(typeof(MenuItem), recent, "_submenuPopup");
        Assert.True(recentPopup.IsOpen);

        edit.RaiseEvent(new MouseEventArgs(UIElement.MouseEnterEvent) { Source = edit });

        var editPopup = GetPrivateField<Popup>(typeof(MenuItem), edit, "_submenuPopup");
        Assert.False(file.IsSubmenuOpen);
        Assert.False(recent.IsSubmenuOpen);
        Assert.False(recentPopup.IsOpen);
        Assert.True(edit.IsSubmenuOpen);
        Assert.True(editPopup.IsOpen);
    }

    [Fact]
    public void HoveringPlainFlyoutItem_ShouldCloseOpenSiblingSubmenus()
    {
        var host = new StackPanel { Width = 320, Height = 200 };

        var addBreakpoint = new MenuFlyoutSubItem { Text = "Add Breakpoint" };
        MenuFlyoutTemplateTestHelper.Apply(addBreakpoint);
        addBreakpoint.Items.Add(new MenuFlyoutItem { Text = "Function Breakpoint" });

        var goToDefinition = new MenuFlyoutItem { Text = "Go to Definition" };

        var breakpoints = new MenuFlyoutSubItem { Text = "Breakpoints" };
        MenuFlyoutTemplateTestHelper.Apply(breakpoints);
        breakpoints.Items.Add(addBreakpoint);
        breakpoints.Items.Add(goToDefinition);

        host.Children.Add(breakpoints);
        host.Measure(new Size(320, 200));
        host.Arrange(new Rect(0, 0, 320, 200));

        breakpoints.ShowSubMenu();
        addBreakpoint.ShowSubMenu();

        var breakpointsPopup = GetPrivateField<Popup>(typeof(MenuFlyoutSubItem), breakpoints, "_subPopup");
        var addBreakpointPopup = GetPrivateField<Popup>(typeof(MenuFlyoutSubItem), addBreakpoint, "_subPopup");
        Assert.True(breakpointsPopup.IsOpen);
        Assert.True(addBreakpointPopup.IsOpen);

        goToDefinition.RaiseEvent(new MouseEventArgs(UIElement.MouseEnterEvent) { Source = goToDefinition });

        Assert.True(breakpointsPopup.IsOpen);
        Assert.False(addBreakpointPopup.IsOpen);
    }

    [Fact]
    public void SwitchingFlyoutBranch_ShouldCloseNestedSubmenusFromPreviousBranch()
    {
        var host = new StackPanel { Width = 320, Height = 200 };

        var addBreakpoint = new MenuFlyoutSubItem { Text = "Add Breakpoint" };
        MenuFlyoutTemplateTestHelper.Apply(addBreakpoint);
        addBreakpoint.Items.Add(new MenuFlyoutItem { Text = "Function Breakpoint" });

        var breakpoints = new MenuFlyoutSubItem { Text = "Breakpoints" };
        MenuFlyoutTemplateTestHelper.Apply(breakpoints);
        breakpoints.Items.Add(addBreakpoint);

        var refactor = new MenuFlyoutSubItem { Text = "Refactor" };
        MenuFlyoutTemplateTestHelper.Apply(refactor);
        refactor.Items.Add(new MenuFlyoutItem { Text = "Rename" });

        host.Children.Add(breakpoints);
        host.Children.Add(refactor);
        host.Measure(new Size(320, 200));
        host.Arrange(new Rect(0, 0, 320, 200));

        breakpoints.ShowSubMenu();
        addBreakpoint.ShowSubMenu();

        var breakpointsPopup = GetPrivateField<Popup>(typeof(MenuFlyoutSubItem), breakpoints, "_subPopup");
        var addBreakpointPopup = GetPrivateField<Popup>(typeof(MenuFlyoutSubItem), addBreakpoint, "_subPopup");
        Assert.True(breakpointsPopup.IsOpen);
        Assert.True(addBreakpointPopup.IsOpen);

        refactor.ShowSubMenu();

        var refactorPopup = GetPrivateField<Popup>(typeof(MenuFlyoutSubItem), refactor, "_subPopup");
        Assert.False(breakpointsPopup.IsOpen);
        Assert.False(addBreakpointPopup.IsOpen);
        Assert.True(refactorPopup.IsOpen);
    }

    [Fact]
    public void NestedPopupTargetInsidePopupWindow_ShouldResolveBoundsInOwnerWindowSpace()
    {
        var ownerWindow = new Window();
        var target = new MenuFlyoutSubItem();
        MenuFlyoutTemplateTestHelper.Apply(target);
        target.SetVisualBounds(new Rect(20, 30, 80, 24));

        var panel = new StackPanel();
        panel.SetVisualBounds(new Rect(6, 8, 140, 60));
        panel.Children.Add(target);

        var popupBorder = new Border { Child = panel };
        popupBorder.SetVisualBounds(new Rect(4, 5, 160, 80));

        var hostPopup = new Popup();
        var popupRoot = new PopupRoot(hostPopup, popupBorder, isLightDismiss: true);
        popupRoot.SetVisualBounds(new Rect(0, 0, 160, 80));

        var popupWindow = new PopupWindow(ownerWindow, popupRoot);
        popupWindow.SetVisualBounds(new Rect(0, 0, 160, 80));
        SetPrivateField(popupWindow, "_screenX", 100);
        SetPrivateField(popupWindow, "_screenY", 50);
        SetPrivateField(popupWindow, "_width", 160);
        SetPrivateField(popupWindow, "_height", 80);

        var nestedPopup = new Popup { PlacementTarget = target };
        var method = typeof(Popup).GetMethod("GetElementWindowBounds", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var bounds = Assert.IsType<Rect>(method!.Invoke(nestedPopup, new object[] { target }));

        Assert.Equal(130, bounds.X);
        Assert.Equal(93, bounds.Y);
        Assert.Equal(80, bounds.Width);
        Assert.Equal(24, bounds.Height);
    }

    [Fact]
    public void NestedSubmenuPopup_ShouldResolveParentWindowThroughHostPopupWindow()
    {
        // A cascading submenu's PlacementTarget lives inside the parent menu's external PopupWindow.
        // Walking up VisualParent reaches that PopupWindow (not a Window), so GetParentWindow must
        // resolve it to the PopupWindow's OwnerWindow. Before the fix it fell through to
        // Application.Current.MainWindow, which equals the correct window only when the menu is opened
        // from the main window — opening it from a second window left the submenu offset by the delta
        // between the two windows' client origins.
        var ownerWindow = new Window();
        var target = new MenuFlyoutSubItem();
        MenuFlyoutTemplateTestHelper.Apply(target);
        target.SetVisualBounds(new Rect(20, 30, 80, 24));

        var panel = new StackPanel();
        panel.Children.Add(target);

        var popupBorder = new Border { Child = panel };

        var hostPopup = new Popup();
        var popupRoot = new PopupRoot(hostPopup, popupBorder, isLightDismiss: true);

        // Links popupRoot.VisualParent -> popupWindow, so the walk up from target reaches it.
        _ = new PopupWindow(ownerWindow, popupRoot);

        var nestedPopup = new Popup { PlacementTarget = target };
        var method = typeof(Popup).GetMethod("GetParentWindow", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var resolved = method!.Invoke(nestedPopup, Array.Empty<object>());

        Assert.Same(ownerWindow, resolved);
    }

    private static Control CreateOverflowingMenuPopupHost(out Type hostType)
    {
        var controlsAssembly = typeof(MenuFlyout).Assembly;
        hostType = controlsAssembly.GetType("Jalium.UI.Controls.MenuPopupScrollHost")
            ?? throw new InvalidOperationException("MenuPopupScrollHost type was not found.");

        var hostInstance = Activator.CreateInstance(hostType)
            ?? throw new InvalidOperationException("Failed to create MenuPopupScrollHost.");
        var host = Assert.IsAssignableFrom<Control>(hostInstance);

        Jalium.UI.Markup.ThemeLoader.Initialize(); using var stream = new MemoryStream();
        var themes = Jalium.UI.Controls.Themes.ThemeManager.XamlLoader!(stream, "Themes/Generic.jalxaml", typeof(Control).Assembly)!;
        var scoped = new ResourceDictionary(); foreach (var type in new[] { hostType, typeof(RepeatButton), typeof(MenuFlyoutItem) }) if (themes.TryGetValue(type, out var style)) scoped[type] = style;
        Jalium.UI.Controls.Themes.ThemeManager.RegisterControlThemes(scoped);
        host.Style = (Style)themes[hostType]!;
        host.Resources["ScrollBarLineButtonStyle"] = themes["ScrollBarLineButtonStyle"];
        var items = Assert.IsAssignableFrom<IList<UIElement>>(hostType.GetProperty("Items")!.GetValue(host));

        for (int i = 0; i < 16; i++)
        {
            items.Add(new MenuFlyoutItem { Text = $"Item {i}" });
        }

        host.Measure(new Size(220, 120));
        host.Arrange(new Rect(0, 0, 220, 120));
        return host;
    }

    private static MouseWheelEventArgs CreateMouseWheel(Point position, int delta, int timestamp)
    {
        return new MouseWheelEventArgs(
            UIElement.MouseWheelEvent,
            position,
            delta,
            leftButton: MouseButtonState.Released,
            middleButton: MouseButtonState.Released,
            rightButton: MouseButtonState.Released,
            xButton1: MouseButtonState.Released,
            xButton2: MouseButtonState.Released,
            modifiers: ModifierKeys.None,
            timestamp: timestamp);
    }

    private static T GetPrivateField<T>(Type ownerType, object owner, string fieldName)
    {
        var field = ownerType.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var value = field!.GetValue(owner);
        Assert.NotNull(value);
        return (T)value!;
    }

    private static void SetPrivateField(object owner, string fieldName, object value)
    {
        var field = owner.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(owner, value);
    }

    private sealed class RecordingDrawingContext : DrawingContextAdapter
    {
        public int DrawGeometryCalls { get; private set; }

        public override void DrawLine(Pen pen, Point point0, Point point1)
        {
        }

        public override void DrawRectangle(Brush? brush, Pen? pen, Rect rectangle)
        {
        }

        public override void DrawRoundedRectangle(Brush? brush, Pen? pen, Rect rectangle, double radiusX, double radiusY)
        {
        }

        public override void DrawEllipse(Brush? brush, Pen? pen, Point center, double radiusX, double radiusY)
        {
        }

        public override void DrawText(FormattedText formattedText, Point origin)
        {
        }

        public override void DrawGeometry(Brush? brush, Pen? pen, Geometry geometry)
        {
            DrawGeometryCalls++;
        }

        public override void DrawImage(ImageSource imageSource, Rect rectangle)
        {
        }

        public override void DrawBackdropEffect(Rect rectangle, IBackdropEffect effect, CornerRadius cornerRadius)
        {
        }

        public override void PushTransform(Transform transform)
        {
        }

        public override void PushClip(Geometry clipGeometry)
        {
        }

        public override void PushOpacity(double opacity)
        {
        }

        public override void Pop()
        {
        }

        public override void Close()
        {
        }
    }
}
