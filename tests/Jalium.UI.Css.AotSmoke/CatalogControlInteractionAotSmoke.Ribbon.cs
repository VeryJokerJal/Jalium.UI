using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Controls.Ribbon;
using Jalium.UI.Input;
using static ControlAotSmoke;

internal static partial class CatalogControlInteractionAotSmoke
{
    private static Coverage RibbonTabs(Ribbon ribbon, FrameworkElement host, RibbonTab? originalTab, RibbonGroup? originalGroup)
    {
        if (originalTab is not null || originalGroup is not null) DetachCatalogElement(host);
        ribbon.Title = "Catalog ribbon";
        var first = new RibbonTab { Header = "Catalog first tab" };
        var second = originalTab ?? new RibbonTab();
        second.Header = "Catalog second tab";
        var group = originalGroup ?? new RibbonGroup();
        group.Header = "Catalog group";
        int commands = 0, selectionChanges = 0;
        var action = new RibbonButton { Label = "Catalog ribbon action", Command = new RelayCommand(() => commands++) };
        group.Items.Add(action);
        second.Items.Add(group);
        first.Items.Add(new RibbonGroup { Header = "First group" });
        ribbon.Items.Add(first);
        ribbon.Items.Add(second);
        var source = Bind(ribbon, Selector.SelectedIndexProperty, 0);
        if (originalTab is not null || originalGroup is not null) AttachCatalogOwner(host, ribbon);
        else Layout(host);
        ribbon.SelectionChanged += (_, _) => selectionChanges++;
        Part<Button>(second, "PART_HeaderButton").PerformClick();
        Layout(host);
        Check(ribbon.SelectedIndex == 1 && ReferenceEquals(ribbon.SelectedTab, second) && second.IsSelected &&
            !first.IsSelected && Equals(source.Value, 1) && selectionChanges == 1,
            $"Ribbon header selection failed: index={ribbon.SelectedIndex}, source={source.Value}, events={selectionChanges}");
        Check(Descendants<RibbonGroup>(ribbon).Any(child => ReferenceEquals(child, group)) &&
            group.ActualWidth > 0 && group.ActualHeight > 0 && ContainsText(ribbon, action.Label),
            "Ribbon did not present the selected tab's exact group and command");
        action.PerformClick();
        Check(commands == 1, "Selected Ribbon group's real button did not execute");
        return new(true, true, true, "real tabs/groups, header-button selection, two-way index, selected group presentation and command");
    }

    private static Coverage ClickRibbonSplit(RibbonSplitButton split, FrameworkElement host)
    {
        int commands = 0, clicks = 0;
        split.Label = "Catalog ribbon split";
        split.IsCheckable = true;
        split.Command = new RelayCommand(() => commands++);
        split.Click += (_, _) => clicks++;
        var source = Bind(split, RibbonSplitButton.IsCheckedProperty, false);
        split.Items.Add(new RibbonMenuItem { Header = "Catalog secondary command" });
        Layout(host);
        var primary = Part<Button>(split, "PART_HeaderButton");
        primary.PerformClick();
        Check(split.IsChecked && Equals(source.Value, true) && clicks == 1 && commands == 1,
            $"Ribbon split primary failed: checked={split.IsChecked}, source={source.Value}, clicks={clicks}, commands={commands}");
        split.IsEnabled = false;
        primary.PerformClick();
        Check(clicks == 1 && commands == 1, "Disabled RibbonSplitButton executed");
        split.IsEnabled = true;
        Layout(host);
        Check(ContainsText(split, split.Label), "RibbonSplitButton primary caption was not presented");
        return new(true, true, true, "real primary template button, command/Click, bound check state and disabled gating");
    }

    private static Coverage RibbonMenu(RibbonMenuButton menu, FrameworkElement host)
    {
        int commands = 0, opened = 0, closed = 0;
        var source = Bind(menu, RibbonMenuButton.LabelProperty, "Catalog ribbon menu");
        source.Value = "Catalog updated ribbon menu";
        var item = new RibbonMenuItem { Header = "Catalog ribbon menu command", Command = new RelayCommand(() => commands++) };
        menu.Items.Add(item);
        menu.DropDownOpened += (_, _) => opened++;
        menu.DropDownClosed += (_, _) => closed++;
        Layout(host);
        var header = Part<Button>(menu, "PART_HeaderButton");
        try
        {
            header.PerformClick();
            Check(menu.IsDropDownOpen && opened == 1, $"Ribbon menu did not open: open={menu.IsDropDownOpen}, opened={opened}");
            InvokeCommandItem(item);
            // A popup that has no window yet may defer its visual attachment.
            // Close through the same public state while keeping the leaf command
            // and its real item data independently observable.
            menu.SetCurrentValue(RibbonMenuButton.IsDropDownOpenProperty, false);
            Check(!menu.IsDropDownOpen && commands == 1 && closed == 1,
                $"Ribbon menu close/command failed: open={menu.IsDropDownOpen}, commands={commands}, closed={closed}");
        }
        finally { menu.SetCurrentValue(RibbonMenuButton.IsDropDownOpenProperty, false); }
        Layout(host);
        Check(menu.Label == "Catalog updated ribbon menu" && ContainsText(menu, menu.Label),
            "Ribbon menu's bound header caption was not presented");
        return new(true, true, true, "bound header, actual dropdown button/open-close events and leaf command; popup window presentation requires a host");
    }

    private static Coverage RibbonCombo(RibbonComboBox combo, FrameworkElement host)
    {
        var gallery = new RibbonGallery();
        gallery.Items.Add("Catalog first choice");
        gallery.Items.Add("Catalog second choice");
        combo.Items.Add(gallery);
        var source = Bind(gallery, RibbonGallery.SelectedItemProperty, "Catalog first choice");
        Layout(host);
        int changes = 0;
        gallery.SelectionChanged += (_, _) => changes++;
        gallery.SetCurrentValue(RibbonGallery.SelectedItemProperty, "Catalog second choice");
        Layout(host);
        Check(Equals(source.Value, "Catalog second choice") && changes == 1 &&
            Equals(combo.SelectionBoxItem, "Catalog second choice") && combo.Text == "Catalog second choice" &&
            ContainsText(combo, "Catalog second choice"),
            $"RibbonComboBox gallery selection was not presented: source={source.Value}, events={changes}, " +
            $"box={combo.SelectionBoxItem}, text={combo.Text}, label={combo.Label}");
        source.Value = "Catalog first choice";
        Layout(host);
        Check(combo.Text == "Catalog first choice" && ContainsText(combo, combo.Text),
            "RibbonComboBox did not react to its gallery selection source");
        return new(true, true, true, "real gallery items, two-way gallery selection, selection-box and bound caption presentation");
    }

    private static Coverage Gallery(RibbonGallery gallery, FrameworkElement host, RibbonGalleryCategory? originalCategory,
        RibbonGalleryItem? originalItem)
    {
        if (originalCategory is not null || originalItem is not null) DetachCatalogElement(host);
        var category = originalCategory ?? new RibbonGalleryCategory();
        category.Header = "Catalog gallery";
        var first = new RibbonGalleryItem { Content = "Catalog first style" };
        var second = originalItem ?? new RibbonGalleryItem();
        second.Content = "Catalog second style";
        category.Items.Add(first);
        category.Items.Add(second);
        gallery.Items.Add(category);
        var source = Bind(gallery, RibbonGallery.SelectedItemProperty, first);
        if (originalCategory is not null || originalItem is not null) AttachCatalogOwner(host, gallery);
        else Layout(host);
        int changes = 0;
        gallery.SelectionChanged += (_, _) => changes++;
        Part<Button>(second, "PART_Button").PerformClick();
        Layout(host);
        Check(ReferenceEquals(gallery.SelectedItem, second) && ReferenceEquals(source.Value, second) &&
            second.IsSelected && !first.IsSelected && changes == 1,
            $"Ribbon gallery selection failed: selected={gallery.SelectedItem}, source={source.Value}, " +
            $"first={first.IsSelected}, second={second.IsSelected}, events={changes}");
        Check(Descendants<RibbonGalleryCategory>(gallery).Any(child => ReferenceEquals(child, category)) &&
            Descendants<RibbonGalleryItem>(gallery).Any(child => ReferenceEquals(child, second)) &&
            second.ActualWidth > 0 && second.ActualHeight > 0 && ContainsText(gallery, "Catalog second style"),
            "Original gallery category/item or its content was not realized");
        return new(true, true, true, "exact category/item owner chain, real item button, two-way selection, states and content");
    }

    private static Coverage QuickAccess(RibbonQuickAccessToolBar toolbar, FrameworkElement host)
    {
        int commands = 0;
        var button = new RibbonButton { Label = "Catalog quick action", Command = new RelayCommand(() => commands++) };
        toolbar.Items.Add(button);
        Layout(host);
        button.PerformClick();
        Check(commands == 1 && Descendants<RibbonButton>(toolbar).Contains(button) &&
            button.ActualWidth > 0 && button.ActualHeight > 0 && ContainsText(toolbar, button.Label),
            "Quick Access toolbar did not realize or invoke its real command");
        return new(true, true, true, "real Quick Access item, visible command caption and invocation");
    }

    private static Coverage ContextualHeader(RibbonContextualTabGroup group, FrameworkElement host)
    {
        var source = Bind(group, RibbonContextualTabGroup.HeaderProperty, "Catalog initial context");
        source.Value = "Catalog contextual tools";
        group.IsGroupVisible = true;
        Layout(host);
        Check(Equals(group.Header, source.Value) && ContainsText(group, "Catalog contextual tools") &&
            group.Visibility == Visibility.Visible, "Contextual Ribbon group did not present its bound header");
        group.IsGroupVisible = false;
        Check(group.Visibility == Visibility.Collapsed, "Contextual Ribbon group did not hide");
        group.IsGroupVisible = true;
        Layout(host);
        Check(group.Visibility == Visibility.Visible && ContainsText(group, "Catalog contextual tools"),
            "Contextual Ribbon group did not restore its header");
        return new(true, true, true, "bound contextual heading and group visibility transition");
    }
}
