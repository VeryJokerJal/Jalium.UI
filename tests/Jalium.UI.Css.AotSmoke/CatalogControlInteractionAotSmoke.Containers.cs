using Jalium.UI;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Automation.Provider;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Interop;
using static ControlAotSmoke;

internal static partial class CatalogControlInteractionAotSmoke
{
    private static ISelectionItemProvider SelectionProvider(FrameworkElement element) =>
        element.GetAutomationPeer()?.GetPattern(PatternInterface.SelectionItem) as ISelectionItemProvider
            ?? throw new InvalidOperationException($"{element.GetType().Name} has no selection provider");

    private static Coverage SelectOwnedListItem(ListBoxItem item, ListBox owner, FrameworkElement host)
    {
        DetachCatalogElement(host);
        item.Content = "Catalog owned row";
        owner.Items.Add(new ListBoxItem { Content = "Catalog first row" });
        owner.Items.Add(item);
        var source = Bind(owner, Selector.SelectedIndexProperty, 0);
        AttachCatalogOwner(host, owner);
        int changes = 0;
        owner.SelectionChanged += (_, _) => changes++;
        SelectionProvider(item).Select();
        Layout(host);
        Check(owner.SelectedIndex == 1 && Equals(source.Value, 1) && changes == 1 && item.IsSelected &&
            ReferenceEquals(owner.ItemContainerGenerator.ContainerFromIndex(1), item) &&
            item.ActualWidth > 0 && item.ActualHeight > 0 && ContainsText(item, "Catalog owned row"),
            $"Owned list item failed: index={owner.SelectedIndex}, source={source.Value}, events={changes}, selected={item.IsSelected}");
        return new(true, true, true, "original item in actual ListBox/ListView owner, selection provider, bound index and visible row");
    }

    private static Coverage SelectOwnedComboItem(ComboBoxItem item, FrameworkElement host)
    {
        DetachCatalogElement(host);
        var owner = new ComboBox();
        item.Content = "Catalog owned choice";
        owner.Items.Add(new ComboBoxItem { Content = "Catalog first choice" });
        owner.Items.Add(item);
        var source = Bind(owner, Selector.SelectedIndexProperty, 0);
        AttachCatalogOwner(host, owner);
        owner.RefreshItemsInternal();
        int changes = 0;
        owner.SelectionChanged += (_, _) => changes++;
        SelectionProvider(item).Select();
        Layout(host);
        Check(owner.SelectedIndex == 1 && Equals(source.Value, 1) && changes == 1 && item.IsSelected &&
            ReferenceEquals(owner.ItemContainerGenerator.ContainerFromIndex(1), item) &&
            ContainsText(owner, "Catalog owned choice"),
            $"Owned combo item selection failed: index={owner.SelectedIndex}, source={source.Value}, events={changes}, selected={item.IsSelected}");
        // A closed ComboBox presents its selection box, not the popup rows. Paint
        // this exact, owner-generated row at a finite popup-row size separately.
        item.Measure(new Size(260, 48));
        item.Arrange(new Rect(0, 0, 260, 48));
        item.UpdateLayout();
        var context = RenderContext.Current ?? throw new InvalidOperationException("No native context for combo row");
        Check(ContainsText(item, "Catalog owned choice") &&
            NativeControlRenderingSmoke.HasInk(NativeControlRenderingSmoke.Capture(item, context)),
            "The original ComboBoxItem's actual default row template produced no text/native pixels");
        return new(true, true, true, "original ComboBox row, selection provider/binding, selected caption and separate real row native paint");
    }

    private static Coverage SelectOwnedTab(TabItem item, FrameworkElement host)
    {
        DetachCatalogElement(host);
        var owner = new TabControl();
        item.Header = "Catalog owned tab";
        item.Content = new TextBlock { Text = "Catalog owned page" };
        owner.Items.Add(new TabItem { Header = "First", Content = new TextBlock { Text = "First page" } });
        owner.Items.Add(item);
        var source = Bind(owner, Selector.SelectedIndexProperty, 0);
        AttachCatalogOwner(host, owner);
        int changes = 0;
        owner.SelectionChanged += (_, _) => changes++;
        SelectionProvider(item).Select();
        Layout(host);
        Check(owner.SelectedIndex == 1 && Equals(source.Value, 1) && item.IsSelected && changes == 1 &&
            ReferenceEquals(owner.SelectedContent, item.Content) && ContainsText(owner, "Catalog owned page") &&
            ContainsText(item, "Catalog owned tab"), "Original TabItem did not select/present its page through the actual owner");
        return new(true, true, true, "original tab in TabControl, selection provider, index binding and selected page presentation");
    }

    private static Coverage SelectOwnedTreeItem(TreeViewItem item, FrameworkElement host)
    {
        DetachCatalogElement(host);
        var owner = new TreeView();
        item.Header = "Catalog owned branch";
        var leaf = new TreeViewItem { Header = "Catalog owned leaf" };
        item.Items.Add(leaf);
        owner.Items.Add(item);
        var expandedSource = Bind(item, TreeViewItem.IsExpandedProperty, false);
        AttachCatalogOwner(host, owner);
        int expanded = 0, selection = 0;
        item.Expanded += (_, _) => expanded++;
        owner.SelectedItemChanged += (_, _) => selection++;
        var expand = item.GetAutomationPeer()?.GetPattern(PatternInterface.ExpandCollapse) as IExpandCollapseProvider
            ?? throw new InvalidOperationException("TreeViewItem has no expand provider");
        expand.Expand();
        Layout(host);
        SelectionProvider(leaf).Select();
        Check(item.IsExpanded && Equals(expandedSource.Value, true) && expanded == 1 &&
            leaf.IsSelected && ReferenceEquals(owner.SelectedItem, leaf) && selection == 1 &&
            ContainsText(owner, "Catalog owned leaf"), "Original tree item expansion/selection failed in its real owner");
        return new(true, true, true, "original branch in TreeView, bound expansion, child selection providers and owner events");
    }

    private static Coverage Navigation(NavigationView navigation, FrameworkElement host, NavigationViewItem? original)
    {
        if (original is not null) DetachCatalogElement(host);
        navigation.PaneDisplayMode = NavigationViewPaneDisplayMode.Left;
        navigation.IsPaneOpen = true;
        navigation.PaneTitle = "Catalog navigation";
        var first = new NavigationViewItem { Content = "Catalog first destination" };
        var second = original ?? new NavigationViewItem();
        second.Content = "Catalog second destination";
        navigation.MenuItems.Add(first);
        navigation.MenuItems.Add(second);
        navigation.Content = new TextBlock { Text = "Catalog navigation content" };
        var source = Bind(navigation, NavigationView.SelectedItemProperty, first);
        if (original is not null) AttachCatalogOwner(host, navigation); else Layout(host);
        int invoked = 0, selected = 0, itemInvoked = 0;
        navigation.ItemInvoked += (_, _) => invoked++;
        navigation.SelectionChanged += (_, _) => selected++;
        second.Invoked += (_, _) => itemInvoked++;
        // This is the same typed owner action used by NavigationViewItem's
        // pointer handler, preserving selection, item and owner event ordering.
        navigation.HandleItemClicked(second);
        Layout(host);
        Check(ReferenceEquals(navigation.SelectedItem, second) && ReferenceEquals(source.Value, second) &&
            second.IsSelected && !first.IsSelected && invoked == 1 && selected == 1 && itemInvoked == 1,
            $"Navigation activation failed: source={source.Value}, invoked={invoked}, selected={selected}, item={itemInvoked}");
        Check(Descendants<NavigationViewItem>(navigation).Contains(second) &&
            second.ActualWidth > 0 && second.ActualHeight > 0 && ContainsText(navigation, "Catalog second destination"),
            "NavigationView did not realize its original destination item");
        return new(true, true, true, "real destination items, owner activation, two-way selection, item/owner events and content");
    }

    private static Coverage NavigationHeader(NavigationViewItemHeader header, FrameworkElement host)
    {
        DetachCatalogElement(host);
        var owner = new NavigationView { PaneDisplayMode = NavigationViewPaneDisplayMode.Left, IsPaneOpen = true };
        var source = Bind(header, ContentControl.ContentProperty, "Catalog initial section");
        owner.MenuItems.Add(header);
        owner.MenuItems.Add(new NavigationViewItem { Content = "Catalog destination" });
        AttachCatalogOwner(host, owner);
        source.Value = "Catalog updated section";
        Layout(host);
        Check(Equals(header.Content, source.Value) && header.ActualWidth > 0 && header.ActualHeight > 0 &&
            ContainsText(header, "Catalog updated section"), "Navigation section header was not presented in its real owner");
        return new(true, false, true, "original section header in NavigationView, content binding and actual heading presentation");
    }

    private static Button CommandButton(string caption, Action action) =>
        new() { Content = caption, Width = 140, Height = 32, Command = new RelayCommand(action) };

    private static Coverage ToolBarCommands(ToolBar toolbar, FrameworkElement host)
    {
        int commands = 0;
        var button = CommandButton("Catalog tool action", () => commands++);
        toolbar.Items.Add(button);
        Layout(host);
        button.PerformClick();
        Check(commands == 1 && Descendants<Button>(toolbar).Contains(button) &&
            button.ActualWidth > 0 && button.ActualHeight > 0 && ContainsText(toolbar, "Catalog tool action"),
            "ToolBar did not realize or invoke its command");
        return new(true, true, true, "actual toolbar item, visible content and typed command invocation");
    }

    private static Coverage ToolBarTrayCommands(ToolBarTray tray, FrameworkElement host)
    {
        int firstCommands = 0, secondCommands = 0;
        var first = new ToolBar { Band = 0 };
        var second = new ToolBar { Band = 1 };
        var firstButton = CommandButton("Catalog first tool", () => firstCommands++);
        var secondButton = CommandButton("Catalog second tool", () => secondCommands++);
        first.Items.Add(firstButton);
        second.Items.Add(secondButton);
        tray.ToolBars.Add(first);
        tray.ToolBars.Add(second);
        Layout(host);
        firstButton.PerformClick();
        secondButton.PerformClick();
        Check(firstCommands == 1 && secondCommands == 1 && first.ActualHeight > 0 && second.ActualHeight > 0 &&
            Descendants<ToolBar>(tray).Contains(first) && Descendants<ToolBar>(tray).Contains(second) &&
            ContainsText(tray, "Catalog first tool") && ContainsText(tray, "Catalog second tool"),
            "ToolBarTray did not arrange and invoke both actual toolbar bands");
        return new(true, true, true, "two real toolbar bands, command items, layout and invocation");
    }

    private static Coverage PanelCommands(Panel panel, FrameworkElement host)
    {
        int firstCommands = 0, secondCommands = 0;
        var first = CommandButton("Catalog first tool", () => firstCommands++);
        var second = CommandButton("Catalog second tool", () => secondCommands++);
        panel.Children.Add(first);
        panel.Children.Add(second);
        panel.Width = 320;
        panel.Height = 100;
        if (panel is ToolBarOverflowPanel overflow) overflow.WrapWidth = 160;
        Layout(host);
        first.PerformClick();
        second.PerformClick();
        Check(firstCommands == 1 && secondCommands == 1 && first.ActualWidth > 0 && first.ActualHeight > 0 &&
            second.ActualWidth > 0 && second.ActualHeight > 0 && ContainsText(panel, "Catalog second tool"),
            "Toolbar panel failed real child layout or invocation");
        return new(true, true, true, "actual command children in the original panel, finite layout and child invocation");
    }

    private static Coverage TabHeaderLayout(TabPanel panel, FrameworkElement host)
    {
        var first = new TabItem { Header = "Catalog first header", IsSelected = true };
        var second = new TabItem { Header = "Catalog second header" };
        panel.Children.Add(first);
        panel.Children.Add(second);
        panel.Width = 360;
        panel.Height = 100;
        Layout(host);
        Check(first.ActualWidth > 0 && second.ActualWidth > 0 && first.ActualHeight > 0 && second.ActualHeight > 0 &&
            ContainsText(panel, "Catalog first header") && ContainsText(panel, "Catalog second header"),
            "TabPanel did not arrange and present its real tab headers");
        return new(true, false, true, "real selected/unselected tab headers and finite panel layout");
    }

    private static Coverage StatusContent(StatusBar status, FrameworkElement host, StatusBarItem? original)
    {
        if (original is not null) DetachCatalogElement(host);
        var item = original ?? new StatusBarItem();
        status.Items.Add(item);
        var source = Bind(item, ContentControl.ContentProperty, "Catalog initial status");
        if (original is not null) AttachCatalogOwner(host, status); else Layout(host);
        source.Value = "Catalog status ready";
        Layout(host);
        Check(Equals(item.Content, source.Value) && Descendants<StatusBarItem>(status).Contains(item) &&
            item.ActualWidth > 0 && item.ActualHeight > 0 && ContainsText(item, "Catalog status ready"),
            "StatusBar did not realize and update its original item's content");
        return new(true, false, true, "actual status item, content source notification and visible status presentation");
    }

    private static Coverage CommandBarActions(CommandBar bar, FrameworkElement host)
    {
        int commands = 0;
        var button = new AppBarButton { Label = "Catalog command bar action", Command = new RelayCommand(() => commands++) };
        bar.PrimaryCommands.Add(button);
        bar.SecondaryCommands.Add(new AppBarButton { Label = "Catalog overflow action" });
        Layout(host);
        button.PerformClick();
        Check(commands == 1 && bar.HasPrimaryCommands && bar.HasSecondaryCommands &&
            Descendants<AppBarButton>(bar).Contains(button) && button.ActualWidth > 0 && button.ActualHeight > 0,
            "CommandBar did not present/invoke its actual primary command or retain secondary data");
        return new(true, true, true, "real primary/secondary command collections, primary command caption and invocation");
    }
}
