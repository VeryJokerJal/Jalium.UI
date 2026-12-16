using System.Reflection;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Themes;
using Jalium.UI.Markup;
using Jalium.UI.Navigation;
using Jalium.UI.Resources;
using CanonicalDispatcherUnhandledExceptionEventHandler = Jalium.UI.Threading.DispatcherUnhandledExceptionEventHandler;
using CanonicalNavigationEventArgs = Jalium.UI.Navigation.NavigationEventArgs;
using CanonicalNavigatingCancelEventArgs = Jalium.UI.Navigation.NavigatingCancelEventArgs;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class ApplicationResourceNavigationParityTests
{
    [Fact]
    public void ApplicationTypeInitialization_DoesNotCreateRemoteHttpHandler()
    {
        var field = typeof(Application).GetField(
            "s_remoteClient",
            BindingFlags.NonPublic | BindingFlags.Static);

        var remoteClient = Assert.IsType<Lazy<HttpClient>>(field!.GetValue(null));
        Assert.False(remoteClient.IsValueCreated);
    }

    [Fact]
    public void Application_ExposesCanonicalResourceAndNavigationContracts()
    {
        Assert.Equal(typeof(StreamResourceInfo),
            typeof(Application).GetMethod(nameof(Application.GetContentStream))!.ReturnType);
        Assert.Equal(typeof(StreamResourceInfo),
            typeof(Application).GetMethod(nameof(Application.GetResourceStream))!.ReturnType);
        Assert.Equal(typeof(StreamResourceInfo),
            typeof(Application).GetMethod(nameof(Application.GetRemoteStream))!.ReturnType);

        Assert.Equal(typeof(CanonicalDispatcherUnhandledExceptionEventHandler),
            typeof(Application).GetEvent(nameof(Application.DispatcherUnhandledException))!.EventHandlerType);
        Assert.Equal(typeof(FragmentNavigationEventHandler),
            typeof(Application).GetEvent(nameof(Application.FragmentNavigation))!.EventHandlerType);
        Assert.Equal(typeof(LoadCompletedEventHandler),
            typeof(Application).GetEvent(nameof(Application.LoadCompleted))!.EventHandlerType);
        Assert.Equal(typeof(NavigatedEventHandler),
            typeof(Application).GetEvent(nameof(Application.Navigated))!.EventHandlerType);
        Assert.Equal(typeof(NavigatingCancelEventHandler),
            typeof(Application).GetEvent(nameof(Application.Navigating))!.EventHandlerType);
        Assert.Equal(typeof(NavigationFailedEventHandler),
            typeof(Application).GetEvent(nameof(Application.NavigationFailed))!.EventHandlerType);
        Assert.Equal(typeof(NavigationProgressEventHandler),
            typeof(Application).GetEvent(nameof(Application.NavigationProgress))!.EventHandlerType);
        Assert.Equal(typeof(NavigationStoppedEventHandler),
            typeof(Application).GetEvent(nameof(Application.NavigationStopped))!.EventHandlerType);

        AssertProtectedVirtual("OnFragmentNavigation", typeof(FragmentNavigationEventArgs));
        AssertProtectedVirtual("OnLoadCompleted", typeof(CanonicalNavigationEventArgs));
        AssertProtectedVirtual("OnNavigated", typeof(CanonicalNavigationEventArgs));
        AssertProtectedVirtual("OnNavigating", typeof(CanonicalNavigatingCancelEventArgs));
        AssertProtectedVirtual("OnNavigationFailed", typeof(NavigationFailedEventArgs));
        AssertProtectedVirtual("OnNavigationProgress", typeof(NavigationProgressEventArgs));
        AssertProtectedVirtual("OnNavigationStopped", typeof(CanonicalNavigationEventArgs));
    }

    [Fact]
    public void ResourceApis_OpenEmbeddedAndLooseContentStreams()
    {
        var previousAssembly = Application.ResourceAssembly;
        var looseFileName = $"jalium-application-content-{Guid.NewGuid():N}.txt";
        var looseFilePath = Path.Combine(AppContext.BaseDirectory, looseFileName);

        try
        {
            Application.ResourceAssembly = typeof(ApplicationResourceNavigationParityTests).Assembly;
            var embedded = Application.GetResourceStream(
                new Uri("/Jalium.UI.Tests;component/TestAssets/ApplicationResource.txt", UriKind.Relative));
            Assert.NotNull(embedded);
            Assert.Equal("text/plain", embedded.ContentType);
            using (var reader = new StreamReader(embedded.Stream!))
            {
                Assert.Equal("Jalium.UI application resource parity", reader.ReadToEnd().Trim());
            }

            File.WriteAllText(looseFilePath, "loose application content");
            var content = Application.GetContentStream(new Uri(looseFileName, UriKind.Relative));
            Assert.NotNull(content);
            Assert.Equal("text/plain", content.ContentType);
            using var contentReader = new StreamReader(content.Stream!);
            Assert.Equal("loose application content", contentReader.ReadToEnd());

            var remote = Application.GetRemoteStream(new Uri(looseFileName, UriKind.Relative));
            Assert.NotNull(remote);
            using var remoteReader = new StreamReader(remote.Stream!);
            Assert.Equal("loose application content", remoteReader.ReadToEnd());
        }
        finally
        {
            Application.ResourceAssembly = previousAssembly;
            File.Delete(looseFilePath);
        }
    }

    [Fact]
    public void LoadComponent_UsesRegisteredXamlRuntimeForBothOverloads()
    {
        var previousAssembly = Application.ResourceAssembly;
        var previousStartupLoader = Application.StartupObjectLoader;
        var previousComponentLoader = Application.ComponentLoader;
        var previousComponentObjectLoader = Application.ComponentObjectLoader;
        try
        {
            Application.ResourceAssembly = typeof(ApplicationResourceNavigationParityTests).Assembly;
            ThemeLoader.Initialize();

            var panel = new StackPanel();
            Application.LoadComponent(
                panel,
                new Uri("/Jalium.UI.Tests;component/TestAssets/StartupStackRoot.xaml", UriKind.Relative));
            Assert.Single(panel.Children);
            Assert.Equal("Startup Stack Root", Assert.IsType<TextBlock>(panel.Children[0]).Text);

            var loaded = Application.LoadComponent(
                new Uri("/Jalium.UI.Tests;component/TestAssets/StartupStackRoot.xaml", UriKind.Relative));
            Assert.IsType<StackPanel>(loaded);
        }
        finally
        {
            Application.ResourceAssembly = previousAssembly;
            Application.StartupObjectLoader = previousStartupLoader;
            Application.ComponentLoader = previousComponentLoader;
            Application.ComponentObjectLoader = previousComponentObjectLoader;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GeneratedComponentUri_UsesInitializersWithoutEmbeddedSource(bool resourceUri)
    {
        var previousAssembly = Application.ResourceAssembly;
        var previousStartupLoader = Application.StartupObjectLoader;
        var previousComponentLoader = Application.ComponentLoader;
        var previousComponentObjectLoader = Application.ComponentObjectLoader;
        var path = $"Generated/RegisteredComponent_{Guid.NewGuid():N}.jalxaml";
        var uri = ComponentUri(typeof(GeneratedComponentProbe).Assembly, path, resourceUri);
        XamlTypeRegistry.RegisterStartupUri(path, typeof(GeneratedComponentProbe));
        XamlTypeRegistry.RegisterComponentInitializer<GeneratedComponentProbe>(path,
            static component => component.Children.Add(new TextBlock { Text = "generated-uri" }));
        try
        {
            Application.ResourceAssembly = typeof(ApplicationResourceNavigationParityTests).Assembly;
            ThemeLoader.Initialize();
            var existing = new GeneratedComponentProbe();
            if (resourceUri)
            {
                // Absolute resource URIs belong to StartupUri. LoadComponent
                // deliberately keeps its public relative-locator contract.
                Assert.Throws<ArgumentException>(() => Application.LoadComponent(existing, uri));
                Assert.Throws<ArgumentException>(() => Application.LoadComponent(uri));
            }
            else
            {
                Application.LoadComponent(existing, uri);
                Assert.Equal("generated-uri", Assert.IsType<TextBlock>(Assert.Single(existing.Children)).Text);
            }

            var created = Assert.IsType<GeneratedComponentProbe>(resourceUri
                ? Application.StartupObjectLoader!(null, uri) : Application.LoadComponent(uri));
            Assert.NotSame(existing, created);
            Assert.Equal("generated-uri", Assert.IsType<TextBlock>(Assert.Single(created.Children)).Text);
            Assert.Throws<ArgumentException>(() => Application.LoadComponent(new Border(), uri));
        }
        finally
        {
            Application.ResourceAssembly = previousAssembly;
            Application.StartupObjectLoader = previousStartupLoader;
            Application.ComponentLoader = previousComponentLoader;
            Application.ComponentObjectLoader = previousComponentObjectLoader;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GeneratedComponentUri_SamePathInDifferentAssembliesKeepsTheRequestedOwner(bool resourceUri)
    {
        var previousStartupLoader = Application.StartupObjectLoader;
        var previousComponentLoader = Application.ComponentLoader;
        var previousComponentObjectLoader = Application.ComponentObjectLoader;
        var path = $"Generated/SharedComponent_{Guid.NewGuid():N}.jalxaml";
        XamlTypeRegistry.RegisterStartupUri(path, typeof(GeneratedComponentProbe));
        XamlTypeRegistry.RegisterComponentInitializer<GeneratedComponentProbe>(path,
            static component => component.Children.Add(new TextBlock { Text = "tests-assembly" }));
        XamlTypeRegistry.RegisterStartupUri(path, typeof(Border));
        XamlTypeRegistry.RegisterComponentInitializer<Border>(path,
            static component => component.Child = new TextBlock { Text = "controls-assembly" });
        // The historical bare-path API keeps its last-registration-wins contract.
        Assert.Equal(typeof(Border), XamlTypeRegistry.GetStartupTypeByUri(path));
        try
        {
            ThemeLoader.Initialize();
            var testsUri = ComponentUri(typeof(GeneratedComponentProbe).Assembly, path, resourceUri);
            var controlsUri = ComponentUri(typeof(Border).Assembly, path, resourceUri);
            if (!resourceUri)
            {
                var existingTests = new GeneratedComponentProbe();
                var existingControls = new Border();
                Application.LoadComponent(existingTests, testsUri);
                Application.LoadComponent(existingControls, controlsUri);
                Assert.Equal("tests-assembly", Assert.IsType<TextBlock>(Assert.Single(existingTests.Children)).Text);
                Assert.Equal("controls-assembly", Assert.IsType<TextBlock>(existingControls.Child).Text);
            }

            var createdTests = Assert.IsType<GeneratedComponentProbe>(resourceUri
                ? Application.StartupObjectLoader!(null, testsUri) : Application.LoadComponent(testsUri));
            var createdControls = Assert.IsType<Border>(resourceUri
                ? Application.StartupObjectLoader!(null, controlsUri) : Application.LoadComponent(controlsUri));
            Assert.Equal("tests-assembly", Assert.IsType<TextBlock>(Assert.Single(createdTests.Children)).Text);
            Assert.Equal("controls-assembly", Assert.IsType<TextBlock>(createdControls.Child).Text);
        }
        finally
        {
            Application.StartupObjectLoader = previousStartupLoader;
            Application.ComponentLoader = previousComponentLoader;
            Application.ComponentObjectLoader = previousComponentObjectLoader;
        }
    }

    private static Uri ComponentUri(Assembly assembly, string path, bool resourceUri) => resourceUri
        ? new Uri($"resource:///{assembly.GetName().Name}/{path}", UriKind.Absolute)
        : new Uri($"/{assembly.GetName().Name};component/{path}", UriKind.Relative);

    [Fact]
    public void GeneratedComponentUris_DoNotInvokeTheRawXamlFallbacks()
    {
        var previousStartup = Application.StartupObjectLoader;
        var previousComponent = Application.ComponentLoader;
        var previousObject = Application.ComponentObjectLoader;
        var previousGeneratedStartup = Application.GeneratedStartupObjectLoader;
        var previousGeneratedComponent = Application.GeneratedComponentLoader;
        var previousGeneratedObject = Application.GeneratedComponentObjectLoader;
        var path = $"Generated/WithoutRawFallback_{Guid.NewGuid():N}.jalxaml";
        var uri = ComponentUri(typeof(GeneratedComponentProbe).Assembly, path, resourceUri: false);
        XamlTypeRegistry.RegisterStartupUri(path, typeof(GeneratedComponentProbe));
        XamlTypeRegistry.RegisterComponentInitializer<GeneratedComponentProbe>(path,
            static component => component.Children.Add(new TextBlock { Text = "typed-only" }));
        try
        {
            ThemeLoader.Initialize();
            var app = new Application { StartupUri = uri };
            var generatedStartup = Application.GeneratedStartupObjectLoader;
            var generatedComponent = Application.GeneratedComponentLoader;
            var generatedObject = Application.GeneratedComponentObjectLoader;
            Assert.NotNull(generatedStartup);
            Assert.NotNull(generatedComponent);
            Assert.NotNull(generatedObject);
            Application.StartupObjectLoader = static (_, _) => throw new InvalidOperationException("raw startup loader");
            Application.ComponentLoader = static (_, _) => throw new InvalidOperationException("raw existing component loader");
            Application.ComponentObjectLoader = static _ => throw new InvalidOperationException("raw component loader");
            Application.GeneratedStartupObjectLoader = generatedStartup;
            Application.GeneratedComponentLoader = generatedComponent;
            Application.GeneratedComponentObjectLoader = generatedObject;

            var existing = new GeneratedComponentProbe();
            Application.LoadComponent(existing, uri);
            var created = Assert.IsType<GeneratedComponentProbe>(Application.LoadComponent(uri));
            var startup = Assert.IsType<GeneratedComponentProbe>(app.ResolveStartupWindow()!.Content);
            foreach (var component in new[] { existing, created, startup })
                Assert.Equal("typed-only", Assert.IsType<TextBlock>(Assert.Single(component.Children)).Text);
        }
        finally
        {
            Application.StartupObjectLoader = previousStartup;
            Application.ComponentLoader = previousComponent;
            Application.ComponentObjectLoader = previousObject;
            Application.GeneratedStartupObjectLoader = previousGeneratedStartup;
            Application.GeneratedComponentLoader = previousGeneratedComponent;
            Application.GeneratedComponentObjectLoader = previousGeneratedObject;
        }
    }

    [Fact]
    public void CookieApis_RoundTripThroughSharedApplicationStore()
    {
        var uri = new Uri($"https://jalium.invalid/{Guid.NewGuid():N}/");
        Application.SetCookie(uri, "parity=value; Path=/");
        Assert.Contains("parity=value", Application.GetCookie(uri), StringComparison.Ordinal);
    }

    [Fact]
    public void FrameNavigation_IsForwardedToApplicationEventsAndOverrides()
    {
        ResetApplicationState();
        try
        {
            var app = new TrackingApplication();
            var frame = new Frame();
            var stopped = 0;
            app.NavigationStopped += (_, _) => stopped++;

            frame.NavigationService.ContentLoader = uri =>
            {
                frame.NavigationService.StopLoading();
                return new TextBlock { Text = uri.OriginalString };
            };

            Assert.True(frame.Navigate(new Uri("page.xaml#target", UriKind.Relative)));
            Assert.Equal(1, app.NavigatingCount);
            Assert.Equal(1, app.NavigatedCount);
            Assert.Equal(1, app.LoadCompletedCount);
            Assert.Equal(1, app.NavigationProgressCount);
            Assert.Equal(1, app.FragmentNavigationCount);
            Assert.Equal(1, app.NavigationStoppedCount);
            Assert.Equal(1, stopped);

            frame.NavigationService.ContentLoader = _ => throw new InvalidOperationException("navigation failure");
            app.NavigationFailed += (_, e) => e.Handled = true;
            Assert.False(frame.Navigate(new Uri("failure.xaml", UriKind.Relative)));
            Assert.Equal(1, app.NavigationFailedCount);
        }
        finally
        {
            ResetApplicationState();
        }
    }

    [Fact]
    public void ApplicationNavigating_CanCancelFrameNavigation()
    {
        ResetApplicationState();
        try
        {
            var app = new TrackingApplication();
            var frame = new Frame();
            frame.NavigationService.ContentLoader = _ => new TextBlock();
            app.Navigating += (_, e) => e.Cancel = true;

            Assert.False(frame.Navigate(new Uri("cancelled.xaml", UriKind.Relative)));
            Assert.Null(frame.Content);
            Assert.Equal(1, app.NavigatingCount);
            Assert.Equal(0, app.NavigatedCount);
        }
        finally
        {
            ResetApplicationState();
        }
    }

    private static void AssertProtectedVirtual(string name, Type parameterType)
    {
        var method = typeof(Application).GetMethod(
            name,
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [parameterType],
            modifiers: null);
        Assert.NotNull(method);
        Assert.True(method.IsFamily);
        Assert.True(method.IsVirtual);
    }

    private static void ResetApplicationState()
    {
        typeof(Application)
            .GetField("_current", BindingFlags.NonPublic | BindingFlags.Static)!
            .SetValue(null, null);
        typeof(ThemeManager)
            .GetMethod("Reset", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, null);
        Application.StartupObjectLoader = null;
    }

    private sealed class GeneratedComponentProbe : StackPanel
    {
        public GeneratedComponentProbe() { }
    }

    private sealed class TrackingApplication : Application
    {
        public int FragmentNavigationCount { get; private set; }
        public int LoadCompletedCount { get; private set; }
        public int NavigatedCount { get; private set; }
        public int NavigatingCount { get; private set; }
        public int NavigationFailedCount { get; private set; }
        public int NavigationProgressCount { get; private set; }
        public int NavigationStoppedCount { get; private set; }

        protected override void OnFragmentNavigation(FragmentNavigationEventArgs e)
        {
            FragmentNavigationCount++;
            base.OnFragmentNavigation(e);
        }

        protected override void OnLoadCompleted(CanonicalNavigationEventArgs e)
        {
            LoadCompletedCount++;
            base.OnLoadCompleted(e);
        }

        protected override void OnNavigated(CanonicalNavigationEventArgs e)
        {
            NavigatedCount++;
            base.OnNavigated(e);
        }

        protected override void OnNavigating(CanonicalNavigatingCancelEventArgs e)
        {
            NavigatingCount++;
            base.OnNavigating(e);
        }

        protected override void OnNavigationFailed(NavigationFailedEventArgs e)
        {
            NavigationFailedCount++;
            base.OnNavigationFailed(e);
        }

        protected override void OnNavigationProgress(NavigationProgressEventArgs e)
        {
            NavigationProgressCount++;
            base.OnNavigationProgress(e);
        }

        protected override void OnNavigationStopped(CanonicalNavigationEventArgs e)
        {
            NavigationStoppedCount++;
            base.OnNavigationStopped(e);
        }
    }
}
