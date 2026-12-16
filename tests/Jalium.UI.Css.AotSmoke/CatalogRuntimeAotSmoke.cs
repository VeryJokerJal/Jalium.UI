using System.Collections.ObjectModel;
using System.Text.Json;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Data;
using Jalium.UI.Input;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using static ControlAotSmoke;

internal static class CatalogRuntimeAotSmoke
{
    internal static bool TryRun(FrameworkElement element, FrameworkElement host,
        out CatalogControlInteractionAotSmoke.Coverage coverage)
    {
        string description;
        switch (element)
        {
            case GridSplitter splitter:
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new() { Width = new GridLength(120) });
                grid.ColumnDefinitions.Add(new() { Width = new GridLength(6) });
                grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                var left = new TextBlock { Text = "Resizable left pane", Foreground = Brushes.White };
                var right = new TextBlock { Text = "Resizable right pane", Foreground = Brushes.White };
                Grid.SetColumn(splitter, 1); Grid.SetColumn(right, 2);
                splitter.ResizeDirection = GridResizeDirection.Columns;
                splitter.ResizeBehavior = GridResizeBehavior.PreviousAndNext;
                ((Border)host).Child = null;
                grid.Children.Add(left); grid.Children.Add(splitter); grid.Children.Add(right);
                ((Border)host).Child = grid; Layout(host);
                var originalWidth = grid.ColumnDefinitions[0].ActualWidth;
                splitter.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent, Source = splitter });
                splitter.RaiseEvent(new DragDeltaEventArgs(16, 0) { RoutedEvent = Thumb.DragDeltaEvent, Source = splitter });
                splitter.RaiseEvent(new DragCompletedEventArgs(16, 0, false) { RoutedEvent = Thumb.DragCompletedEvent, Source = splitter });
                Layout(host);
                Check(Math.Abs(grid.ColumnDefinitions[0].ActualWidth - originalWidth - 16) < .01,
                    "GridSplitter drag did not resize its real grid columns");
                RequireOwnInk(splitter, "GridSplitter");
                description = "original splitter in real Grid, routed drag and exact pane resize";
                break;
            case Thumb thumb:
                thumb.Width = 32; thumb.Height = 32;
                thumb.HorizontalAlignment = HorizontalAlignment.Left; thumb.VerticalAlignment = VerticalAlignment.Top;
                int starts = 0, finishes = 0; double movement = 0;
                thumb.DragStarted += (_, _) => starts++;
                thumb.DragDelta += (_, e) => movement += e.HorizontalChange;
                thumb.DragCompleted += (_, e) => { Check(!e.Canceled, "Thumb pointer drag was unexpectedly cancelled"); finishes++; };
                Layout(host);
                thumb.RaiseEvent(MouseButton(UIElement.MouseDownEvent, new(8, 8), MouseButtonState.Pressed));
                thumb.RaiseEvent(new MouseEventArgs(UIElement.MouseMoveEvent, new Point(20, 8), MouseButtonState.Pressed,
                    MouseButtonState.Released, MouseButtonState.Released, MouseButtonState.Released, MouseButtonState.Released,
                    ModifierKeys.None, 1));
                thumb.RaiseEvent(MouseButton(UIElement.MouseUpEvent, new(20, 8), MouseButtonState.Released));
                Check(starts == 1 && finishes == 1 && Math.Abs(movement - 12) < .01 && !thumb.IsDragging,
                    "Thumb mouse capture/drag/completion did not preserve the exact pointer movement");
                description = "real mouse drag lifecycle, exact delta, completion and native thumb paint";
                break;
            case Terminal terminal:
                terminal.AutoStartShell = false;
                terminal.IsReadOnly = true;
                terminal.Clear(); Layout(host);
                var terminalBefore = Capture(terminal);
                terminal.Write("\u001b[32mCatalog terminal\u001b[0m\r\nNative output");
                Layout(host);
                Changed(terminalBefore, Capture(terminal), "Unselected terminal output");
                // Selection paints its own background; keep it out of the content
                // pixel comparison so it cannot stand in for terminal output.
                terminal.SelectAll();
                Check(terminal.GetSelectedText().Contains("Catalog terminal", StringComparison.Ordinal) &&
                    terminal.GetSelectedText().Contains("Native output", StringComparison.Ordinal) && !terminal.IsProcessRunning,
                    "Terminal VT output/selection did not retain the source text");
                terminal.Clear(); terminal.SelectAll();
                Check(string.IsNullOrWhiteSpace(terminal.GetSelectedText()), "Terminal clear left previous output in its selection");
                terminal.WriteLine("Catalog final output"); Layout(host);
                description = "VT text, selection, clear and native output pixels; no shell process required";
                break;
            case HexEditor hex:
                hex.Data = new byte[] { 0x41, 0x42, 0x43, 0x44 };
                Layout(host); var hexBefore = Capture(host);
                int byteEdits = 0; hex.ByteModified += (_, _) => byteEdits++;
                hex.ReplaceBytes(1, new byte[] { 0x61, 0x62 });
                Check(hex.Data.SequenceEqual(new byte[] { 0x41, 0x61, 0x62, 0x44 }) && byteEdits == 2,
                    "Hex editor byte edits did not change the source and raise exact events");
                Layout(host); Changed(hexBefore, Capture(host), "Hex edit");
                hex.IsReadOnly = true; hex.ReplaceBytes(0, new byte[] { 0 });
                Check(hex.Data[0] == 0x41 && byteEdits == 2, "Read-only hex editor accepted a byte edit");
                hex.IsReadOnly = false;
                description = "real byte editing, exact events, read-only gating and changed native glyphs";
                break;
            case DiffViewer diff:
                diff.OriginalText = "Same\nOriginal\nTail";
                diff.ModifiedText = "Same\nModified\nTail";
                Layout(host); Check(diff.GetChangeCount() > 0, "Diff viewer did not compute a real change");
                int navigations = 0; diff.NavigatedToChange += (_, _) => navigations++;
                diff.NavigateToNextChange(); diff.NavigateToPreviousChange();
                Check(navigations == 2, "Diff change navigation did not raise both events");
                description = "text difference presentation and next/previous change navigation";
                break;
            case JsonTreeViewer json:
                PopulateJson(json, host);
                description = "JSON parsing, generated node editor, validation, commit/cancel and serialized source";
                break;
            case JsonTreeNodePresenter:
                var owner = new JsonTreeViewer();
                ((Border)host).Child = owner;
                PopulateJson(owner, host);
                Check(Descendants<JsonTreeNodePresenter>(owner).Any(p => p.GetType() == typeof(JsonTreeNodePresenter)),
                    "JSON viewer did not generate the catalog presenter type");
                description = "real owner-generated JSON presenter with validation, commit/cancel and serialized source";
                break;
            case RazorItemsHost items:
                var rows = new ObservableCollection<TextBlock>
                {
                    new() { Text = "Catalog virtual row", Height = 24, Foreground = Brushes.White }
                };
                items.ItemsSource = rows; Layout(host);
                Check(Descendants<TextBlock>(items).Any(t => t.Text == "Catalog virtual row"),
                    "Razor item host did not present its real item");
                rows.Add(new() { Text = "Appended virtual row", Height = 24, Foreground = Brushes.White });
                Layout(host);
                Check(items.Items.Count == 2 && Descendants<TextBlock>(items).Any(t => t.Text == "Appended virtual row"),
                    "Razor item host did not observe the appended item");
                description = "typed observable item source, generated presentation and collection update";
                break;
            default:
                coverage = default; return false;
        }
        Layout(host);
        coverage = new(true, true, true, description);
        return true;
    }

    private static void PopulateJson(JsonTreeViewer viewer, FrameworkElement host)
    {
        viewer.IsEditable = true;
        var source = new TextBox { Text = "{\"count\":7,\"label\":\"Catalog JSON\"}" };
        viewer.SetBinding(JsonTreeViewer.JsonTextProperty, new Binding(nameof(TextBox.Text))
        {
            Source = source, Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        viewer.ExpandAll(); Layout(host);
        Check(viewer.ParseError.Length == 0 && viewer.RootNode?.Children.Count == 2,
            "JSON source could not be parsed into typed nodes");
        var root = viewer.RootNode!;
        var rootItem = Descendants<TreeViewItem>(viewer).Single(item => ReferenceEquals(item.Tag, root));
        Check(rootItem.IsExpanded && root.IsExpanded, "JSON expansion binding did not expose the root's children");
        rootItem.SetCurrentValue(TreeViewItem.IsExpandedProperty, false);
        Check(!root.IsExpanded, "JSON container expansion did not write back to its real node");
        root.IsExpanded = true;
        Check(rootItem.IsExpanded && BindingOperations.GetBindingExpression(rootItem, TreeViewItem.IsExpandedProperty) != null,
            "JSON expansion source notification did not retain its binding");
        Layout(host);
        var count = root.Children.Single(n => n.Key == "count");
        var presenter = FindJsonPresenter(viewer, count, "initial layout");
        var editor = (TextBox?)presenter.FindName("PART_ValueEditor")
            ?? throw new InvalidOperationException("Generated JSON presenter has no value editor");
        Check(presenter.BeginEdit(), "Generated JSON presenter did not begin editing");
        editor.SetCurrentValue(TextBox.TextProperty, "invalid");
        Check(!presenter.CommitEdit() && presenter.HasError && Convert.ToInt64(count.Value) == 7,
            "JSON numeric validation changed the committed model");
        editor.SetCurrentValue(TextBox.TextProperty, "42");
        Check(presenter.CommitEdit() && Convert.ToInt64(count.Value) == 42,
            "JSON editor did not commit the numeric value");
        Layout(host);
        Check(ReferenceEquals(viewer.RootNode, root) && ReferenceEquals(root.Children.Single(n => n.Key == "count"), count) &&
            ReferenceEquals(FindJsonPresenter(viewer, count, "after commit"), presenter),
            "JSON serialization replaced the live root, edited node or presenter");
        Check(source.Text == viewer.JsonText && BindingOperations.GetBindingExpression(viewer, JsonTreeViewer.JsonTextProperty) != null,
            "JSON editor serialization did not retain and update its two-way source binding");
        using (var serialized = JsonDocument.Parse(viewer.JsonText!))
        {
            Check(serialized.RootElement.GetProperty("count").GetInt64() == 42 &&
                serialized.RootElement.GetProperty("label").GetString() == "Catalog JSON",
                "JSON editor did not serialize the committed value and untouched sibling");
        }
        Check(presenter.BeginEdit(), "JSON edit could not restart");
        editor.SetCurrentValue(TextBox.TextProperty, "99"); presenter.CancelEdit();
        Check(Convert.ToInt64(count.Value) == 42 && !presenter.IsEditing, "JSON cancellation changed its committed value");
        Layout(host);
        Check(presenter.ValueText == "42", "JSON presenter lost its committed display");
        RequireOwnInk(presenter, "Edited JSON count presenter");
    }

    private static JsonTreeNodePresenter FindJsonPresenter(JsonTreeViewer viewer, JsonTreeNode node, string phase)
    {
        var rows = Descendants<JsonTreeNodePresenter>(viewer).ToArray();
        var matches = rows.Where(row => ReferenceEquals(row.Node, node)).ToArray();
        Check(matches.Length == 1,
            $"JSON {phase}: expected one presenter for {node.Key}; NodeTemplate={viewer.NodeTemplate != null}; " +
            $"containers=[{string.Join("; ", Descendants<TreeViewItem>(viewer).Select(item =>
                $"header={item.Header?.GetType().Name}, expanded={item.IsExpanded}, template={item.HeaderTemplate != null}, root={item.TemplateRootInternal != null}"))}]; " +
            $"presenters=[{string.Join("; ", rows.Select(row => $"node={row.Node?.Key}, context={row.DataContext?.GetType().Name}"))}]");
        return matches[0];
    }

    private static void RequireOwnInk(FrameworkElement element, string scenario)
    {
        Check(element.Visibility == Visibility.Visible && element.RenderSize.Width > 0 && element.RenderSize.Height > 0,
            scenario + " is not visible with a positive rendered size");
        if (element is Control control)
            Check(control.TemplateRootInternal != null, scenario + " has no authored template root");
        Check(NativeControlRenderingSmoke.HasInk(Capture(element)),
            scenario + " itself produced no native ink; sibling content cannot satisfy this check");
    }

    private static byte[] Capture(FrameworkElement element) => NativeControlRenderingSmoke.Capture(element,
        RenderContext.Current ?? throw new InvalidOperationException("A real native context is required"));

    private static MouseButtonEventArgs MouseButton(RoutedEvent routedEvent, Point point, MouseButtonState state) =>
        new(routedEvent, point, Jalium.UI.Input.MouseButton.Left, state, 1, state,
            MouseButtonState.Released, MouseButtonState.Released, MouseButtonState.Released, MouseButtonState.Released,
            ModifierKeys.None, 1);

    private static void Changed(byte[] before, byte[] after, string scenario) =>
        Check(NativeControlRenderingSmoke.HasInk(after) && !before.AsSpan().SequenceEqual(after),
            scenario + " did not change any native pixels");
}
