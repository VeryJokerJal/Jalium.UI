using System.Reflection;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Themes;
using Jalium.UI.Markup;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

#pragma warning disable WPF0001

[Collection("Application")]
public class HotReloadApplicationPropertyTests : IDisposable
{
    private sealed class App : Application
    {
        public int OldCalls, NewCalls;
        private void OldHandler(object? sender, EventArgs args) => OldCalls++;
        private void NewHandler(object? sender, EventArgs args) => NewCalls++;
        public void Activate() => OnActivated(EventArgs.Empty);
    }

    private sealed class StartupContent : UserControl
    {
        public static int Created;
        public StartupContent() => Created++;
    }

    public HotReloadApplicationPropertyTests() => Reset();
    public void Dispose() => Reset();

    private static void Reset()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        typeof(Application).GetField("_current", flags)!.SetValue(null, null);
        typeof(ThemeManager).GetMethod("Reset", flags)!.Invoke(null, null);
    }

    private static string Markup(string attrs, string color = "Red") => $$"""
        <Application xmlns="http://schemas.jalium.ui/2024" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" {{attrs}}>
            <Application.Resources>
                <SolidColorBrush x:Key="Swatch" Color="{{color}}"/>
            </Application.Resources>
        </Application>
        """;

    private static HotReloadPatchResult Reload(string attrs, string color = "Red")
        => HotReloadRuntime.ApplyPatch("!one.application", "App.jalxaml", Markup(attrs, color));

    [Fact]
    public void ReplacesClasslessPropertiesAndEventsWithoutRelaunchingOrDuplicatingHandlers()
    {
        Assert.Equal("application-v1", HotReloadRuntime.ApplyPatch("!one.capabilities", "", "application-v1").Message);
        var app = new App();
        var original = new Uri("Original.jalxaml", UriKind.Relative);
        app.StartupUri = original;
        var originalTheme = app.ThemeMode;
        XamlReader.LoadComponentFromString(app, Markup("""
            StartupUri="First.jalxaml" ShutdownMode="OnExplicitShutdown" ThemeMode="Light" Activated="OldHandler"
            """));
        int manual = 0;
        app.Activated += (_, _) => manual++;
        app.Activate();
        Assert.Equal(1, app.OldCalls);
        Assert.Equal(ShutdownMode.OnExplicitShutdown, app.ShutdownMode);
        Assert.Equal(ThemeMode.Light, app.ThemeMode);
        XamlTypeRegistry.RegisterStartupUri("Runtime/Second.jalxaml", typeof(StartupContent));
        var entered = new TextBox { Text = "typed by the user" };
        var window = new Window { Content = entered };
        app.MainWindow = window;
        try
        {
            for (int i = 0; i < 2; i++)
            {
                var result = Reload("""
                    StartupUri="Runtime/Second.jalxaml" ShutdownMode="OnMainWindowClose" ThemeMode="Dark" Activated="NewHandler"
                    """, "Blue");
                Assert.True(result.UpdatedElements == 1 && result.FailedElements == 0, result.Message);
                Assert.Equal("Runtime/Second.jalxaml", app.StartupUri?.OriginalString);
                Assert.Equal(ShutdownMode.OnMainWindowClose, app.ShutdownMode);
                Assert.Equal(ThemeMode.Dark, app.ThemeMode);
                Assert.Equal(ThemeVariant.Dark, ThemeManager.CurrentTheme);
                Assert.Equal(Colors.Blue, Assert.IsType<SolidColorBrush>(app.Resources["Swatch"]).Color);
                Assert.Same(window, app.MainWindow);
                Assert.Equal(0, StartupContent.Created);
                Assert.Same(entered, window.Content);
                Assert.Equal("typed by the user", entered.Text);
                app.Activate();
                Assert.Equal(1, app.OldCalls);
                Assert.Equal(i + 1, app.NewCalls);
            }

            app.ShutdownMode = ShutdownMode.OnExplicitShutdown; // programmatic override
            Assert.Equal(0, Reload("").FailedElements);
            Assert.Equal(ShutdownMode.OnExplicitShutdown, app.ShutdownMode);
            Assert.Equal(originalTheme, app.ThemeMode);
            Assert.Same(original, app.StartupUri);
            app.Activate();
            Assert.Equal(2, app.NewCalls);
            Assert.Equal(4, manual);
            var withClass = $"""x:Class="{typeof(App).FullName}" ThemeMode="System" """;
            var updated = HotReloadRuntime.ApplyPatch(typeof(App).FullName!, "App.jalxaml", Markup(withClass));
            Assert.Equal(0, updated.FailedElements);
            Assert.Equal(ThemeMode.System, app.ThemeMode);
        }
        finally
        {
            app.MainWindow = null;
            window.Content = null;
        }
    }

    [Fact]
    public void ValidationAndNotificationFailuresLeaveDeclaredAndRuntimeStateIntact()
    {
        var app = new App();
        XamlReader.LoadComponentFromString(app, Markup("""ThemeMode="Light" Activated="OldHandler" """));
        var resources = app.Resources;
        var oldVariant = ThemeManager.CurrentTheme;
        var original = app.StartupUri;
        int manual = 0;
        app.Activated += (_, _) => manual++;
        void Unchanged()
        {
            Assert.Same(resources, app.Resources);
            Assert.Equal(ThemeMode.Light, app.ThemeMode);
            Assert.Equal(oldVariant, ThemeManager.CurrentTheme);
            Assert.Equal(ShutdownMode.OnLastWindowClose, app.ShutdownMode);
            Assert.Same(original, app.StartupUri);
            Assert.Equal(Colors.Red, Assert.IsType<SolidColorBrush>(app.Resources["Swatch"]).Color);
            app.Activate();
            Assert.Equal(manual, app.OldCalls);
            Assert.Equal(0, app.NewCalls);
        }
        foreach (var invalid in new[]
        {
            "StartupUri=\"Unknown.jalxaml\"", "ThemeMode=\"Hue\"", "Activated=\"MissingMethod\"",
            "ShutdownMode=\"3\"", "ShutdownMode=\"OnLastWindowClose, OnMainWindowClose\"",
            "ShutdownMode=\"Soon\"", "StartupUri=\"https://example.invalid/Main.jalxaml\"",
            "x:Class=\"Other.App\"", "Unknown=\"true\""
        })
        {
            Assert.Equal(1, Reload(invalid, "Green").FailedElements);
            Unchanged();
        }

        bool first = true;
        app.ResourcesChanged += (_, _) =>
        {
            if (!first) return;
            first = false;
            throw new InvalidOperationException("Simulated notification failure");
        };
        const string settings = """Activated="NewHandler" ThemeMode="Dark" ShutdownMode="OnMainWindowClose" """;
        var failure = Reload(settings, "Blue");
        Assert.Contains("Simulated notification failure", failure.Message);
        Assert.Equal(1, failure.FailedElements);
        Unchanged();
        Assert.Equal(0, Reload(settings, "Blue").FailedElements);
        app.Activate();
        Assert.Equal(1, app.NewCalls);
        Assert.Equal(ThemeMode.Dark, app.ThemeMode);
    }
}

#pragma warning restore WPF0001
