using System.ComponentModel;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Charts;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Media;

internal static class ControlAotSmoke
{
    public static void Run()
    {
        using var nativeContext = new Jalium.UI.Interop.RenderContext(Jalium.UI.Interop.RenderBackend.Software);
        // Preserve only the application model. Framework models must be rooted
        // by their own templates, not by references in this test.
        AotTypeRegistry.Register<PropertyModel>();
        var model = new PropertyModel();
        var grid = new PropertyGrid { SelectedObject = model };
        Layout(grid);
        var category = FindCategory(grid);
        Check(category.IsExpanded, "PropertyGrid category is not expanded");
        var row = Descendants<PropertyGridRow>(grid).Single(r => r.Property?.Name == "Count");
        Check(row.FindName("PART_Name") is TextBlock { Text: "Count" }, "PropertyGrid property name is missing");
        var editor = (PropertyGridEditor)row.FindName("PART_Editor")!;
        var input = (TextBox)editor.FindName("PART_TextBox")!;
        Check(input.Text == "7", "PropertyGrid value is missing");
        Check(editor.BeginEdit(), "PropertyGrid editor could not begin editing");
        input.Text = "42";
        Check(editor.CommitEdit() && model.Count == 42, "PropertyGrid edit did not reach the source");
        category.SetCurrentValue(Expander.IsExpandedProperty, false);
        grid.SortMode = PropertyGridSortMode.Alphabetical;
        Layout(grid);
        Check(Descendants<PropertyGridRow>(grid).Count() == 2, "PropertyGrid alphabetical rows are missing");
        grid.SortMode = PropertyGridSortMode.Categorized;
        Layout(grid);
        Check(!FindCategory(grid).IsExpanded, "PropertyGrid category expansion did not survive a two-way binding");
        FindCategory(grid).SetCurrentValue(Expander.IsExpandedProperty, true);
        grid.SearchText = "Count";
        Layout(grid);
        Check(Descendants<PropertyGridRow>(grid).Count() == 1, "PropertyGrid search did not filter the visible rows");

        var date = new DateTime(2026, 7, 15);
        var calendar = new Calendar { DisplayDate = date };
        Layout(calendar);
        var day = Descendants<CalendarDayButton>(calendar).Single(b => b.Date == date);
        Check(Equals(day.Content, "15") && ReferenceEquals(day.Owner, calendar), "Calendar date binding failed");
        day.PerformClick();
        Check(calendar.SelectedDate == date && day.IsSelected, "Calendar date command failed");

        var legendItem = new ChartLegendItem { Label = "Revenue", Brush = Brushes.Red };
        var legend = new ChartLegend { Items = new[] { legendItem } };
        Layout(legend);
        Check(Descendants<TextBlock>(legend).Any(t => t.Text == "Revenue"), "Chart legend label is missing");
        legendItem.Label = "Sales";
        Layout(legend);
        Check(Descendants<TextBlock>(legend).Any(t => t.Text == "Sales"), "Chart legend did not update");

        bool accepted = false;
        var completion = new EditorCompletionList
        {
            ItemsSource = new[] { new EditorCompletionRow("Complete", "detail", "K", new RelayCommand(() => accepted = true)) }
        };
        Layout(completion);
        Check(Descendants<TextBlock>(completion).Any(t => t.Text == "Complete"), "Editor completion label is missing");
        var commandButton = Descendants<Button>(completion).Single(b => b.Command is not null);
        commandButton.PerformClick();
        Check(accepted, "Editor completion command is missing");

        var hint = new EditorTextHint { Segments = new[] { new EditorSignatureSegment("parameter", true) } };
        Layout(hint);
        Check(Descendants<TextBlock>(hint).Any(t => t.Text == "parameter"), "Editor signature text is missing");

        var dock = new DockIndicatorVisual { ShowCenterCross = true };
        Layout(dock);
        Check(Descendants<Jalium.UI.Shapes.Rectangle>(dock).Any(r => r.Name == "IconFill" && r.Width > 0 && r.Height > 0),
            "Dock indicator lost its nested bounds bindings");

        PropertyGridAotSmoke.Run(nativeContext);
        ControlInteractionAotSmoke.Run();
        ControlCatalogAotSmoke.Run(nativeContext);
        Console.WriteLine("Controls NativeAOT smoke passed");
    }

    private static Expander FindCategory(PropertyGrid grid) =>
        Descendants<Expander>(grid).Single(e => Equals(e.Header, "General"));

    internal static void Layout(FrameworkElement control)
    {
        control.Measure(new Size(600, 700));
        control.Arrange(new Rect(0, 0, 600, 700));
        control.UpdateLayout();
    }

    internal static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i)!;
            if (child is T target) yield return target;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    internal static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class PropertyModel
    {
        [Category("General")]
        public int Count { get; set; } = 7;

        [Category("General")]
        public string Label { get; set; } = "Initial";
    }
}
