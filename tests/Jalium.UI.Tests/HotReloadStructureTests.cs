using Jalium.UI.Controls;
using Jalium.UI.Markup;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

[Collection("Application")]
public class HotReloadStructureTests
{
    private sealed class EditingPanel : StackPanel
    {
        // The generator creates fields matching x:Name. These are populated by the loader.
        public TextBox? Entry = null;
        public FrameworkElement? Output = null;
        public Button? Confirm = null;
        public TextBox? Renamed = null;
        public int Calls;
        private void Clicked(object? sender, RoutedEventArgs args) => Calls++;
    }

    private static string Root(string body) => $$"""
        <StackPanel xmlns="http://schemas.jalium.ui/2024" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            {{body}}
        </StackPanel>
        """;

    private static HotReloadPatchResult Patch<T>(string source)
        => HotReloadRuntime.ApplyPatch(typeof(T).FullName!, "Views/Page.jalxaml", source);

    [Fact]
    public void InsertMoveRenameAndDeletePreserveFieldsHandlersAndUnchangedUserInput()
    {
        const string input = """<TextBox x:Name="Entry" Text="start" />""";
        var first = new EditingPanel();
        var second = new EditingPanel();
        string initial = Root("""
            <TextBox x:Name="Entry" Text="start" Width="125" />
            <TextBlock x:Name="Output" Text="old" />
            """);
        XamlReader.LoadComponentFromString(first, initial);
        XamlReader.LoadComponentFromString(second, initial);
        var original = first.Entry!;
        var oldOutput = first.Output;
        original.Text = "unsaved";
        second.Entry!.Text = "different";
        var manual = new Border();
        first.RegisterName("Manual", manual);
        void Apply(string xml)
        {
            var result = Patch<EditingPanel>(Root(xml));
            Assert.True(result.FailedElements == 0 && result.UpdatedElements >= 2, result.Message);
            Assert.Same(manual, first.FindName("Manual"));
        }

        Apply("""<TextBox x:Name="Other" Text="new"/><TextBlock x:Name="Output" Text="changed"/>""" + input);
        Assert.Same(oldOutput, first.Output);
        Assert.Same(original, first.FindName("Entry"));
        Assert.Same(first.Children[0], first.FindName("Other"));
        Assert.Same(original, first.Children[2]);
        Assert.Equal("unsaved", original.Text);
        Assert.Same(DependencyProperty.UnsetValue, original.ReadLocalValue(FrameworkElement.WidthProperty));

        Apply($$"""
            <Border x:Name="Shell">{{input}}</Border>
            <Button x:Name="Confirm" Click="Clicked" Content="submit"/>
            <Border x:Name="Output"/>
            """);
        Assert.Same(original, Assert.IsType<Border>(first.Children[0]).Child);
        Assert.Same(original, first.Entry);
        Assert.Same(original, first.FindName("Entry"));
        Assert.Equal("unsaved", first.Entry!.Text);
        Assert.Equal("different", second.Entry!.Text);
        Assert.NotSame(first.Entry, second.Entry);
        Assert.IsType<Border>(first.Output);
        Assert.Same(first.Output, first.FindName("Output"));
        Assert.NotSame(first.Output, second.Output);
        Assert.Null(first.FindName("Other"));
        Assert.Same(first.Children[1], first.Confirm);
        Assert.NotSame(second.Confirm, first.Confirm);
        first.Confirm!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, first.Confirm));
        Assert.Equal(1, first.Calls);
        Assert.Equal(0, second.Calls);

        Apply("""<TextBox x:Name="Entry" Text="changed by the developer" />""");
        Assert.Same(original, first.Entry);
        Assert.Equal("changed by the developer", original.Text);
        Assert.Null(first.Output);
        Assert.Null(first.Confirm);
        Assert.Null(first.FindName("Shell"));
        Apply("""<TextBox x:Name="Renamed" Text="renamed"/>""");
        Assert.Null(first.Entry);
        Assert.Null(first.FindName("Entry"));
        Assert.Same(first.Children[0], first.Renamed);
        Assert.Same(first.Renamed, first.FindName("Renamed"));
        Apply("");
        Assert.Null(first.Renamed);
        Assert.Null(first.FindName("Renamed"));
        Assert.Empty(first.Children);
    }

    private sealed class SplitPanel : StackPanel { }

    [Fact]
    public void RejectedDocumentAndRuntimeNameCollisionLeaveAllWindowsUntouched()
    {
        var left = new SplitPanel();
        var right = new SplitPanel();
        var initial = Root("""<TextBox x:Name="Input" Text="before"/>""");
        XamlReader.LoadComponentFromString(left, initial);
        XamlReader.LoadComponentFromString(right, initial);
        var manual = new Button();
        right.RegisterName("Other", manual);
        foreach (var bad in new[]
        {
            Root("""<TextBox x:Name="Input" Text="after"/><Button x:Name="Other"/>"""),
            initial.Replace("</StackPanel>", "", StringComparison.Ordinal),
            initial.Replace("<StackPanel ", "<StackPanel x:Class=\"Wrong.Panel\" ", StringComparison.Ordinal),
            Root("""<Button Click="Missing"/>"""), initial + initial
        })
        {
            Assert.Equal(1, Patch<SplitPanel>(bad).FailedElements);
            Assert.Equal("before", Assert.IsType<TextBox>(Assert.Single(left.Children)).Text);
            Assert.Same(left.Children[0], left.FindName("Input"));
            Assert.Same(manual, right.FindName("Other"));
        }
    }

    private sealed class ThemedPanel : StackPanel { }

    [Fact]
    public void ResourcePatchStillTracksOriginalBaseAndStaticUsersAfterViewReload()
    {
        var loader = ResourceDictionary.SourceLoader;
        var assembly = typeof(ThemedPanel).Assembly;
        var folder = "Views" + Guid.NewGuid().ToString("N");
        var name = $"{assembly.GetName().Name}/{folder}/Paint.jalxaml";
        var url = new Uri("resource:///" + name);
        var route = "!one.dictionary:" + name;
        var document = Root("""
            <StackPanel.Resources><ResourceDictionary Source="Paint.jalxaml"/></StackPanel.Resources>
            <Border x:Name="Static" Background="{StaticResource Ink}"/>
            <Border Background="{DynamicResource Ink}"/>
            """);
        static string Paint(string color) => $$"""
            <ResourceDictionary xmlns="http://schemas.jalium.ui/2024" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <SolidColorBrush x:Key="Ink" Color="{{color}}"/>
            </ResourceDictionary>
            """;
        try
        {
            ResourceDictionary.SourceLoader = (_, uri, _) => uri == url ? (ResourceDictionary)XamlReader.Parse(Paint("Red")) : null;
            var live = new ThemedPanel();
            XamlReader.LoadComponentFromString(live, document, new Uri(url, "Page.jalxaml"), assembly);
            var marker = live.Children[0];
            void Update(string name, Color expected)
            {
                var result = HotReloadRuntime.ApplyPatch(route, "Paint.jalxaml", Paint(name));
                Assert.True(result.UpdatedElements == 1 && result.FailedElements == 0, result.Message + result.UpdatedElements);
                Assert.Same(marker, live.FindName("Static"));
                Assert.All(live.Children.Cast<Border>(), border =>
                    Assert.Equal(expected, Assert.IsType<SolidColorBrush>(border.Background).Color));
            }
            Update("Blue", Colors.Blue);
            var view = Patch<ThemedPanel>(document);
            Assert.True(view.FailedElements == 0, view.Message);
            Assert.Same(marker, live.Children[0]);
            Assert.Equal(Colors.Blue, Assert.IsType<SolidColorBrush>(((Border)marker).Background).Color);
            Update("Green", Colors.Green);
            Update("Red", Colors.Red);
        }
        finally { ResourceDictionary.SourceLoader = loader; }
    }
}
