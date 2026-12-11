using System.Collections;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Editor.LanguageServer.Client;
using Jalium.UI.Controls.Editor.LanguageServer.Protocol;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Data;
using Jalium.UI.Input;
using static ControlAotSmoke;

internal static class ControlInteractionAotSmoke
{
    internal static void Run()
    {
        BindingAndEditing();
        SelectionAndCommands();
        ClipboardJson();
        LanguageServerJson();
        Console.WriteLine("Control interaction smoke passed (binding, editing, selection, commands, clipboard, LSP)");
    }

    private static void BindingAndEditing()
    {
        var source = new AccessorSource();
        PropertyAccessorRegistry.Register(typeof(AccessorSource), "Alias", o => ((AccessorSource)o).Value);
        PropertyAccessorRegistry.RegisterSetter(typeof(AccessorSource), "Alias", typeof(int),
            (o, value) => ((AccessorSource)o).Value = (int)value!);
        var input = new TextBox();
        input.SetBinding(TextBox.TextProperty, new Binding("Alias")
        {
            Source = source, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        Layout(input);
        Check(input.Text == "7", "Registered accessor did not populate TextBox");
        input.SetCurrentValue(TextBox.TextProperty, "42");
        Check(source.Value == 42, "Registered setter did not receive converted TextBox value");

        AotTypeRegistry.Register<Row>();
        var item = new Row();
        var collection = new ListCollectionView(new ArrayList { item });
        var property = collection.ItemProperties!.Single(p => p.Name == nameof(Row.Name));
        Check(property.Descriptor is PropertyDescriptor descriptor && Equals(descriptor.GetValue(item), "Initial"),
            "Collection view property metadata failed");
        ((PropertyDescriptor)property.Descriptor!).SetValue(item, "Descriptor");
        Check(item.Name == "Descriptor", "Collection view descriptor did not edit source");

        var grid = new DataGrid { AutoGenerateColumns = false, ItemsSource = new[] { item } };
        var column = new DataGridTextColumn { Header = "Name", Binding = new Binding(nameof(Row.Name)) };
        grid.Columns.Add(column);
        Layout(grid);
        Check(Descendants<TextBlock>(grid).Any(t => t.Text == "Descriptor"), "DataGrid cell did not render");
        grid.SelectedIndex = 0;
        grid.CurrentCell = new DataGridCellInfo(item, column);
        Check(grid.BeginEdit(), "DataGrid failed to begin edit");
        var cell = Descendants<DataGridCell>(grid).Single(c => c.IsEditing);
        ((TextBox)cell.Content!).SetCurrentValue(TextBox.TextProperty, "Updated");
        Check(grid.CommitEdit() && item.Name == "Updated", "DataGrid did not commit cell edit");
        Console.WriteLine("INTERACTION PASS registered two-way binding, collection metadata, DataGrid edit");
    }

    private static void SelectionAndCommands()
    {
        int clicks = 0;
        var button = new Button { Content = "Run", Command = new RelayCommand(() => clicks++) };
        Layout(button);
        button.PerformClick();
        Check(clicks == 1, "Button command failed");
        var checkBox = new CheckBox { Content = "Toggle" };
        Layout(checkBox);
        checkBox.PerformClick();
        Check(checkBox.IsChecked == true, "CheckBox click failed");

        var list = new ListBox { ItemsSource = new[] { "First", "Second" } };
        Layout(list);
        list.SelectedIndex = 1;
        Check(Equals(list.SelectedItem, "Second"), "ListBox selection failed");
        var combo = new ComboBox { ItemsSource = new[] { "First", "Second" } };
        Layout(combo);
        combo.SelectedIndex = 1;
        Check(Equals(combo.SelectedItem, "Second"), "ComboBox selection failed");

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "One", Content = "First page" });
        tabs.Items.Add(new TabItem { Header = "Two", Content = "Second page" });
        Layout(tabs);
        tabs.SelectedIndex = 1;
        Layout(tabs);
        Check(Equals(tabs.SelectedContent, "Second page"), "TabControl selection failed");
        var slider = new Slider { Minimum = 0, Maximum = 10, Value = 4 };
        Layout(slider);
        slider.Value = 8;
        Check(slider.Value == 8, "Slider value failed");
        Console.WriteLine("INTERACTION PASS Button, CheckBox, ListBox, ComboBox, TabControl, Slider");
    }

    private static void ClipboardJson()
    {
        var data = new DataObject();
        var payload = new ClipboardPayload("Native", 7);
        var info = SmokeJsonContext.Default.ClipboardPayload;
        const string format = "application/x-jalium-smoke";
        data.SetDataAsJson(format, payload, info);
        var representations = ClipboardPlatform.BuildCrossPlatformRepresentations(data);
        Check(representations.TryGetValue(format, out var bytes) &&
              bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(payload, info)),
            "Clipboard transport lost source-generated JSON bytes");
        Check(JsonSerializer.Deserialize(bytes!, info) == payload, "Clipboard JSON round trip failed");
        Console.WriteLine("INTERACTION PASS clipboard serialization and native transport payload");
    }

    private static void LanguageServerJson()
    {
        var options = LspJson.CreateOptions(null);
        var request = new RequestMessage
        {
            Id = 17L, Method = "initialize",
            Params = LspJson.Serialize(new InitializeParams(), options)
        };
        using var doc = JsonDocument.Parse(LspJson.SerializeBytes(request, options));
        Check(doc.RootElement.GetProperty("id").GetInt64() == 17 &&
              doc.RootElement.GetProperty("method").GetString() == "initialize", "LSP request serialization failed");
        using var response = JsonDocument.Parse("""[{"label":"Completion","detail":"Native AOT"}]""");
        Check(LspJson.Deserialize<CompletionItem[]>(response.RootElement, options)?[0].Label == "Completion",
            "LSP completion response deserialization failed");
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        var connection = new JsonRpcConnection(input, output);
        try
        {
            connection.SendNotificationAsync("initialized", new InitializeParams()).GetAwaiter().GetResult();
            var frame = Encoding.UTF8.GetString(output.ToArray());
            Check(frame.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                frame.Contains("\"method\":\"initialized\"", StringComparison.Ordinal), "LSP transport framing failed");
        }
        finally
        {
            connection.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        Console.WriteLine("INTERACTION PASS LSP generated metadata and JSON-RPC framing");
    }

    private sealed class AccessorSource
    {
        internal int Value = 7;
    }

    private sealed class Row
    {
        public string Name { get; set; } = "Initial";
    }
}

internal sealed record ClipboardPayload(string Name, int Count);

[JsonSerializable(typeof(ClipboardPayload))]
internal partial class SmokeJsonContext : JsonSerializerContext;
