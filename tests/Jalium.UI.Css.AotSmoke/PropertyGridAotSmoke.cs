using System.ComponentModel;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using static ControlAotSmoke;

internal static class PropertyGridAotSmoke
{
    internal static void Run(RenderContext context)
    {
        AotTypeRegistry.Register<Model>();
        AotTypeRegistry.Register<ChildModel>();
        AotTypeRegistry.Register<Choice>();
        var model = new Model();
        var grid = new PropertyGrid { SelectedObject = model, SortMode = PropertyGridSortMode.Alphabetical };
        Layout(grid);
        var count = Editor(grid, nameof(Model.Count));
        var input = (TextBox)count.FindName("PART_TextBox")!;
        var row = Descendants<PropertyGridRow>(grid).Single(r => r.Property?.Name == nameof(Model.Count));
        var name = (TextBlock)row.FindName("PART_Name")!;
        Check(name.Text == "Count" && NativeControlRenderingSmoke.HasInk(
            NativeControlRenderingSmoke.Capture(name, context, 180, 60)), "PropertyGrid name glyphs were not rendered by the native backend");
        Check(NativeControlRenderingSmoke.HasInk(NativeControlRenderingSmoke.Capture(grid, context)),
            "PropertyGrid native surface is empty");

        model.Count = 12;
        Layout(grid);
        Check(ReferenceEquals(count, Editor(grid, nameof(Model.Count))) && input.Text == "12",
            "PropertyGrid source notification did not update the existing editor");
        int changes = 0;
        grid.PropertyValueChanged += (_, _) => changes++;
        Check(count.BeginEdit(), "PropertyGrid numeric editor did not begin editing");
        input.SetCurrentValue(TextBox.TextProperty, "invalid");
        Key(input, Jalium.UI.Input.Key.Enter);
        Check(count.HasError && count.IsEditing && model.Count == 12 && changes == 0,
            "Invalid PropertyGrid edit changed its source or lost validation state");
        input.SetCurrentValue(TextBox.TextProperty, "42");
        Key(input, Jalium.UI.Input.Key.Enter);
        Check(model.Count == 42 && !count.HasError && !count.IsEditing && changes == 1,
            "PropertyGrid Enter did not commit exactly once");
        Check(count.BeginEdit(), "PropertyGrid edit could not restart");
        input.SetCurrentValue(TextBox.TextProperty, "99");
        Key(input, Jalium.UI.Input.Key.Escape);
        Check(model.Count == 42 && input.Text == "42" && !count.IsEditing,
            "PropertyGrid Escape did not restore the committed value");

        var flag = (CheckBox)Editor(grid, nameof(Model.Enabled)).FindName("PART_ValueControl")!;
        Check(flag.IsThreeState, "Nullable PropertyGrid boolean lost its third state");
        flag.PerformClick();
        Check(model.Enabled == true, "PropertyGrid CheckBox interaction did not update the source");
        flag.SetCurrentValue(ToggleButton.IsCheckedProperty, null);
        Check(model.Enabled == null, "PropertyGrid nullable boolean did not clear");
        var enumeration = Editor(grid, nameof(Model.Mode));
        var combo = (ComboBox)enumeration.FindName("PART_ValueControl")!;
        combo.SelectedItem = enumeration.EnumOptions.Single(option => Equals(option.Value, Choice.Second));
        Check(model.Mode == Choice.Second, "PropertyGrid enum selection did not update the source");
        combo.SelectedItem = enumeration.EnumOptions.Single(option => option.Value == null);
        Check(model.Mode == null, "PropertyGrid nullable enum did not clear");
        var color = (ColorPicker)Editor(grid, nameof(Model.Tint)).FindName("PART_ValueControl")!;
        color.SetCurrentValue(ColorPicker.ColorProperty, Colors.Red);
        Check(model.Tint == Colors.Red, "PropertyGrid color editor did not update the source");

        var nested = Editor(grid, nameof(Model.Child));
        Check(nested.EditorKind == PropertyGridEditorKind.Expandable, "PropertyGrid child object is not expandable");
        ((Expander)nested.FindName("PART_Expander")!).SetCurrentValue(Expander.IsExpandedProperty, true);
        Layout(grid);
        var child = Descendants<PropertyGridEditor>(nested).Single(e => e.Property?.Name == nameof(ChildModel.Value));
        Check(child.BeginEdit(), "Nested PropertyGrid editor did not activate");
        ((TextBox)child.FindName("PART_TextBox")!).SetCurrentValue(TextBox.TextProperty, "Nested update");
        Check(child.CommitEdit() && model.Child.Value == "Nested update", "Nested PropertyGrid edit did not reach the source");
        Check(!Editor(grid, nameof(Model.ReadOnly)).BeginEdit(), "Read-only PropertyGrid property accepted an edit");
        grid.IsReadOnly = true;
        Check(!count.BeginEdit(), "Read-only PropertyGrid owner accepted an edit");
        NativeControlRenderingSmoke.Capture(grid, context);
        grid.IsReadOnly = false;
        Check(count.BeginEdit(), "PropertyGrid editor did not reactivate after removing the read-only override");
        var changesBeforeRetirement = changes;
        grid.SelectedObject = null;
        Layout(grid);
        Check(grid.IsEmpty && !count.BeginEdit(), "Retired PropertyGrid editor remained attached to its old source");
        input.SetCurrentValue(TextBox.TextProperty, "81");
        Key(input, Jalium.UI.Input.Key.Enter);
        Check(model.Count == 42 && changes == changesBeforeRetirement,
            "A retired PropertyGrid editor committed a stale value to its former source");
        Console.WriteLine("INTERACTION PASS PropertyGrid native glyphs, source notifications, Enter/Escape, validation, nullable boolean/enum, color, nested editing, read-only and retirement");
    }

    private static PropertyGridEditor Editor(PropertyGrid grid, string property) =>
        Descendants<PropertyGridRow>(grid).Single(row => row.Property?.Name == property).FindName("PART_Editor") as PropertyGridEditor
        ?? throw new InvalidOperationException($"PropertyGrid editor missing: {property}");

    private static void Key(UIElement target, Key key) =>
        target.RaiseEvent(new KeyEventArgs(UIElement.KeyDownEvent, key, ModifierKeys.None, true, false, Environment.TickCount) { Source = target });

    private enum Choice { First, Second }

    private sealed class Model : INotifyPropertyChanged
    {
        private int _count = 7;
        public int Count
        {
            get => _count;
            set { _count = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count))); }
        }
        public bool? Enabled { get; set; } = false;
        public Choice? Mode { get; set; } = Choice.First;
        public Color Tint { get; set; } = Colors.Green;
        public ChildModel Child { get; set; } = new();
        public string ReadOnly => "Fixed";
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class ChildModel
    {
        public string Value { get; set; } = "Initial";
    }
}
