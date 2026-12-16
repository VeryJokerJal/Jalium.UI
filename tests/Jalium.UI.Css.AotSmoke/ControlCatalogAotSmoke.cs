using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Themes;

internal static class ControlCatalogAotSmoke
{
    internal static void Run(Jalium.UI.Interop.RenderContext nativeContext)
    {
        var dictionary = ThemeManager.LoadControlThemeDictionary("Themes/Generic.jalxaml");
        var styles = new Dictionary<Type, Style>();
        Collect(dictionary, styles, new HashSet<ResourceDictionary>());
        ControlAotSmoke.Check(styles.ContainsKey(typeof(PropertyGrid)) && styles.Count >= 100,
            $"Incomplete built-in control style catalog: {styles.Count}");

        var failures = new List<string>();
        int passed = 0, skipped = 0, populated = 0, interacted = 0, inkChecked = 0;
        foreach (var entry in styles.OrderBy(entry => entry.Key.FullName, StringComparer.Ordinal))
        {
            var type = entry.Key;
            if (type.IsAbstract)
            {
                Console.WriteLine($"CATALOG SKIP {type.Name}: abstract base type");
                skipped++;
                continue;
            }
            if (typeof(Window).IsAssignableFrom(type))
            {
                Console.WriteLine($"CATALOG SKIP {type.Name}: native window/dialog requires platform host");
                skipped++;
                continue;
            }

            FrameworkElement? element = null;
            Border? host = null;
            CatalogControlInteractionAotSmoke.Coverage coverage = default;
            string? error = null;
            try
            {
                element = ControlCatalogFactories.Create(type);
                if (element == null)
                    throw new InvalidOperationException("Add a strongly typed factory for this new control style");
                // Exercise the same style/template lifecycle as a control placed in a page.
                // Some popups and dialogs start collapsed. Their visible surface
                // and typed actions run here; native host lifecycles have separate
                // window scenarios in the same published executable.
                host = new Border { Child = element };
                element.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Visible);
                element.UpdateDefaultStyle();
                ControlAotSmoke.Layout(host);
                element.ApplyTemplate();
                ControlAotSmoke.Layout(host);
                if (element is Control control && HasTemplate(entry.Value))
                    ControlAotSmoke.Check(control.TemplateRootInternal != null, "Default template has no visual root");
                ControlAotSmoke.Check(double.IsFinite(element.DesiredSize.Width) &&
                    double.IsFinite(element.DesiredSize.Height), "Invalid layout size");
                coverage = CatalogControlInteractionAotSmoke.Run(element, host);
                ControlAotSmoke.Layout(host);
                var pixels = NativeControlRenderingSmoke.Capture(coverage.NativeTarget ?? host, nativeContext);
                if (coverage.RequiresNativeInk)
                    ControlAotSmoke.Check(NativeControlRenderingSmoke.HasInk(pixels),
                        $"Populated control produced no native pixels: {Describe(element)}; " +
                        $"hostedRoot={host.Child?.GetType().Name}; fixture={coverage.Description}");
            }
            catch (Exception ex)
            {
                error = ex.ToString();
            }
            finally
            {
                try
                {
                    if (element is not null) CatalogMediaAotSmoke.Cleanup(element);
                }
                catch (Exception ex) { error = AppendError(error, "Media cleanup", ex); }
                try
                {
                    if (element is not null) CatalogControlInteractionAotSmoke.Cleanup(element);
                }
                catch (Exception ex) { error = AppendError(error, "Popup owner cleanup", ex); }
                try
                {
                    if (host is not null) host.Child = null;
                    if (element is IDisposable disposable) disposable.Dispose();
                }
                catch (Exception ex) { error = AppendError(error, "Control cleanup", ex); }
            }
            if (error is not null)
            {
                failures.Add($"{type.FullName}: {error}");
                Console.WriteLine($"CATALOG FAIL {type.Name}: {error}");
                continue;
            }
            var rendering = coverage.RequiresNativeInk
                ? "native paint/readback with visible ink" : "native paint/readback";
            Console.WriteLine($"CATALOG PASS {type.Name} (template, layout, {rendering}, two-way Tag; {coverage.Description})");
            passed++;
            if (coverage.HasSampleData) populated++;
            if (coverage.HasControlAction) interacted++;
            if (coverage.RequiresNativeInk) inkChecked++;
        }

        Console.WriteLine($"Control catalog: {passed} passed, {skipped} excluded, {failures.Count} failed; {styles.Count} style types");
        Console.WriteLine($"Catalog behavior coverage: {passed} Tag binding round trips; {populated} populated controls; " +
            $"{interacted} control-specific actions; {inkChecked} visible native ink checks; " +
            $"{passed - populated} controls lack populated fixtures.");
        if (failures.Count != 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
    }

    private static string AppendError(string? original, string stage, Exception exception) =>
        (original is null ? string.Empty : original + Environment.NewLine) + stage + ": " + exception;

    private static string Describe(FrameworkElement element)
    {
        var text = string.Join(" | ", ControlAotSmoke.Descendants<TextBlock>(element).Take(8).Select(child =>
            $"'{child.Text}' {child.ActualWidth}x{child.ActualHeight}, font={child.FontSize}, foreground={child.Foreground?.GetType().Name ?? "null"}"));
        return $"{element.GetType().Name}, visibility={element.Visibility}, desired={element.DesiredSize}, " +
            $"actual={element.ActualWidth}x{element.ActualHeight}, text=[{text}]";
    }

    private static void Collect(ResourceDictionary dictionary, Dictionary<Type, Style> styles,
        HashSet<ResourceDictionary> visited)
    {
        if (!visited.Add(dictionary)) return;
        foreach (var child in dictionary.MergedDictionaries)
            Collect(child, styles, visited);
        foreach (var key in dictionary.Keys.OfType<Type>().ToArray())
        {
            if (typeof(FrameworkElement).IsAssignableFrom(key) && dictionary[key] is Style style)
                styles[key] = style;
        }
    }

    private static bool HasTemplate(Style? style)
    {
        for (; style != null; style = style.BasedOn)
            if (style.Setters.OfType<Setter>().Any(setter => setter.Property == Control.TemplateProperty))
                return true;
        return false;
    }

}
