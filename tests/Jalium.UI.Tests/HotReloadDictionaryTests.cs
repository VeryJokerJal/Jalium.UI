using Jalium.UI.Controls;
using Jalium.UI.Markup;
using Jalium.UI.Media;
using Xunit;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class HotReloadDictionaryTests
{
    private static string Dictionary(string entries) => $$"""
        <ResourceDictionary xmlns="http://schemas.jalium.ui/2024" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            {{entries}}
        </ResourceDictionary>
        """;

    private static string Brush(string value, string key = "Accent") => $"<SolidColorBrush x:Key=\"{key}\" Color=\"{value}\"/>";

    private static StackPanel Panel(string uri, bool wrapper)
    {
        var source = $"<ResourceDictionary Source=\"{uri}\"/>";
        var resources = wrapper ? source :
            "<ResourceDictionary><ResourceDictionary.MergedDictionaries>" + source +
            "</ResourceDictionary.MergedDictionaries></ResourceDictionary>";
        return (StackPanel)XamlReader.Parse($$"""
            <StackPanel xmlns="http://schemas.jalium.ui/2024" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <StackPanel.Resources>{{resources}}</StackPanel.Resources>
                <Border Background="{DynamicResource Accent}" />
                <Border Background="{StaticResource Accent}" />
                <TextBox Text="initial" />
            </StackPanel>
            """);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SourcePatchUpdatesAllInstancesPreservesLocalValuesAndRollsBack(bool wrapper)
    {
        var assembly = "Reload" + Guid.NewGuid().ToString("N");
        var id = assembly + "/Themes/Palette.jalxaml";
        var original = ResourceDictionary.SourceLoader;
        try
        {
            ResourceDictionary.SourceLoader = (_, uri, _) => uri.AbsolutePath.EndsWith("/Palette.jalxaml", StringComparison.Ordinal)
                ? (ResourceDictionary)XamlReader.Parse(Dictionary(Brush("Red") + Brush("Blue", "Old") + Brush("Red", "Override")))
                : null;
            var patch = "!one.dictionary:" + id;
            var path = Path.Combine(Path.GetTempPath(), "Project", "Themes", "Palette.jalxaml");
            var uri = "resource:///" + id;
            var first = Panel(uri, wrapper);
            var second = Panel(uri, wrapper);
            var unrelated = Panel("resource:///Other" + id, wrapper);
            var target = wrapper ? first.Resources : first.Resources.MergedDictionaries.Single();
            var input = (TextBox)first.Children[2];
            input.Text = "keep editing";
            var selected = new SolidColorBrush(Colors.Green);
            ((Border)second.Children[1]).Background = selected;
            var runtimeOnly = new object();
            target["Extra"] = runtimeOnly;
            target["Override"] = selected;
            var before = new ResourceDictionary { ["Kept"] = 9 };
            target.MergedDictionaries.Insert(0, before);
            var update = Dictionary(Brush("Blue") + Brush("Blue", "Override") + Brush("Green", "Added"));
            var seen = 0;
            target.Changed += (_, _) => seen++;
            var result = HotReloadRuntime.ApplyPatch(patch, path, update);
            Assert.True(result.FailedElements == 0 && result.UpdatedElements == 2, result.Message);
            Assert.Same(target, wrapper ? first.Resources : first.Resources.MergedDictionaries.Single());
            Assert.Equal(1, seen);
            Assert.Same(runtimeOnly, target["Extra"]);
            Assert.Same(selected, target["Override"]);
            Assert.Same(before, target.MergedDictionaries.First());
            Assert.Equal(9, target["Kept"]);
            Assert.False(target.Contains("Old"));
            Assert.True(target.Contains("Added"));
            Assert.Equal(Colors.Blue, Assert.IsType<SolidColorBrush>(target["Accent"]).Color);
            Assert.Same(target["Accent"], ((Border)first.Children[0]).Background);
            Assert.Same(target["Accent"], ((Border)first.Children[1]).Background);
            Assert.Same(selected, ((Border)second.Children[1]).Background);
            Assert.Equal(Colors.Red, Assert.IsType<SolidColorBrush>(((Border)unrelated.Children[1]).Background).Color);
            Assert.Same(input, first.Children[2]);
            Assert.Equal("keep editing", input.Text);

            var good = target["Accent"];
            foreach (var invalid in new[] { "<invalid", "<Grid/>", Dictionary("<ResourceDictionary.MergedDictionaries>" +
                "<ResourceDictionary Source=\"Missing.jalxaml\"/></ResourceDictionary.MergedDictionaries>"),
                Dictionary("<ResourceDictionary.MergedDictionaries><ResourceDictionary Source=\"Palette.jalxaml\"/>" +
                    "</ResourceDictionary.MergedDictionaries>") })
            {
                Assert.True(HotReloadRuntime.ApplyPatch(patch, path, invalid).FailedElements > 0, invalid);
                Assert.Same(good, target["Accent"]);
                Assert.Same(good, ((Border)first.Children[1]).Background);
            }
            var future = Panel(uri, wrapper);
            Assert.Equal(Colors.Blue, Assert.IsType<SolidColorBrush>(((Border)future.Children[0]).Background).Color);
            Assert.Equal(3, HotReloadRuntime.ApplyPatch(patch, path, Dictionary("")).UpdatedElements);
            Assert.False(target.Contains("Accent"));
            Assert.Equal(3, HotReloadRuntime.ApplyPatch(patch, path, Dictionary(Brush("Green"))).UpdatedElements);
            Assert.Equal(Colors.Green, Assert.IsType<SolidColorBrush>(((Border)first.Children[1]).Background).Color);
            Assert.Equal(Colors.Green, Assert.IsType<SolidColorBrush>(((Border)future.Children[0]).Background).Color);
            Assert.Same(selected, ((Border)second.Children[1]).Background);
        }
        finally { ResourceDictionary.SourceLoader = original; }
    }
}
