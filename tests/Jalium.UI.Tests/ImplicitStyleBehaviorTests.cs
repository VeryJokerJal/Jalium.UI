using System.Reflection;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Themes;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

[Collection("Application")]
public class ImplicitStyleBehaviorTests
{
    [Fact]
    public void ThemeAndExplicitStyleBuildOnlyTheEffectiveTemplate()
    {
        var theme = new Style(typeof(TemplateProbe));
        var explicitStyle = new Style(typeof(TemplateProbe));
        var themeTemplate = CreateTemplate("PART_Theme");
        var explicitTemplate = CreateTemplate("PART_Explicit");
        theme.Setters.Add(new Setter(Control.TemplateProperty, themeTemplate));
        explicitStyle.Setters.Add(new Setter(Control.TemplateProperty, explicitTemplate));
        var control = new TemplateProbe();
        var resolver = FrameworkElement.ThemeStyleResolver;

        try
        {
            FrameworkElement.ThemeStyleResolver = type => type == typeof(TemplateProbe) ? theme : resolver?.Invoke(type);
            control.Style = explicitStyle;

            Assert.Equal(new[] { explicitTemplate }, control.AppliedTemplates);
            Assert.IsType<Border>(explicitTemplate.FindName("PART_Explicit", control));
        }
        finally
        {
            FrameworkElement.ThemeStyleResolver = resolver;
        }
    }

    [Fact]
    public void StyleSetterCanRequestImmediateTemplateApplication()
    {
        var first = CreateTemplate("PART_First");
        var local = CreateTemplate("PART_Local");
        var style = new Style(typeof(TemplateProbe));
        style.Setters.Add(new Setter(Control.TemplateProperty, first));
        style.Setters.Add(new Setter(TemplateProbe.StyleStepProperty, true));
        var control = new TemplateProbe();
        control.StyleStep = () =>
        {
            Assert.True(control.ApplyTemplate());
            Assert.IsType<Border>(first.FindName("PART_First", control));

            control.Template = local;
            Assert.Equal(new[] { first, local }, control.AppliedTemplates);
        };

        control.Style = style;

        Assert.Same(local, control.Template);
        Assert.Equal(new[] { first, local }, control.AppliedTemplates);
    }

    [Fact]
    public void NamedStyleSetterCanUseAStyleTemplatePart()
    {
        var template = CreateTemplate("PART_Chrome");
        var style = new Style(typeof(TemplateProbe));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        style.Setters.Add(new Setter(FrameworkElement.WidthProperty, 27d, "PART_Chrome"));
        var control = new TemplateProbe { Style = style };

        Assert.Equal(27d, Assert.IsType<Border>(template.FindName("PART_Chrome", control)).Width);
        Assert.Equal(new[] { template }, control.AppliedTemplates);
    }

    private static ControlTemplate CreateTemplate(string partName)
    {
        var template = new ControlTemplate(typeof(TemplateProbe));
        template.SetVisualTree(() => new Border { Name = partName });
        return template;
    }

    private sealed class TemplateProbe : Control
    {
        public static readonly DependencyProperty StyleStepProperty = DependencyProperty.Register(
            "StyleStep", typeof(bool), typeof(TemplateProbe),
            new PropertyMetadata(false, (target, change) =>
            {
                if (change.NewValue is true)
                    ((TemplateProbe)target).StyleStep?.Invoke();
            }));

        public Action? StyleStep { get; set; }
        public List<ControlTemplate> AppliedTemplates { get; } = [];

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            if (Template is { } template)
                AppliedTemplates.Add(template);
        }
    }

    private static void ResetApplicationState()
    {
        var currentField = typeof(Application).GetField("_current", BindingFlags.NonPublic | BindingFlags.Static);
        currentField?.SetValue(null, null);

        var resetMethod = typeof(ThemeManager).GetMethod("Reset", BindingFlags.NonPublic | BindingFlags.Static);
        resetMethod?.Invoke(null, null);
    }

    [Fact]
    public void ImplicitStyle_OverrideWithoutBasedOn_KeepsThemeTemplate()
    {
        ResetApplicationState();
        var app = new Application();

        try
        {
            var overrideBackground = new SolidColorBrush(Color.FromRgb(0x11, 0x22, 0x33));
            var overrideStyle = new Style(typeof(ComboBox));
            overrideStyle.Setters.Add(new Setter(Control.BackgroundProperty, overrideBackground));
            app.Resources[typeof(ComboBox)] = overrideStyle;

            var host = new StackPanel { Width = 400, Height = 200 };
            var comboBox = new ComboBox { Width = 220, MinHeight = 32 };
            host.Children.Add(comboBox);

            host.Measure(new Size(400, 200));
            host.Arrange(new Rect(0, 0, 400, 200));

            Assert.Null(overrideStyle.BasedOn);
            // The user style's own setter wins…
            Assert.Same(overrideBackground, comboBox.Background);
            // …but the theme default style still supplies everything the user style
            // does not set — the control keeps its default Template and renders.
            Assert.NotNull(comboBox.Template);
        }
        finally
        {
            ResetApplicationState();
        }
    }
}
