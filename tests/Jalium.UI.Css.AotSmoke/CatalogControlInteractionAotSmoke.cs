using System.ComponentModel;
using Jalium.UI;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Automation.Provider;
using Jalium.UI.Controls;
using Jalium.UI.Controls.DevTools;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Controls.Ribbon;
using Jalium.UI.Data;
using Jalium.UI.Documents;
using Jalium.UI.Input;
using Jalium.UI.Media;
using static ControlAotSmoke;

// Keep these scenarios typed. The catalog must not preserve all public members
// merely so the smoke test can find and invoke control-specific operations.
internal static partial class CatalogControlInteractionAotSmoke
{
    // Every concrete type receives a real content, data, or decorative fixture
    // and visible native ink. Owned parts are exercised through their actual owner.
    internal readonly record struct Coverage(bool HasSampleData, bool HasControlAction, bool RequiresNativeInk,
        string Description, FrameworkElement? NativeTarget = null);

    static CatalogControlInteractionAotSmoke()
    {
        PropertyAccessorRegistry.Register(typeof(Source), nameof(Source.Value), value => ((Source)value).Value);
        PropertyAccessorRegistry.RegisterSetter(typeof(Source), nameof(Source.Value), typeof(object),
            (source, value) => ((Source)source).Value = value);
    }

    internal static Coverage Run(FrameworkElement element, FrameworkElement host)
    {
        VerifyTagBinding(element);

        if (CatalogDevToolsAotSmoke.TryRun(element, host, out var coverage) ||
            CatalogDataInteractionAotSmoke.TryRun(element, host, out coverage) ||
            CatalogPresentationAotSmoke.TryRun(element, host, out coverage) ||
            CatalogRuntimeAotSmoke.TryRun(element, host, out coverage) ||
            CatalogMediaAotSmoke.TryRun(element, host, out coverage) ||
            CatalogHostedInteractionAotSmoke.TryRun(element, host, out coverage) ||
            TryRunCatalogFamilies(element, host, out coverage))
            return coverage;

        // Every concrete catalog type needs its own truthful fixture. Hosted
        // helpers above create the correct owner/data contract for internal
        // parts; the remaining cases are independently usable public controls.
        switch (element)
        {
            case TextBox input:
                return EditText(input, host);
            case TextBlock text:
                BindVisibleText(text, TextBlock.TextProperty, () => text.Text, host);
                return new(true, false, true, "visible text binding and source notification");
            case AccessText access:
                return BindAccessText(access, host);
            case EditControl editor:
                return EditDocument(editor, host);
            case RichTextBox rich:
                return EditRichText(rich, host);
            case PasswordBox password:
                return EditPassword(password, host);
            case ButtonBase button when IsStandaloneButton(button.GetType()):
                return ClickButton(button, host);
            case ToggleSwitch toggle:
                return Toggle(toggle, host);
            case NumberBox number:
                return StepNumber(number, host);
            case RangeBase range:
                return ChangeRange(range, host);
            case RangeSlider range:
                return ChangeRangeSelection(range, host);
            case TabControl tabs:
                return SelectTab(tabs, host);
            case DevToolsSegmentedSelector segments:
                return SelectSegment(segments, host);
            case Selector selector when selector.GetType() == typeof(ListBox) ||
                selector.GetType() == typeof(ListView) || selector.GetType() == typeof(ComboBox):
                return SelectItem(selector, host);
            case Expander expander:
                return Expand(expander, host);
            case TreeView tree:
                return SelectTreeItem(tree, host);
            case Calendar calendar:
                return SelectCalendarDay(calendar, host);
            case DatePicker date:
                return SelectDate(date, host);
            case TimePicker time:
                return SelectTime(time, host);
            case ColorPicker picker:
                return EditColor(picker, host);
            case ColorSpectrum spectrum:
                return ChangeSpectrum(spectrum, host);
            case ScrollViewer scroll:
                return ScrollContent(scroll, host);
            case GroupBox group:
                group.Header = "Catalog group";
                group.Content = new TextBlock { Text = "Catalog group content" };
                Layout(host);
                Check(ContainsText(group, "Catalog group content"), "GroupBox content was not presented");
                return new(true, false, true, "header and content presentation");
            case Label label:
                label.Content = "Catalog label";
                Layout(host);
                Check(ContainsText(label, "Catalog label"), "Label content was not presented");
                return new(true, false, true, "label content presentation");
            case Page page:
                page.Content = new TextBlock { Text = "Catalog page content" };
                Layout(host);
                Check(ContainsText(page, "Catalog page content"), "Page content was not presented");
                return new(true, false, true, "page content presentation");
            case Border border:
                border.Child = new TextBlock { Text = "Catalog border content" };
                Layout(host);
                Check(ContainsText(border, "Catalog border content"), "Border child was not presented");
                return new(true, false, true, "child content presentation");
            case Markdown markdown:
                return BindMarkdown(markdown, host);
            case QRCode qr:
                var qrSource = Bind(qr, QRCode.TextProperty, "Catalog initial");
                qrSource.Value = "Catalog Native AOT";
                Layout(host);
                Check(qr.Text == "Catalog Native AOT", "QRCode source notification failed");
                return new(true, false, true, "QR data binding and encoded presentation");
            default:
                throw new InvalidOperationException($"Concrete catalog type {element.GetType().FullName} has no real content/behavior fixture");
        }
    }

    private static void VerifyTagBinding(FrameworkElement element)
    {
        var original = element.ReadLocalValue(FrameworkElement.TagProperty);
        try
        {
            var source = Bind(element, FrameworkElement.TagProperty, "catalog initial");
            Check(Equals(element.Tag, "catalog initial"), "Initial Tag binding failed");
            source.Value = "catalog source update";
            Check(Equals(element.Tag, source.Value), "Tag source notification failed");
            element.SetCurrentValue(FrameworkElement.TagProperty, "catalog target update");
            Check(Equals(source.Value, "catalog target update"), "Tag two-way source update failed");
            source.Value = "catalog binding retained";
            Check(Equals(element.Tag, source.Value), "Tag binding did not survive a target edit");
        }
        finally
        {
            BindingOperations.ClearBinding(element, FrameworkElement.TagProperty);
            if (ReferenceEquals(original, DependencyProperty.UnsetValue))
                element.ClearValue(FrameworkElement.TagProperty);
            else
                element.SetValue(FrameworkElement.TagProperty, original);
        }
    }

    private static Source Bind(FrameworkElement target, DependencyProperty property, object? initial)
    {
        var source = new Source { Value = initial };
        target.SetBinding(property, new Binding(nameof(Source.Value))
        {
            Source = source,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        return source;
    }

    private static void BindVisibleText(FrameworkElement element, DependencyProperty property,
        Func<string> read, FrameworkElement host)
    {
        var source = Bind(element, property, "Catalog initial text");
        Check(read() == "Catalog initial text", "Initial visible text binding failed");
        source.Value = "Catalog updated text";
        Layout(host);
        Check(read() == "Catalog updated text", "Visible text source notification failed");
    }

    private static Coverage BindAccessText(AccessText access, FrameworkElement host)
    {
        // AccessText is a text primitive: unlike a Button it has no themed
        // foreground of its own. Its normal owner supplies that inherited value.
        host.SetValue(Control.ForegroundProperty, Brushes.White);
        var source = Bind(access, AccessText.TextProperty, "Catalog _initial text");
        source.Value = "_Catalog updated text";
        Layout(host);
        var display = Descendants<TextBlock>(access).Single(text => text.Name == "PART_TextDisplay");
        Check(access.Text == "_Catalog updated text" && access.DisplayText == "Catalog updated text" &&
            access.AccessKey == 'C' && access.AccessKeyIndex == 0 && display.Text == access.DisplayText &&
            display.Foreground is not null && display.FontSize > 0 && display.ActualWidth > 0 && display.ActualHeight > 0,
            $"AccessText binding, mnemonic or displayed text failed: source={source.Value}, text={access.Text}, " +
            $"display={access.DisplayText}, key={access.AccessKey}, index={access.AccessKeyIndex}, " +
            $"part={display.Text}, font={display.FontSize}, foreground={display.Foreground}, " +
            $"size={display.ActualWidth}x{display.ActualHeight}");
        return new(true, false, true, "inherited foreground, bound mnemonic text and rendered display text");
    }

    private static Coverage BindMarkdown(Markdown markdown, FrameworkElement host)
    {
        markdown.IsTextSelectionEnabled = true;
        var source = Bind(markdown, Markdown.TextProperty, "# Catalog\n\nInitial text.");
        source.Value = "# Catalog\n\nUpdated text.";
        Layout(host);
        var presenters = Descendants<MarkdownTextPresenter>(markdown).ToArray();
        markdown.SelectAll();
        string selected = markdown.SelectedText;
        string plain = markdown.GetPlainText();
        Check(markdown.Text == source.Value as string && presenters.Length == 2 &&
            presenters.All(presenter => presenter.ActualWidth > 0 && presenter.ActualHeight > 0) &&
            markdown.HasSelection && selected.Contains("Catalog", StringComparison.Ordinal) &&
            selected.Contains("Updated text.", StringComparison.Ordinal) &&
            !selected.Contains("Initial text.", StringComparison.Ordinal) &&
            plain.Contains("Updated text.", StringComparison.Ordinal),
            $"Markdown bound document was not presented/selectable: source={source.Value}, text={markdown.Text}, " +
            $"presenters={presenters.Length}, sizes={string.Join(",", presenters.Select(p => $"{p.ActualWidth}x{p.ActualHeight}"))}, " +
            $"selection={selected}, plain={plain}");
        markdown.ClearSelection();
        Check(!markdown.HasSelection && markdown.SelectedText.Length == 0, "Markdown clear selection failed");
        return new(true, true, true, "Markdown binding, actual text presenters, document selection and clear");
    }

    private static Coverage EditText(TextBox input, FrameworkElement host)
    {
        var source = Bind(input, TextBox.TextProperty, "Initial text");
        source.Value = "Editable text";
        Layout(host);
        Check(input.Text == "Editable text", "TextBox visible text binding failed");
        int changes = 0;
        input.TextChanged += (_, _) => changes++;
        input.Select(0, input.Text.Length);
        Check(input.SelectedText == "Editable text", "TextBox selection failed");
        input.SelectedText = "Edited text";
        Check(input.Text == "Edited text" && Equals(source.Value, input.Text) && changes > 0,
            "TextBox selection edit did not update text, event, and source");
        Check(input.Undo() && input.Text == "Editable text" && Equals(source.Value, input.Text),
            "TextBox undo did not restore the bound source");
        Check(input.Redo() && input.Text == "Edited text" && Equals(source.Value, input.Text),
            "TextBox redo did not restore the edit");
        Layout(host);
        return new(true, true, true, "text binding, selection edit, TextChanged, undo/redo");
    }

    private static Coverage EditDocument(EditControl editor, FrameworkElement host)
    {
        var source = Bind(editor, EditControl.TextProperty, "Catalog document");
        Layout(host);
        int changes = 0;
        editor.TextChanged += (_, _) => changes++;
        editor.AppendText(" edited");
        Check(editor.Text == "Catalog document edited" && Equals(source.Value, editor.Text) && changes > 0,
            "EditControl document edit did not reach its binding");
        editor.Undo();
        Check(editor.Text == "Catalog document" && Equals(source.Value, editor.Text),
            "EditControl undo did not restore its bound source");
        editor.Redo();
        Check(editor.Text == "Catalog document edited" && Equals(source.Value, editor.Text),
            "EditControl redo did not restore its bound source");
        Layout(host);
        return new(true, true, true, "document binding, append, TextChanged, undo/redo");
    }

    private static Coverage EditRichText(RichTextBox rich, FrameworkElement host)
    {
        rich.Document = new FlowDocument();
        rich.Document.Blocks.Add(new Paragraph(new Run("Catalog rich text")));
        Layout(host);
        int changes = 0;
        rich.TextChanged += (_, _) => changes++;
        rich.SelectAll();
        Check(rich.Selection.Text.Contains("Catalog rich text", StringComparison.Ordinal),
            "RichTextBox document selection failed");
        rich.Selection.Text = "Edited rich text";
        rich.SelectAll();
        Check(rich.Selection.Text.Contains("Edited rich text", StringComparison.Ordinal) && changes > 0,
            "RichTextBox document edit or TextChanged failed");
        Layout(host);
        return new(true, true, true, "rich document presentation, selection replacement, TextChanged");
    }

    private static Coverage EditPassword(PasswordBox password, FrameworkElement host)
    {
        int changes = 0;
        password.PasswordChanged += (_, _) => changes++;
        password.Password = "Catalog password";
        Check(password.Password == "Catalog password" && changes == 1, "Password change event failed");
        password.SelectAll();
        password.Clear();
        Check(password.Password.Length == 0 && changes == 2, "Password clear failed");
        password.Password = "Edited password";
        Layout(host);
        return new(true, true, true, "masked text presentation, PasswordChanged, selection and clear");
    }

    private static bool IsStandaloneButton(Type type) =>
        type == typeof(Button) || type == typeof(AppBarButton) || type == typeof(RibbonButton) ||
        type == typeof(HyperlinkButton) || type == typeof(RepeatButton) ||
        type == typeof(ToggleButton) || type == typeof(CheckBox) || type == typeof(RadioButton) ||
        type == typeof(AppBarToggleButton) || type == typeof(RibbonToggleButton) || type == typeof(RibbonCheckBox);

    private static Coverage ClickButton(ButtonBase button, FrameworkElement host)
    {
        const string caption = "Catalog action";
        button.Content = caption;
        if (button is AppBarButton appBar) appBar.Label = caption;
        if (button is AppBarToggleButton appToggle) appToggle.Label = caption;
        if (button is RibbonButton ribbon) ribbon.Label = caption;
        if (button is RibbonToggleButton ribbonToggle) ribbonToggle.Label = caption;
        if (button is RibbonCheckBox ribbonCheck) ribbonCheck.Label = caption;
        if (button is HyperlinkButton link) link.NavigateUri = null;
        int clicks = 0, commands = 0, checks = 0;
        button.Click += (_, _) => clicks++;
        button.Command = new RelayCommand(() => commands++);
        if (button is ToggleButton toggle)
        {
            toggle.IsChecked = false;
            toggle.Checked += (_, _) => checks++;
        }
        Layout(host);
        Check(ContainsText(button, caption), "Button caption was not presented");
        button.PerformClick();
        Check(clicks == 1 && commands == 1, "Button Click or command invocation failed");
        if (button is ToggleButton toggled)
            Check(toggled.IsChecked == true && checks == 1, "Toggle button state or Checked event failed");
        button.IsEnabled = false;
        button.PerformClick();
        Check(clicks == 1 && commands == 1, "Disabled button invoked an action");
        button.IsEnabled = true;
        Layout(host);
        return new(true, true, true, button is ToggleButton
            ? "caption, Click, command, checked state, disabled gating"
            : "caption, Click, command, disabled gating");
    }

    private static Coverage Toggle(ToggleSwitch toggle, FrameworkElement host)
    {
        toggle.Header = "Catalog toggle";
        toggle.IsOn = false;
        int changes = 0;
        toggle.Toggled += (_, _) => changes++;
        var provider = toggle.GetAutomationPeer()?.GetPattern(PatternInterface.Toggle) as IToggleProvider
            ?? throw new InvalidOperationException("ToggleSwitch has no toggle provider");
        provider.Toggle();
        Check(toggle.IsOn && changes == 1, "ToggleSwitch action or Toggled event failed");
        provider.Toggle();
        Check(!toggle.IsOn && changes == 2, "ToggleSwitch reverse action failed");
        Layout(host);
        return new(true, true, true, "toggle provider actions and Toggled events");
    }

    private static Coverage StepNumber(NumberBox number, FrameworkElement host)
    {
        number.Minimum = 0;
        number.Maximum = 10;
        number.SmallChange = 1;
        var source = Bind(number, NumberBox.ValueProperty, 4d);
        int changes = 0;
        number.ValueChanged += (_, _) => changes++;
        Layout(host);
        number.StepUp();
        Check(number.Value == 5 && Equals(source.Value, 5d) && changes == 1,
            "NumberBox step-up did not update value, binding, and event");
        number.StepDown();
        Check(number.Value == 4 && Equals(source.Value, 4d) && changes == 2,
            "NumberBox step-down did not update its source");
        Layout(host);
        return new(true, true, true, "numeric value binding, step up/down, ValueChanged");
    }

    private static Coverage ChangeRange(RangeBase range, FrameworkElement host)
    {
        range.Minimum = 0;
        range.Maximum = 10;
        var source = Bind(range, RangeBase.ValueProperty, 2d);
        int changes = 0;
        range.ValueChanged += (_, _) => changes++;
        source.Value = 4d;
        Check(range.Value == 4, "Range value source notification failed");
        range.SetCurrentValue(RangeBase.ValueProperty, 7d);
        Check(range.Value == 7 && Equals(source.Value, 7d) && changes == 2,
            "Range value change did not update source and event");
        Layout(host);
        return new(true, range is not ProgressBar, true, "range value binding and ValueChanged");
    }

    private static Coverage ChangeRangeSelection(RangeSlider range, FrameworkElement host)
    {
        range.Minimum = 0;
        range.Maximum = 100;
        range.RangeEnd = 80;
        var source = Bind(range, RangeSlider.RangeStartProperty, 20d);
        int changes = 0;
        range.RangeStartChanged += (_, _) => changes++;
        range.SetCurrentValue(RangeSlider.RangeStartProperty, 35d);
        Check(range.RangeStart == 35 && range.RangeEnd == 80 && Equals(source.Value, 35d) && changes == 1,
            "RangeSlider range edit did not update source and event");
        Layout(host);
        return new(true, true, true, "range start binding, preserved upper bound, change event");
    }

    private static Coverage SelectItem(Selector selector, FrameworkElement host)
    {
        selector.ItemsSource = new[] { "Catalog first", "Catalog second" };
        var source = Bind(selector, Selector.SelectedIndexProperty, 0);
        Layout(host);
        int changes = 0;
        selector.SelectionChanged += (_, _) => changes++;
        source.Value = 1;
        Check(selector.SelectedIndex == 1 && Equals(selector.SelectedItem, "Catalog second"),
            "Selector source notification did not select the second item");
        selector.SetCurrentValue(Selector.SelectedIndexProperty, 0);
        Check(Equals(source.Value, 0) && Equals(selector.SelectedItem, "Catalog first") && changes == 2,
            "Selector selection did not update source and event");
        Layout(host);
        Check(ContainsText(selector, "Catalog first"), "Selected item was not presented");
        return new(true, true, true, "items presentation, two-way selection, SelectionChanged");
    }

    private static Coverage SelectTab(TabControl tabs, FrameworkElement host)
    {
        var first = new TextBlock { Text = "Catalog first page" };
        var second = new TextBlock { Text = "Catalog second page" };
        tabs.Items.Add(new TabItem { Header = "First", Content = first });
        tabs.Items.Add(new TabItem { Header = "Second", Content = second });
        var source = Bind(tabs, Selector.SelectedIndexProperty, 0);
        Layout(host);
        int changes = 0;
        tabs.SelectionChanged += (_, _) => changes++;
        tabs.SetCurrentValue(Selector.SelectedIndexProperty, 1);
        Layout(host);
        Check(Equals(source.Value, 1) && ReferenceEquals(tabs.SelectedContent, second) &&
            ContainsText(tabs, "Catalog second page") && changes == 1,
            "Tab selection did not update source, page content, and event");
        return new(true, true, true, "two-way tab selection and selected page presentation");
    }

    private static Coverage SelectSegment(DevToolsSegmentedSelector selector, FrameworkElement host)
    {
        int firstActions = 0, secondActions = 0, changes = 0;
        selector.AddSegment("A", "Catalog first segment", () => firstActions++);
        selector.AddSegment("B", "Catalog second segment", () => secondActions++);
        selector.SetSelectedSilent(0);
        var source = Bind(selector, Selector.SelectedIndexProperty, 0);
        Layout(host);
        var second = (DevToolsSegmentItem)selector.Items[1];
        selector.SelectionChanged += (_, _) => changes++;
        var provider = second.GetAutomationPeer()?.GetPattern(PatternInterface.SelectionItem) as ISelectionItemProvider
            ?? throw new InvalidOperationException("DevTools segment has no selection provider");
        provider.Select();
        Check(selector.SelectedIndex == 1 && ReferenceEquals(selector.ItemContainerGenerator.ContainerFromIndex(1), second) &&
            Equals(selector.SelectedItem, second.Content) && Equals(source.Value, 1) &&
            second.IsSelected && secondActions == 1 && firstActions == 0 && changes == 1,
            $"DevTools segment action did not update selection, source, callback, and event: " +
            $"index={selector.SelectedIndex}, item={selector.SelectedItem} ({selector.SelectedItem?.GetType().Name}), " +
            $"source={source.Value}, selected={second.IsSelected}, firstActions={firstActions}, " +
            $"secondActions={secondActions}, changes={changes}");
        selector.SetSelectedSilent(0);
        Check(selector.SelectedIndex == 0 && Equals(source.Value, 0) &&
            firstActions == 0 && secondActions == 1 && changes == 2,
            $"Silent segment synchronization invoked an action or lost selection binding: index={selector.SelectedIndex}, " +
            $"source={source.Value}, firstActions={firstActions}, secondActions={secondActions}, changes={changes}");
        Layout(host);
        Check(ContainsText(selector, "A") && ContainsText(selector, "B"),
            "DevTools segment content was not presented");
        return new(true, true, true, "typed segments, selection provider, two-way binding, callbacks and silent synchronization");
    }

    private static Coverage Expand(Expander expander, FrameworkElement host)
    {
        expander.Header = "Catalog details";
        expander.Content = new TextBlock { Text = "Catalog expanded content" };
        expander.IsExpanded = false;
        int expanded = 0, collapsed = 0;
        expander.Expanded += (_, _) => expanded++;
        expander.Collapsed += (_, _) => collapsed++;
        var provider = expander.GetAutomationPeer()?.GetPattern(PatternInterface.ExpandCollapse) as IExpandCollapseProvider
            ?? throw new InvalidOperationException("Expander has no expand/collapse provider");
        provider.Expand();
        Layout(host);
        Check(expander.IsExpanded && expanded == 1 && ContainsText(expander, "Catalog expanded content"),
            "Expander expand action did not present content or raise its event");
        provider.Collapse();
        Check(!expander.IsExpanded && collapsed == 1, "Expander collapse action failed");
        provider.Expand();
        Layout(host);
        return new(true, true, true, "expand/collapse provider actions, events, content presentation");
    }

    private static Coverage SelectTreeItem(TreeView tree, FrameworkElement host)
    {
        var branch = new TreeViewItem { Header = "Catalog branch" };
        var leaf = new TreeViewItem { Header = "Catalog leaf" };
        branch.Items.Add(leaf);
        tree.Items.Add(branch);
        Layout(host);
        int selected = 0, expanded = 0;
        tree.SelectedItemChanged += (_, _) => selected++;
        branch.Expanded += (_, _) => expanded++;
        branch.IsExpanded = true;
        Layout(host);
        leaf.IsSelected = true;
        Check(branch.IsExpanded && expanded == 1 && leaf.IsSelected &&
            ReferenceEquals(tree.SelectedItem, leaf) && selected == 1,
            "Tree expansion/selection did not update the owner and events");
        Layout(host);
        Check(ContainsText(tree, "Catalog leaf"), "Expanded tree leaf was not presented");
        return new(true, true, true, "tree content, expansion, selection, owner events");
    }

    private static Coverage SelectCalendarDay(Calendar calendar, FrameworkElement host)
    {
        var date = new DateTime(2026, 7, 15);
        calendar.DisplayDate = date;
        Layout(host);
        var day = Descendants<CalendarDayButton>(calendar).Single(button => button.Date == date);
        day.PerformClick();
        Check(calendar.SelectedDate == date && day.IsSelected, "Calendar day action failed");
        return new(true, true, true, "generated day content and date selection action");
    }

    private static Coverage SelectDate(DatePicker date, FrameworkElement host)
    {
        var source = Bind(date, DatePicker.SelectedDateProperty, new DateTime(2026, 7, 15));
        int changes = 0;
        date.SelectedDateChanged += (_, _) => changes++;
        source.Value = new DateTime(2026, 7, 16);
        date.SetCurrentValue(DatePicker.SelectedDateProperty, new DateTime(2026, 7, 17));
        Layout(host);
        var input = Descendants<DatePickerTextBox>(date).Single();
        Check(Equals(source.Value, new DateTime(2026, 7, 17)) && changes == 2 &&
            date.Text.Length > 0 && input.Text == date.Text, "DatePicker binding, events, or displayed date failed");
        return new(true, true, true, "selected date binding, change events, displayed date");
    }

    private static Coverage SelectTime(TimePicker time, FrameworkElement host)
    {
        time.ClockIdentifier = "24HourClock";
        var source = Bind(time, TimePicker.SelectedTimeProperty, new TimeSpan(9, 15, 0));
        int changes = 0;
        time.SelectedTimeChanged += (_, _) => changes++;
        source.Value = new TimeSpan(10, 45, 0);
        time.SetCurrentValue(TimePicker.SelectedTimeProperty, new TimeSpan(11, 30, 0));
        Layout(host);
        Check(Equals(source.Value, new TimeSpan(11, 30, 0)) && changes == 2 &&
            time.DisplayText.Length > 0 && ContainsText(time, time.DisplayText),
            "TimePicker binding, events, or displayed time failed");
        return new(true, true, true, "selected time binding, change events, displayed time");
    }

    private static Coverage EditColor(ColorPicker picker, FrameworkElement host)
    {
        int changes = 0;
        picker.ColorChanged += (_, _) => changes++;
        picker.HexText = "#336699";
        Check(picker.CommitHexValue() && picker.Color == Color.FromRgb(0x33, 0x66, 0x99) && changes > 0,
            "ColorPicker hex edit failed to commit and raise ColorChanged");
        Layout(host);
        return new(true, true, true, "hex color edit, commit, ColorChanged");
    }

    private static Coverage ChangeSpectrum(ColorSpectrum spectrum, FrameworkElement host)
    {
        spectrum.Hue = 0;
        spectrum.Saturation = 1;
        spectrum.Value = 1;
        int changes = 0;
        spectrum.ColorChanged += (_, _) => changes++;
        spectrum.Hue = 120;
        Check(spectrum.SelectedColor.G > 250 && spectrum.SelectedColor.R < 5 &&
            spectrum.SelectedColor.B < 5 && changes == 1, "ColorSpectrum component update failed");
        Layout(host);
        return new(true, true, true, "HSV component update and ColorChanged");
    }

    private static Coverage ScrollContent(ScrollViewer scroll, FrameworkElement host)
    {
        scroll.Content = new Border
        {
            Width = 900, Height = 1400, Background = Brushes.Blue,
            Child = new TextBlock { Text = "Catalog scroll content", Foreground = Brushes.White }
        };
        Layout(host);
        int changes = 0;
        scroll.ScrollChanged += (_, _) => changes++;
        scroll.ScrollToVerticalOffset(64);
        Layout(host);
        Check(scroll.VerticalOffset == 64 && scroll.ExtentHeight > scroll.ViewportHeight && changes > 0,
            "ScrollViewer did not move its real content or raise ScrollChanged");
        return new(true, true, true, "scrollable content, offset change, ScrollChanged");
    }

    private static bool ContainsText(DependencyObject element, string expected) =>
        element is TextBlock block && block.Text == expected ||
        Descendants<TextBlock>(element).Any(text => text.Text == expected) ||
        Descendants<AccessText>(element).Any(text => text.Text == expected);

    private sealed class Source : INotifyPropertyChanged
    {
        private object? _value;
        public object? Value
        {
            get => _value;
            set
            {
                if (Equals(_value, value)) return;
                _value = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
