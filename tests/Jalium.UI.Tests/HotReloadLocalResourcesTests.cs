using Jalium.UI.Controls;
using Jalium.UI.Markup;
using Jalium.UI.Media;
using Xunit;

namespace Jalium.UI.Tests;

[Collection("Application")]
public class HotReloadApplicationResourceTests
{
    private sealed class ReloadableApp : Application { }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReloadRetainsTheApplicationItsThemeAndRuntimeValuesOnSuccessAndError(bool wrapped)
    {
        static void Reset()
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            typeof(Application).GetField("_current", flags)!.SetValue(null, null);
            typeof(Jalium.UI.Controls.Themes.ThemeManager).GetMethod("Reset", flags)!.Invoke(null, null);
        }
        Reset();
        try
        {
            var app = new ReloadableApp();
            var name = app.GetType().FullName!;
            var initial = app.Resources.MergedDictionaries.ToArray();
            var before = new ResourceDictionary { ["Priority"] = "fallback" };
            app.Resources.MergedDictionaries.Add(before);
            string Document(string body) => $$"""
                <Application xmlns="http://schemas.jalium.ui/2024" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" x:Class="{{name}}">
                    {{body}}
                </Application>
                """;
            string Resources(string color, bool original = false)
            {
                string entries = $"""
                    <SolidColorBrush x:Key="Dynamic" Color="{color}"/>
                    <SolidColorBrush x:Key="Override" Color="Blue"/>
                    """;
                if (original) entries += """<SolidColorBrush x:Key="Remove" Color="Red"/>""";
                if (wrapped)
                    entries = $"""
                        <ResourceDictionary>
                            <ResourceDictionary.MergedDictionaries>
                                <ResourceDictionary><SolidColorBrush x:Key="Priority" Color="{color}"/></ResourceDictionary>
                            </ResourceDictionary.MergedDictionaries>
                            {entries}
                        </ResourceDictionary>
                        """;
                return Document($"<Application.Resources>{entries}</Application.Resources>");
            }
            HotReloadPatchResult Reload(string text) => HotReloadRuntime.ApplyPatch(name, "App.jalxaml", text);
            XamlReader.LoadComponentFromString(app, Resources("Red", true));
            var replacement = new object();
            app.Resources["Override"] = replacement;
            var runtime = new ResourceDictionary { ["Extra"] = replacement };
            app.Resources.MergedDictionaries.Add(runtime);
            var border = new Border();
            border.SetResourceReference(Border.BackgroundProperty, "Dynamic");
            Assert.Equal(Colors.Red, Assert.IsType<SolidColorBrush>(border.Background).Color);
            foreach (var color in new[] { "Blue", "Red" })
            {
                var result = Reload(Resources(color));
                Assert.True(result.UpdatedElements == 1 && result.FailedElements == 0, result.Message);
                Assert.Same(app, Application.Current);
                Assert.DoesNotContain("Remove", app.Resources.Keys.Cast<object>());
                Assert.Same(replacement, app.Resources["Override"]);
                Assert.Same(replacement, app.Resources["Extra"]);
                Assert.Same(app.Resources["Dynamic"], border.Background);
                Assert.Equal(color == "Red" ? Colors.Red : Colors.Blue, Assert.IsType<SolidColorBrush>(border.Background).Color);
                Assert.Equal(initial, app.Resources.MergedDictionaries.Take(initial.Length));
                if (wrapped)
                {
                    Assert.Same(runtime, app.Resources.MergedDictionaries.Last());
                    Assert.IsType<SolidColorBrush>(app.Resources["Priority"]);
                }
            }
            var good = app.Resources;
            foreach (var invalid in new[] {
                "<invalid",
                Document("<Application.Resources><ResourceDictionary Source=\"NoSuchTheme.jalxaml\"/></Application.Resources>"),
                Document("<Application.Resources/>").Replace(name, "Wrong.Class", StringComparison.Ordinal),
                Document("<Application.StyleSheets/>"),
                Document("").Replace("<Application ", "<Application StartupUri=\"Other.jalxaml\" ", StringComparison.Ordinal)
            })
            {
                Assert.True(Reload(invalid).FailedElements > 0, invalid);
                Assert.Same(good, app.Resources);
                Assert.Same(app.Resources["Dynamic"], border.Background);
            }
            Assert.Equal(1, Reload(Document("")).UpdatedElements);
            Assert.DoesNotContain("Dynamic", app.Resources.Keys.Cast<object>());
            Assert.Same(replacement, app.Resources["Override"]);
            Assert.Equal("fallback", app.Resources["Priority"]);
            Assert.Same(runtime, app.Resources.MergedDictionaries.Last());
        }
        finally { Reset(); }
    }
}

public class HotReloadLocalResourcesTests
{
    private sealed class LivePanel : StackPanel { }

    private sealed class InitiallyStyledPanel : StackPanel { }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstReloadCanRemoveInitialKeysAndKeepsRuntimeOverrides(bool wrapped)
    {
        var live = new InitiallyStyledPanel();
        var appResource = new object();
        live.Resources["App"] = appResource;
        var entries = """
            <SolidColorBrush x:Key="Gone" Color="Red"/>
            <SolidColorBrush x:Key="ChangedByCode" Color="Blue"/>
            """;
        if (wrapped) entries = $"<ResourceDictionary>{entries}</ResourceDictionary>";
        XamlReader.LoadComponentFromString(live, $$"""
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <StackPanel.Resources>{{entries}}</StackPanel.Resources>
            </StackPanel>
            """);
        Assert.Contains("Gone", live.Resources.Keys.Cast<object>());
        var replacement = new object();
        live.Resources["ChangedByCode"] = replacement;
        var result = HotReloadRuntime.ApplyPatch(typeof(InitiallyStyledPanel).FullName!, "p.jalxaml",
            "<StackPanel xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"/>");
        Assert.True(result.FailedElements == 0, result.Message);
        Assert.DoesNotContain("Gone", live.Resources.Keys.Cast<object>());
        Assert.Same(appResource, live.Resources["App"]);
        Assert.Same(replacement, live.Resources["ChangedByCode"]);
    }

    private sealed class EventPanel : StackPanel
    {
        public string Trace = "";
        private void First(object? sender, RoutedEventArgs args) => Trace += "A";
        private void Second(object? sender, RoutedEventArgs args) => Trace += "B";
    }

    [Fact]
    public void ExistingButtonRetainsRuntimeHandlersWhenMarkupChangesOrRemovesClick()
    {
        static string Markup(string? name) => $$"""
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                <Button Name="Action" {{(name == null ? "" : $"Click=\"{name}\"")}}/>
            </StackPanel>
            """;
        var panel = new EventPanel();
        XamlReader.LoadComponentFromString(panel, Markup("First"));
        var button = Assert.IsType<Button>(panel.Children[0]);
        int runtime = 0;
        button.Click += (_, _) => runtime++;
        void Click() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        HotReloadPatchResult Reload(string? name) =>
            HotReloadRuntime.ApplyPatch(typeof(EventPanel).FullName!, "p.jalxaml", Markup(name));
        Click();
        Assert.Equal("A", panel.Trace);
        foreach (var name in new[] { "Second", "Second", "NoSuchHandler", null, "First" })
        {
            var result = Reload(name);
            Assert.True((result.FailedElements == 0) == (name != "NoSuchHandler"), result.Message);
            Assert.Same(button, panel.Children[0]);
            Click();
        }
        Assert.Equal("ABBBA", panel.Trace);
        Assert.Equal(6, runtime);
    }

    [Fact]
    public void RepeatedPatchesReplaceLocalResourcesWithoutReplacingLiveChildrenOrRuntimeKeys()
    {
        var live = new LivePanel();
        var child = new Border { Name = "Marker" };
        live.Children.Add(child);
        var runtime = new object();
        live.Resources["runtime"] = runtime;
        HotReloadRuntime.RegisterComponent(live);
        string Markup(string color) => $$"""
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <StackPanel.Resources><SolidColorBrush x:Key="Accent" Color="{{color}}"/></StackPanel.Resources>
                <Border x:Name="Marker" Background="{StaticResource Accent}"/>
            </StackPanel>
            """;
        HotReloadPatchResult Reload(string markup) => HotReloadRuntime.ApplyPatch(typeof(LivePanel).FullName!, "p.jalxaml", markup);
        foreach (var color in new[] { "Red", "Blue" })
        {
            var result = Reload(Markup(color));
            Assert.True(result.FailedElements == 0, result.Message);
            Assert.Same(child, live.Children[0]);
            Assert.Same(runtime, live.Resources["runtime"]);
            Assert.Equal(color == "Red" ? Colors.Red : Colors.Blue, Assert.IsType<SolidColorBrush>(child.Background).Color);
            Assert.Same(live.Resources["Accent"], child.Background);
        }
        Assert.NotEqual(0, Reload("<invalid").FailedElements);
        Assert.Equal(Colors.Blue, Assert.IsType<SolidColorBrush>(child.Background).Color);
        Assert.Equal(0, Reload("<StackPanel xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><Border Name=\"Marker\"/></StackPanel>").FailedElements);
        Assert.DoesNotContain("Accent", live.Resources.Keys.Cast<object>());
        Assert.Same(runtime, live.Resources["runtime"]);
    }
}
