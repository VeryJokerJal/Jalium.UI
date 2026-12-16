using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Markup;

internal static class XamlAotSmoke
{
    [DynamicDependency(nameof(VisualState.Setters), typeof(VisualState))]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The fixture only addresses VisualState.Setters, whose exact property metadata is preserved above and whose concrete Setter child uses the typed collection bridge. No runtime type lookup or nested markup extension is involved.")]
    internal static void RunVisualState()
    {
        var stateSurface = new Jalium.UI.Controls.Border();
        var stateContext = XamlBuilder.BeginComponent(stateSurface);
        var inactiveState = new VisualState("Inactive");
        XamlBuilder.ApplyPropertyElementChild(
            inactiveState,
            nameof(VisualState.Setters),
            new Setter(UIElement.VisibilityProperty, Visibility.Collapsed),
            stateContext);
        var visibilityStates = new VisualStateGroup("VisibilityStates");
        visibilityStates.States.Add(new VisualState("Active"));
        visibilityStates.States.Add(inactiveState);
        VisualStateManager.SetVisualStateGroups(stateSurface, new System.Collections.ArrayList { visibilityStates });
        if (!VisualStateManager.GoToElementState(stateSurface, "Inactive", false) || stateSurface.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("The compiled visual state did not hide its surface.");
        if (!VisualStateManager.GoToElementState(stateSurface, "Active", false) || stateSurface.Visibility != Visibility.Visible)
            throw new InvalidOperationException("The compiled visual state did not restore its surface.");
        XamlBuilder.EndComponent(stateSurface, stateContext);
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026:RequiresUnreferencedCode",
        Justification = "The probe type is explicitly registered through the generic XamlTypeRegistry contract before the dynamic reader, generated-builder bridge, and x:Static access its public metadata.")]
    internal static void Run()
    {
        const string registeredName = "NativeAotRuntimeProbe";
        XamlTypeRegistry.RegisterType<RuntimeRegisteredProbe>(registeredName);

        var resolvedType = XamlTypeRegistry.GetType(registeredName)
            ?? throw new InvalidOperationException("The explicitly registered XAML type was not found.");
        var instance = Activator.CreateInstance(resolvedType)
            ?? throw new InvalidOperationException("The registered XAML type lost its public constructor.");

        var staticValue = new StaticExtension("Token")
        {
            MemberType = resolvedType,
        }.ProvideValue(EmptyServiceProvider.Instance);
        if (!string.Equals(staticValue as string, "native-aot-static", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The registered XAML type lost its static member metadata.");
        }

        var arrayExtension = new ArrayExtension(resolvedType);
        arrayExtension.AddChild(instance);
        var array = arrayExtension.ProvideValue(EmptyServiceProvider.Instance) as Array
            ?? throw new InvalidOperationException("x:Array did not return a CLR array.");
        if (array.Length != 1 ||
            array.GetType().GetElementType() != resolvedType ||
            !ReferenceEquals(array.GetValue(0), instance))
        {
            throw new InvalidOperationException("x:Array did not use the registered NativeAOT array factory.");
        }

        // Exercise the actual dynamic reader, not only the registry helpers.
        // The registered public member contract must survive parsing, collection
        // content, nested x:Static, and the generated-builder value pipeline.
        var parsed = XamlReader.Parse("""
            <NativeAotRuntimeProbe xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" Value="dynamic-root">
                <NativeAotRuntimeProbe Value="{x:Static NativeAotRuntimeProbe.Token}" />
            </NativeAotRuntimeProbe>
            """) as RuntimeRegisteredProbe
            ?? throw new InvalidOperationException("The dynamic XAML reader did not construct the registered type.");
        if (parsed.Value != "dynamic-root" || parsed.Children.Count != 1 ||
            parsed.Children[0].Value != "native-aot-static")
        {
            throw new InvalidOperationException("Dynamic XAML lost registered property, collection, or static-member metadata.");
        }

        var context = XamlBuilder.BeginComponent(parsed);
        XamlBuilder.SetProperty(parsed, nameof(RuntimeRegisteredProbe.Value), "builder-root", context);
        XamlBuilder.ApplyPropertyElementChild(parsed, nameof(RuntimeRegisteredProbe.Children),
            new RuntimeRegisteredProbe { Value = "builder-child" }, context);
        XamlBuilder.EndComponent(parsed, context);
        if (parsed.Value != "builder-root" || parsed.Children.Count != 2 ||
            parsed.Children[1].Value != "builder-child")
        {
            throw new InvalidOperationException("The generated XAML bridge lost registered property or collection metadata.");
        }
        var expression = XamlReader.Parse("""
            <TextBlock xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                       Text="@(2 + 3 * 4)" />
            """) as Jalium.UI.Controls.TextBlock;
        if (expression?.Text != "14")
        {
            throw new InvalidOperationException("Native XAML expression evaluation did not use the lightweight arithmetic path.");
        }
        const string componentUri = "NativeAotRuntimeProbe.jalxaml";
        XamlTypeRegistry.RegisterStartupUri(componentUri, typeof(RuntimeRegisteredProbe));
        XamlTypeRegistry.RegisterComponentInitializer<RuntimeRegisteredProbe>(componentUri,
            static component => component.Value = "registered-uri");
        // There is no embedded resource with this name. Make each runtime XML
        // fallback fail so the native executable proves the independent typed
        // callbacks handle both overloads and assembly-qualified URI lookup.
        var rawStartup = Application.StartupObjectLoader;
        var rawComponent = Application.ComponentLoader;
        var rawObject = Application.ComponentObjectLoader;
        var generatedStartup = Application.GeneratedStartupObjectLoader
            ?? throw new InvalidOperationException("No generated startup callback was installed.");
        var generatedComponent = Application.GeneratedComponentLoader
            ?? throw new InvalidOperationException("No generated existing-component callback was installed.");
        var generatedObject = Application.GeneratedComponentObjectLoader
            ?? throw new InvalidOperationException("No generated component callback was installed.");
        try
        {
            Application.StartupObjectLoader = static (_, _) => throw new InvalidOperationException("Native URI loading entered the raw startup fallback.");
            Application.ComponentLoader = static (_, _) => throw new InvalidOperationException("Native URI loading entered the raw existing-component fallback.");
            Application.ComponentObjectLoader = static _ => throw new InvalidOperationException("Native URI loading entered the raw component fallback.");
            // Explicitly reinstall the same generated handlers for this fixture.
            // Ordinary custom raw-hook assignments still clear the corresponding
            // generated handler so a user's override keeps its priority.
            Application.GeneratedStartupObjectLoader = generatedStartup;
            Application.GeneratedComponentLoader = generatedComponent;
            Application.GeneratedComponentObjectLoader = generatedObject;
            var componentAssembly = typeof(RuntimeRegisteredProbe).Assembly.GetName().Name;
            foreach (var uri in new[]
            {
                new Uri(componentUri, UriKind.Relative),
                new Uri($"/{componentAssembly};component/{componentUri}", UriKind.Relative),
            })
            {
                parsed.Value = "before-uri";
                Application.LoadComponent(parsed, uri);
                var created = Application.LoadComponent(uri) as RuntimeRegisteredProbe;
                if (parsed.Value != "registered-uri" || created?.Value != "registered-uri")
                    throw new InvalidOperationException($"Generated component URI '{uri}' lost its assembly or initializer.");
            }
            var startup = generatedStartup(null,
                new Uri($"resource:///{componentAssembly}/{componentUri}", UriKind.Absolute)) as RuntimeRegisteredProbe;
            if (startup?.Value != "registered-uri")
                throw new InvalidOperationException("Generated resource StartupUri lost its typed initializer.");
        }
        finally
        {
            Application.StartupObjectLoader = rawStartup;
            Application.ComponentLoader = rawComponent;
            Application.ComponentObjectLoader = rawObject;
            Application.GeneratedStartupObjectLoader = generatedStartup;
            Application.GeneratedComponentLoader = generatedComponent;
            Application.GeneratedComponentObjectLoader = generatedObject;
        }
        Console.WriteLine("XAML PASS dynamic registered types, properties, child collections, static members, arrays, lightweight expressions and generated component URIs");
    }

    [ContentProperty(nameof(Children))]
    private sealed class RuntimeRegisteredProbe
    {
        public RuntimeRegisteredProbe()
        {
        }

        public static string Token => "native-aot-static";
        public string Value { get; set; } = string.Empty;
        public List<RuntimeRegisteredProbe> Children { get; } = [];
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        internal static readonly EmptyServiceProvider Instance = new();

        public object? GetService(Type serviceType) => null;
    }
}
