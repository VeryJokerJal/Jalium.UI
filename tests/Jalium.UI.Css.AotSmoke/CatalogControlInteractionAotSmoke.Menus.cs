using System.Diagnostics;
using System.Runtime.CompilerServices;
using Jalium.UI;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Automation.Provider;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Controls.Ribbon;
using Jalium.UI.Input;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using static ControlAotSmoke;

internal static partial class CatalogControlInteractionAotSmoke
{
    // MenuFlyoutPresenter requires a MenuFlyout in its constructor. Retain that
    // exact owner for typed item/action verification; do not replace the catalog
    // instance with a second presenter constructed after the fact.
    private static readonly ConditionalWeakTable<MenuFlyoutPresenter, MenuFlyout> FlyoutOwners = new();
    private static readonly ConditionalWeakTable<FrameworkElement, PopupOwnerScope> PopupOwners = new();

    internal static MenuFlyoutPresenter CreateMenuFlyoutPresenter()
    {
        var owner = new MenuFlyout();
        owner.Items.Add(new MenuFlyoutItem { Text = "Catalog first command" });
        owner.Items.Add(new ToggleMenuFlyoutItem { Text = "Catalog checked command" });
        var presenter = new MenuFlyoutPresenter(owner);
        FlyoutOwners.Add(presenter, owner);
        return presenter;
    }

    private static bool TryRunCatalogFamilies(FrameworkElement element, FrameworkElement host, out Coverage coverage)
    {
        Coverage? result = element switch
        {
            Ribbon ribbon => RibbonTabs(ribbon, host, null, null),
            RibbonTab tab => RibbonTabs(new Ribbon(), host, tab, null),
            RibbonGroup group => RibbonTabs(new Ribbon(), host, null, group),
            RibbonSplitButton split => ClickRibbonSplit(split, host),
            RibbonComboBox combo => RibbonCombo(combo, host),
            RibbonMenuButton menu => RibbonMenu(menu, host),
            RibbonGallery gallery => Gallery(gallery, host, null, null),
            RibbonGalleryCategory category => Gallery(new RibbonGallery(), host, category, null),
            RibbonGalleryItem item => Gallery(new RibbonGallery(), host, null, item),
            RibbonQuickAccessToolBar quick => QuickAccess(quick, host),
            RibbonContextualTabGroup group => ContextualHeader(group, host),
            MenuItem item => InvokeMenuItem(item, host),
            Menu menu => InvokeMenu(menu, host),
            ContextMenu menu => ContextMenuCommands(menu, host),
            MenuBar bar => MenuBarActions(bar, host, null),
            MenuBarItem item => MenuBarActions(new MenuBar(), host, item),
            MenuFlyoutPresenter presenter => FlyoutPresenterCommands(presenter, host),
            MenuFlyoutSubItem item => FlyoutItemCommands(item, host),
            MenuFlyoutItem item => FlyoutItemCommands(item, host),
            MenuPopupScrollHost scroll => MenuScroll(scroll, host),
            MenuIconPresenter icon => MenuIcon(icon, host),
            MenuFlyoutSeparator separator => SeparatorPixels(separator, host),
            AppBarSeparator separator => SeparatorPixels(separator, host),
            Separator separator => SeparatorPixels(separator, host),
            SplitButton split => ClickSplit(split, host),
            SwipeControl swipe => Swipe(swipe, host, null),
            SwipeActionButton action => Swipe(new SwipeControl(), host, action),
            ComboBoxItem item => SelectOwnedComboItem(item, host),
            ListViewItem item => SelectOwnedListItem(item, new ListView(), host),
            ListBoxItem item => SelectOwnedListItem(item, new ListBox(), host),
            TabItem item => SelectOwnedTab(item, host),
            TreeViewItem item => SelectOwnedTreeItem(item, host),
            NavigationView navigation => Navigation(navigation, host, null),
            NavigationViewItem item => Navigation(new NavigationView(), host, item),
            NavigationViewItemHeader header => NavigationHeader(header, host),
            NavigationViewItemSeparator separator => SeparatorPixels(separator, host),
            ToolBar toolBar => ToolBarCommands(toolBar, host),
            ToolBarTray tray => ToolBarTrayCommands(tray, host),
            ToolBarPanel panel => PanelCommands(panel, host),
            ToolBarOverflowPanel panel => PanelCommands(panel, host),
            TabPanel panel => TabHeaderLayout(panel, host),
            StatusBar status => StatusContent(status, host, null),
            StatusBarItem item => StatusContent(new StatusBar(), host, item),
            CommandBar commands => CommandBarActions(commands, host),
            _ => null
        };
        coverage = result.GetValueOrDefault();
        return result.HasValue;
    }

    private static T Part<T>(FrameworkElement owner, string name) where T : FrameworkElement =>
        Descendants<T>(owner).SingleOrDefault(child => child.Name == name)
            ?? throw new InvalidOperationException($"{owner.GetType().Name} has no {name} template part");

    private static void DetachCatalogElement(FrameworkElement host) => ((Border)host).Child = null;

    private static void AttachCatalogOwner(FrameworkElement host, FrameworkElement owner)
    {
        ((Border)host).Child = owner;
        owner.UpdateDefaultStyle();
        Layout(host);
    }

    private static void InvokeCommandItem(FrameworkElement item)
    {
        var invoke = item.GetAutomationPeer()?.GetPattern(PatternInterface.Invoke) as IInvokeProvider
            ?? throw new InvalidOperationException($"{item.GetType().Name} has no Invoke provider");
        invoke.Invoke();
    }

    private static Coverage InvokeMenu(MenuBase menu, FrameworkElement host)
    {
        var item = new MenuItem { Header = "Catalog command", IsCheckable = true, StaysOpenOnClick = true };
        menu.Items.Add(item);
        int clicks = 0, executions = 0;
        item.Command = new RelayCommand(() => executions++);
        item.Click += (_, _) => clicks++;
        var source = Bind(item, MenuItem.IsCheckedProperty, false);
        Layout(host);
        InvokeCommandItem(item);
        Check(item.IsChecked && Equals(source.Value, true) && clicks == 1 && executions == 1,
            $"Menu invocation failed: checked={item.IsChecked}, source={source.Value}, clicks={clicks}, commands={executions}");
        Check(ContainsText(menu, "Catalog command"), "Menu's actual item header was not presented");
        return new(true, true, true, "real menu item, command/Click, bound check state and header presentation");
    }

    private static Coverage ContextMenuCommands(ContextMenu menu, FrameworkElement host)
    {
        var item = new MenuItem { Header = "Catalog context command", IsCheckable = true, StaysOpenOnClick = true };
        menu.Items.Add(item);
        int commands = 0, clicks = 0;
        item.Command = new RelayCommand(() => commands++);
        item.Click += (_, _) => clicks++;
        var source = Bind(item, MenuItem.IsCheckedProperty, false);
        menu.PlacementTarget = host;
        menu.Placement = PlacementMode.Relative;
        menu.HorizontalOffset = 12;
        menu.VerticalOffset = 12;
        RetainPopupOwner(menu, host, () =>
        {
            menu.IsOpen = false;
            var cleanupPopup = menu.FindName("PART_Popup") as Popup
                ?? throw new InvalidOperationException("ContextMenu lost its popup template part before cleanup");
            WaitForPopup(() => !cleanupPopup.IsOpen, "ContextMenu close animation did not release its popup");
        }, show: true);
        var popup = menu.FindName("PART_Popup") as Popup
            ?? throw new InvalidOperationException("ContextMenu has no actual popup template part");
        var content = popup.Child as FrameworkElement
            ?? throw new InvalidOperationException("ContextMenu popup has no real presentation surface");
        menu.IsOpen = true;
        WaitForPopup(() => menu.IsOpen && popup.IsOpen && content.Opacity == 1,
            "ContextMenu actual popup did not complete its opening animation");
        Check(content.ActualWidth > 0 && content.ActualHeight > 0 && ContainsText(content, "Catalog context command"),
            "Open ContextMenu did not present its original item in the actual popup surface");
        InvokeCommandItem(item);
        Check(item.IsChecked && Equals(source.Value, true) && commands == 1 && clicks == 1 && menu.IsOpen,
            $"ContextMenu command failed: checked={item.IsChecked}, source={source.Value}, commands={commands}, clicks={clicks}, open={menu.IsOpen}");
        return new(true, true, true,
            "shown native Window owner with a presented frame, real popup opening animation, actual item presentation, bound check command and final popup-surface native capture", content);
    }

    private static Coverage InvokeMenuItem(MenuItem item, FrameworkElement host)
    {
        DetachCatalogElement(host);
        var menu = new Menu();
        menu.Items.Add(item);
        item.Header = "Catalog item command";
        item.IsCheckable = true;
        item.StaysOpenOnClick = true;
        int clicks = 0, executions = 0;
        item.Click += (_, _) => clicks++;
        item.Command = new RelayCommand(() => executions++);
        var source = Bind(item, MenuItem.IsCheckedProperty, false);
        AttachCatalogOwner(host, menu);
        InvokeCommandItem(item);
        Check(item.IsChecked && Equals(source.Value, true) && clicks == 1 && executions == 1,
            $"Owned menu item invocation failed: checked={item.IsChecked}, source={source.Value}, clicks={clicks}, commands={executions}");
        InvokeCommandItem(item);
        Check(!item.IsChecked && Equals(source.Value, false) && clicks == 2 && executions == 2,
            "Owned menu item reverse toggle lost its binding, Click or command");
        item.IsEnabled = false;
        bool rejected = false;
        try { InvokeCommandItem(item); } catch (InvalidOperationException) { rejected = true; }
        Check(rejected && clicks == 2 && executions == 2, "Disabled menu item executed");
        item.IsEnabled = true;
        Layout(host);
        Check(item.ActualWidth > 0 && item.ActualHeight > 0 && ContainsText(item, "Catalog item command"),
            "Original menu item has no visible header in its real owner");
        return new(true, true, true, "original container in Menu; invoke, check/uncheck, command, binding and disabled gating");
    }

    private static Coverage FlyoutPresenterCommands(MenuFlyoutPresenter presenter, FrameworkElement host)
    {
        Check(FlyoutOwners.TryGetValue(presenter, out var owner), "MenuFlyoutPresenter lost its constructor owner");
        var first = (MenuFlyoutItem)owner!.Items[0];
        var second = (ToggleMenuFlyoutItem)owner.Items[1];
        int executions = 0, clicks = 0;
        second.Command = new RelayCommand(() => executions++);
        second.Click += (_, _) => clicks++;
        var source = Bind(second, ToggleMenuFlyoutItem.IsCheckedProperty, false);
        Layout(host);
        Check(Descendants<MenuFlyoutItem>(presenter).Any(child => ReferenceEquals(child, first)) &&
            Descendants<MenuFlyoutItem>(presenter).Any(child => ReferenceEquals(child, second)),
            "MenuFlyoutPresenter did not host the constructor owner's exact menu items");
        InvokeCommandItem(second);
        Check(second.IsChecked && Equals(source.Value, true) && executions == 1 && clicks == 1,
            "Constructor-owned flyout item did not invoke its command/check binding");
        Check(ContainsText(presenter, first.Text) && ContainsText(presenter, second.Text),
            "MenuFlyoutPresenter did not present its real owner item text");
        return new(true, true, true, "typed constructor MenuFlyout owner, exact item identity, invoke/check command and binding");
    }

    private static Coverage FlyoutItemCommands(MenuFlyoutItem item, FrameworkElement host)
    {
        DetachCatalogElement(host);
        var owner = new MenuFlyout();
        owner.Items.Add(item);
        var presenter = new MenuFlyoutPresenter(owner);
        item.Text = "Catalog flyout command";
        int executions = 0, clicks = 0;
        if (item is MenuFlyoutSubItem submenu)
        {
            var leaf = new MenuFlyoutItem { Text = "Catalog nested command", Command = new RelayCommand(() => executions++) };
            leaf.Click += (_, _) => clicks++;
            submenu.Items.Add(leaf);
            AttachCatalogOwner(host, presenter);
            try
            {
                InvokeCommandItem(submenu);
                Check(submenu.IsSubMenuOpen && submenu.HasItems && submenu.Items.Count == 1,
                    "MenuFlyoutSubItem invoke did not open its real nested menu");
                InvokeCommandItem(leaf);
                submenu.HideSubMenu();
                Check(!submenu.IsSubMenuOpen && executions == 1 && clicks == 1,
                    $"Nested flyout command/close failed: open={submenu.IsSubMenuOpen}, commands={executions}, clicks={clicks}");
            }
            finally { submenu.HideSubMenu(); }
            Layout(host);
            Check(submenu.ActualWidth > 0 && submenu.ActualHeight > 0 && ContainsText(submenu, submenu.Text),
                "Original flyout subitem header was not realized");
            return new(true, true, true,
                "original subitem in real flyout presenter; invoke/open, nested command and close (popup window presentation requires a host)");
        }
        item.Command = new RelayCommand(() => executions++);
        item.Click += (_, _) => clicks++;
        Source? checkedSource = item is ToggleMenuFlyoutItem toggle
            ? Bind(toggle, ToggleMenuFlyoutItem.IsCheckedProperty, false) : null;
        AttachCatalogOwner(host, presenter);
        InvokeCommandItem(item);
        Check(executions == 1 && clicks == 1, $"Flyout command failed: clicks={clicks}, commands={executions}");
        if (item is ToggleMenuFlyoutItem checkedItem)
            Check(checkedItem.IsChecked && Equals(checkedSource!.Value, true), "ToggleMenuFlyoutItem did not update its bound state");
        Check(Descendants<MenuFlyoutItem>(presenter).Any(child => ReferenceEquals(child, item)) &&
            item.ActualWidth > 0 && item.ActualHeight > 0 && ContainsText(item, item.Text),
            "Original flyout item was not realized by its owner presenter");
        return new(true, true, true, "original item in real flyout presenter; invoke command/Click and check binding where applicable");
    }

    private static Coverage MenuBarActions(MenuBar bar, FrameworkElement host, MenuBarItem? original)
    {
        var item = original ?? new MenuBarItem();
        if (original is not null) DetachCatalogElement(host);
        item.Title = "Catalog menu";
        int executions = 0;
        var command = new MenuFlyoutItem { Text = "Catalog menu action", Command = new RelayCommand(() => executions++) };
        item.Items.Add(command);
        bar.Items.Add(item);
        if (original is not null) AttachCatalogOwner(host, bar); else Layout(host);
        var source = Bind(item, MenuBarItem.TitleProperty, "Catalog initial menu");
        source.Value = "Catalog updated menu";
        Layout(host);
        Check(item.Title == "Catalog updated menu" && ContainsText(bar, item.Title) &&
            Descendants<MenuBarItem>(bar).Any(child => ReferenceEquals(child, item)),
            "MenuBar did not realize the original item or its bound title");
        RetainPopupOwner(original ?? (FrameworkElement)bar, host, item.CloseMenu);
        var peer = item.GetAutomationPeer() ?? throw new InvalidOperationException("MenuBarItem has no peer");
        var expansion = peer.GetPattern(PatternInterface.ExpandCollapse) as IExpandCollapseProvider
            ?? throw new InvalidOperationException("MenuBarItem has no expand/collapse provider");
        var invoke = peer.GetPattern(PatternInterface.Invoke) as IInvokeProvider
            ?? throw new InvalidOperationException("MenuBarItem has no invoke provider");
        try
        {
            expansion.Expand();
            Check(item.IsMenuOpen && expansion.ExpandCollapseState == Jalium.UI.Automation.ExpandCollapseState.Expanded,
                "MenuBarItem expand provider did not open its actual owner menu");
            expansion.Collapse();
            Check(!item.IsMenuOpen, "MenuBarItem collapse provider did not close its owner menu");
            invoke.Invoke();
            Check(item.IsMenuOpen, "MenuBarItem invoke provider did not toggle open");
            InvokeCommandItem(command);
            Check(executions == 1 && item.Items.Count == 1 && !item.IsMenuOpen,
                "MenuBar's real leaf command did not execute once and close its owner menu");
        }
        finally { item.CloseMenu(); }
        Layout(host);
        return new(true, true, true, "real Window-owned MenuBar item, bound title, expand/collapse/invoke providers and leaf-command owner close");
    }

    private static Coverage MenuScroll(MenuPopupScrollHost scroll, FrameworkElement host)
    {
        scroll.Width = 260;
        scroll.Height = 140;
        for (int i = 0; i < 16; i++)
            scroll.Items.Add(new MenuFlyoutItem { Text = $"Catalog scrolling command {i}", Height = 32 });
        Layout(host);
        Check(scroll.IsOverflowing && scroll.CanScrollDown && scroll.VerticalOffset == 0,
            $"Menu scroll viewport did not overflow: overflow={scroll.IsOverflowing}, down={scroll.CanScrollDown}, offset={scroll.VerticalOffset}");
        Part<RepeatButton>(scroll, "PART_ScrollDownButton").PerformClick();
        Layout(host);
        Check(scroll.VerticalOffset > 0 && scroll.CanScrollUp, "Menu scroll down action did not move the viewport");
        Part<RepeatButton>(scroll, "PART_ScrollUpButton").PerformClick();
        Layout(host);
        Check(scroll.VerticalOffset == 0 && ContainsText(scroll, "Catalog scrolling command 0"),
            $"Menu scroll up did not restore its first row: offset={scroll.VerticalOffset}");
        return new(true, true, true, "16 actual menu items, constrained viewport, repeat-button scrolling and restored offset");
    }

    private static Coverage MenuIcon(MenuIconPresenter icon, FrameworkElement host)
    {
        var first = new TextBlock { Text = "A", Foreground = Brushes.White, FontSize = 22 };
        var second = new TextBlock { Text = "B", Foreground = Brushes.White, FontSize = 22 };
        var source = Bind(icon, MenuIconPresenter.IconProperty, first);
        Layout(host);
        Check(ReferenceEquals(icon.VisualIcon, first), "Menu icon did not host the first visual icon");
        source.Value = second;
        Layout(host);
        Check(ReferenceEquals(icon.VisualIcon, second) && Descendants<TextBlock>(icon).Contains(second) &&
            !Descendants<TextBlock>(icon).Contains(first) && second.ActualWidth > 0 && second.ActualHeight > 0,
            "Menu icon source update did not replace the actual hosted visual");
        return new(true, false, true, "bound visual icon replacement, old icon detachment and actual glyph presentation");
    }

    private static Coverage SeparatorPixels(FrameworkElement separator, FrameworkElement host)
    {
        if (separator is AppBarSeparator)
        {
            separator.Width = 16;
            separator.Height = 40;
        }
        else
        {
            separator.Width = 240;
            separator.Height = 16;
        }
        separator.HorizontalAlignment = HorizontalAlignment.Left;
        separator.VerticalAlignment = VerticalAlignment.Top;
        Layout(host);
        Check(separator.ActualWidth > 0 && separator.ActualHeight > 0, "Separator has no finite visible layout");
        return new(true, false, true, "decorative separator at a finite presentation size; native ink must come from its own default template");
    }

    private static Coverage ClickSplit(SplitButton split, FrameworkElement host)
    {
        int clicks = 0, commands = 0;
        split.Content = "Catalog split action";
        split.Command = new RelayCommand(() => commands++);
        split.Click += (_, _) => clicks++;
        Layout(host);
        var primary = Part<Button>(split, "PrimaryButton");
        primary.PerformClick();
        Check(clicks == 1 && commands == 1, "SplitButton primary part did not invoke Click and command");
        split.IsEnabled = false;
        primary.PerformClick();
        Check(clicks == 1 && commands == 1, "Disabled SplitButton invoked its primary command");
        split.IsEnabled = true;
        Layout(host);
        Check(ContainsText(split, "Catalog split action"), "SplitButton primary label is absent");
        return new(true, true, true, "real primary template button, Click/command and disabled gating");
    }

    private static Coverage Swipe(SwipeControl swipe, FrameworkElement host, SwipeActionButton? original)
    {
        if (original is not null) DetachCatalogElement(host);
        int commands = 0, invoked = 0;
        var item = new SwipeItem { Text = "Catalog swipe action", Command = new RelayCommand(() => commands++) };
        item.Invoked += (_, _) => invoked++;
        swipe.Content = new TextBlock { Text = "Catalog swipe content" };
        swipe.LeftItems = new SwipeItems { item };
        swipe.Width = 360;
        swipe.Height = 80;
        if (original is not null)
        {
            // SwipeActionButton is an owned action container. Let the real
            // default item template create and initialize it in owner order;
            // the original catalog instance already passed constructor/style/Tag.
            AttachCatalogOwner(host, swipe);
        }
        else Layout(host);
        Check(swipe.Open(SwipeDirection.Left) && swipe.IsOpen, "SwipeControl did not reveal its actual action items");
        Layout(host);
        var action = Descendants<SwipeActionButton>(swipe).Single(button => ReferenceEquals(button.Item, item));
        Check(original is null || action.GetType() == original.GetType(), "SwipeControl did not generate the exact catalog action-button type");
        Check(ReferenceEquals(action.Owner, swipe) && action.ActualWidth > 0 && action.ActualHeight > 0,
            "Swipe action was not realized under its owning action presenter");
        Check(action.TemplateRootInternal is not null && NativeControlRenderingSmoke.HasInk(NativeControlRenderingSmoke.Capture(action,
            RenderContext.Current ?? throw new InvalidOperationException("Swipe action has no native rendering context"))),
            "Actual owner-generated swipe action produced no native ink of its own");
        action.PerformClick();
        Check(commands == 1 && invoked == 1 && !swipe.IsOpen,
            $"Swipe action failed: commands={commands}, invoked={invoked}, open={swipe.IsOpen}");
        Check(swipe.Open(SwipeDirection.Left), "SwipeControl could not reopen after invocation");
        Layout(host);
        Check(ContainsText(swipe, item.Text), "Reopened swipe action has no actual label");
        return new(true, true, true, original is null
            ? "real SwipeControl action host, reveal/invoke/close/reopen, command and Invoked event"
            : "original constructor/style/Tag plus exact-type action generated by real SwipeControl default template; own native ink, reveal/invoke/close/reopen and command");
    }

    private static void RetainPopupOwner(FrameworkElement key, FrameworkElement host, Action close, bool show = false)
    {
        var scope = new PopupOwnerScope(close);
        PopupOwners.Add(key, scope);
        scope.Attach(host, show);
    }

    internal static void Cleanup(FrameworkElement element)
    {
        if (!PopupOwners.TryGetValue(element, out var scope)) return;
        PopupOwners.Remove(element);
        scope.Dispose();
    }

    private static void WaitForPopup(Func<bool> condition, string failure, TimeSpan? timeout = null)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.Elapsed < (timeout ?? TimeSpan.FromSeconds(3)))
        {
            Jalium.UI.Threading.Dispatcher.CurrentDispatcher.ProcessQueue();
            Thread.Sleep(1);
        }
        Check(condition(), failure);
    }

    private sealed class PopupOwnerScope : IDisposable
    {
        private readonly Application _application;
        private readonly ShutdownMode _shutdownMode;
        private readonly Window? _mainWindow;
        private readonly Window _owner;
        private readonly Action _close;

        internal PopupOwnerScope(Action close)
        {
            _application = Application.Current ?? throw new InvalidOperationException("Popup catalog needs the active application");
            _shutdownMode = _application.ShutdownMode;
            _mainWindow = _application.MainWindow;
            _close = close;
            _application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                _owner = new Window
                {
                    Width = 600, Height = 700, TitleBarStyle = WindowTitleBarStyle.Native,
                    ShowActivated = false, ShowInTaskbar = false
                };
            }
            catch
            {
                _application.MainWindow = _mainWindow;
                _application.ShutdownMode = _shutdownMode;
                throw;
            }
        }

        internal void Attach(FrameworkElement host, bool show)
        {
            _owner.Content = host;
            Layout(_owner);
            if (show)
            {
                // Frame-paced DispatcherTimers intentionally stop when no native
                // window can present. Exercise the actual window lifecycle so
                // ContextMenu's normal opening and closing animations receive
                // their real composition ticks; a detached owner cannot do so.
                _owner.Show();
                Check(_owner.Handle != nint.Zero, "ContextMenu owner did not create its native window");
                _owner.ForceRenderFrame();
                WaitForPopup(() => _owner.SuccessfulPresentCount > 0,
                    "ContextMenu owner did not present its first native frame", TimeSpan.FromSeconds(15));
            }
        }

        public void Dispose()
        {
            try { _close(); }
            finally
            {
                try
                {
                    _owner.Content = null;
                    _owner.Close();
                    Jalium.UI.Threading.Dispatcher.CurrentDispatcher.ProcessQueue();
                }
                finally
                {
                    _application.MainWindow = _mainWindow;
                    _application.ShutdownMode = _shutdownMode;
                }
            }
        }
    }
}
