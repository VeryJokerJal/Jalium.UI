using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Jalium.UI.Controls.Themes;
using Jalium.UI.Data;

namespace Jalium.UI.Markup;

#pragma warning disable WPF0001 // ThemeMode is part of the experimental Application surface.

public static partial class HotReloadRuntime
{
    // Keep the value from before a property first appeared in markup. Deleting an
    // attribute then restores that value, unless the program has replaced it since.
    private sealed record Setting<T>(T Original, T Declared);
    private sealed class AppSettings
    {
        internal Setting<Uri?>? Startup;
        internal Setting<ShutdownMode>? Shutdown;
        internal Setting<ThemeMode>? Theme;
    }

    private static readonly ConditionalWeakTable<Application, AppSettings> ApplicationDeclarations = new();

    internal static void BeforeApplicationAttribute(Application app, string name)
    {
        var settings = ApplicationDeclarations.GetOrCreateValue(app);
        switch (name)
        {
            case nameof(Application.StartupUri): settings.Startup ??= new(app.StartupUri, app.StartupUri); break;
            case nameof(Application.ShutdownMode): settings.Shutdown ??= new(app.ShutdownMode, app.ShutdownMode); break;
            case nameof(Application.ThemeMode): settings.Theme ??= new(app.ThemeMode, app.ThemeMode); break;
        }
    }

    private static void FinishApplicationLoad(Application app)
    {
        if (!ApplicationDeclarations.TryGetValue(app, out var settings)) return;
        if (settings.Startup != null) settings.Startup = settings.Startup with { Declared = app.StartupUri };
        if (settings.Shutdown != null) settings.Shutdown = settings.Shutdown with { Declared = app.ShutdownMode };
        if (settings.Theme != null) settings.Theme = settings.Theme with { Declared = app.ThemeMode };
    }

    [RequiresUnreferencedCode("Finds application event handlers and registered startup components.")]
    private static (AppSettings Settings, List<MarkupEvent> Events) ParseApplicationAttributes(
        Application app, IEnumerable<XAttribute> attributes, AppSettings previous)
    {
        var result = new AppSettings();
        var events = new List<MarkupEvent>();
        foreach (var attribute in attributes)
        {
            string name = attribute.Name.LocalName, value = attribute.Value.Trim();
            if (attribute.Name.NamespaceName is "http://schemas.microsoft.com/winfx/2006/xaml" or "https://schemas.jalium.dev/jalxaml/markup" &&
                name == "Class" && value == app.GetType().FullName) continue;
            if (attribute.Name.Namespace != XNamespace.None)
                throw new XamlParseException($"Unexpected application attribute '{attribute.Name}'.");
            switch (name)
            {
                case nameof(Application.StartupUri):
                    Uri? target = null;
                    if (value.Length != 0 && (!Uri.TryCreate(value, UriKind.RelativeOrAbsolute, out target) ||
                        value != app.StartupUri?.OriginalString && value != previous.Startup?.Declared?.OriginalString &&
                        !ThemeLoader.IsKnownStartupComponent(app, target)))
                        throw new XamlParseException($"Cannot resolve StartupUri '{value}' in the running application.");
                    result.Startup = new(previous.Startup is { } prior ? prior.Original : app.StartupUri, target);
                    break;
                case nameof(Application.ShutdownMode):
                    if (!Enum.TryParse<ShutdownMode>(value, true, out var mode) || !Enum.IsDefined(mode) ||
                        !mode.ToString().Equals(value, StringComparison.OrdinalIgnoreCase))
                        throw new XamlParseException($"Unknown ShutdownMode '{value}'.");
                    result.Shutdown = new(previous.Shutdown?.Original ?? app.ShutdownMode, mode);
                    break;
                case nameof(Application.ThemeMode):
                    ThemeMode theme = value.ToUpperInvariant() switch
                    {
                        "LIGHT" => ThemeMode.Light,
                        "DARK" => ThemeMode.Dark,
                        "NONE" => ThemeMode.None,
                        "SYSTEM" => ThemeMode.System,
                        _ => throw new XamlParseException($"Unknown ThemeMode '{value}'.")
                    };
                    result.Theme = new(previous.Theme?.Original ?? app.ThemeMode, theme);
                    break;
                default:
                    var info = app.GetType().GetEvent(name, BindingFlags.Instance | BindingFlags.Public);
                    if (info?.EventHandlerType == null ||
                        Delegate.CreateDelegate(info.EventHandlerType, app, value, ignoreCase: false, throwOnBindFailure: false) is not { } handler)
                        throw new XamlParseException($"Cannot bind application attribute '{name}' to '{value}'.");
                    events.Add(new(info, handler));
                    break;
            }
        }
        return (result, events);
    }

    private static T ResolveSetting<T>(T current, Setting<T>? previous, Setting<T>? next)
    {
        if (previous != null && !EqualityComparer<T>.Default.Equals(current, previous.Declared)) return current;
        if (next != null) return next.Declared;
        return previous != null ? previous.Original : current;
    }

    [RequiresUnreferencedCode("Parses the application markup without constructing a second Application.")]
    private static HotReloadPatchResult PatchApplication(Application application, string filePath, string content)
    {
        var current = application.Resources;
        var oldStartup = application.StartupUri;
        var oldShutdown = application.ShutdownMode;
        var oldTheme = application.ThemeMode;
        var oldVariant = ThemeManager.CurrentTheme;
        MarkupEvents.TryGetValue(application, out var handlers);
        var oldEvents = handlers?.ToArray() ?? [];
        var previous = ApplicationDeclarations.GetOrCreateValue(application);
        ResourceBaselines.TryGetValue(application, out var baseline);
        bool started = false;
        try
        {
            var (incoming, attributes) = XamlReader.ParseApplicationResources(application, filePath, content);
            var (settings, events) = ParseApplicationAttributes(application, attributes, previous);
            var declared = MergeResourceChanges(current, incoming, baseline);
            started = true;
            UpdateMarkupEvents(application, events, application);
            application.StartupUri = ResolveSetting(oldStartup, previous.Startup, settings.Startup);
            application.ShutdownMode = ResolveSetting(oldShutdown, previous.Shutdown, settings.Shutdown);
            application.Resources = incoming;
            application.ThemeMode = ResolveSetting(oldTheme, previous.Theme, settings.Theme);
            DynamicResourceBindingOperations.RefreshUnloaded();
            RemapResourceOwner(application, current, incoming, baseline);
            ResourceBaselines.AddOrUpdate(application, declared);
            ApplicationDeclarations.AddOrUpdate(application, settings);
            return new(1, 0, 0, oldStartup == application.StartupUri ? "Application updated." :
                "StartupUri updated. The current window remains open.");
        }
        catch (Exception error)
        {
            var errors = new List<string> { error.Message };
            if (started)
            {
                Restore(() => UpdateMarkupEvents(application, oldEvents, application));
                application.StartupUri = oldStartup;
                application.ShutdownMode = oldShutdown;
                Restore(() => application.Resources = current);
                Restore(() => application.ThemeMode = oldTheme);
                Restore(() => ThemeManager.ApplyTheme(oldVariant));
                Restore(() => DynamicResourceBindingOperations.RefreshUnloaded());
            }
            return new(0, 0, 1, $"Application was not updated: {string.Join(" | ", errors)}");

            void Restore(Action restore)
            {
                try { restore(); }
                catch (Exception rollback) { errors.Add($"Restore failed: {rollback.Message}"); }
            }
        }
    }
}

#pragma warning restore WPF0001
