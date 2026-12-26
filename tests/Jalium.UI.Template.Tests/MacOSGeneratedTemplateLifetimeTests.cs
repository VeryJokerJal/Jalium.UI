using System.Runtime.CompilerServices;
using Jalium.UI.Controls;
using Jalium.UI.Markup;
using Jalium.UI.Styling;

namespace Jalium.UI.Tests;

[Collection("macOS Window globals")]
public sealed class MacOSGeneratedTemplateLifetimeTests
{
    [Theory] [InlineData("data")] [InlineData("control")] [InlineData("panel")]
    public void GeneratedTemplateDoesNotRetainItsLastNamedVisualOrData(string kind)
    {
        var owner = new GeneratedTemplateLifetimeView();
        // CSS may be active before any template is instantiated in the app.
        // Pending style work must not keep detached instances or their data alive.
        Css.SetStyle(owner, "opacity:1");
        var template = Assert.IsAssignableFrom<FrameworkTemplate>(owner.Resources[kind]);
        var weak = CreateAndRelease(template);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Assert.False(weak.Visual.IsAlive); Assert.False(weak.Data.IsAlive);
        GC.KeepAlive(template); GC.KeepAlive(owner);
    }

    [Fact]
    public void RegisteredSectionKeepsResourcesWithoutRetainingTemplateInstances()
    {
        const string name = "TemplateLifetimeSample";
        var owner = new GeneratedTemplateLifetimeView();
        try
        {
            var template = Assert.IsAssignableFrom<FrameworkTemplate>(owner.Resources["section"]);
            var weak = CreateAndRelease(template);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.False(weak.Visual.IsAlive);
            Assert.False(weak.Data.IsAlive);

            var first = Assert.IsType<Border>(new RazorSectionHost { SectionName = name }.Content);
            var second = Assert.IsType<Border>(new RazorSectionHost { SectionName = name }.Content);
            Assert.Same(owner.Resources["LifetimeBrush"], first.Background);
            Assert.Same(first.Child, first.FindName("SectionCaption"));
            Assert.Same(second.Child, second.FindName("SectionCaption"));
            Assert.NotSame(first.Child, second.Child);
            Assert.Null(owner.FindName("SectionCaption"));
        }
        finally
        {
            RazorExpressionRegistry.UnregisterSection(name);
        }
    }

    [Fact]
    public void GeneratedInstancesKeepTheirNamesAndAmbientResources()
    {
        var owner = new GeneratedTemplateLifetimeView();
        foreach (var kind in new[] { "data", "control", "panel" })
        {
            var template = (FrameworkTemplate)owner.Resources[kind]!;
            var first = Assert.IsAssignableFrom<FrameworkElement>(template.LoadContent());
            var second = Assert.IsAssignableFrom<FrameworkElement>(template.LoadContent());
            Assert.NotSame(first,second); Assert.Equal(kind switch { "data" => "DataRoot", "control" => "ControlRoot", _ => "PanelRoot" },first.Name); Assert.Equal(first.Name,second.Name);
            var brush = first is Border border ? border.Background : ((Panel)first).Background;
            Assert.Same(owner.Resources["LifetimeBrush"],brush);
            Assert.Null(owner.FindName(first.Name));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Visual, WeakReference Data) CreateAndRelease(FrameworkTemplate template)
    {
        var visual = Assert.IsAssignableFrom<FrameworkElement>(template.LoadContent());
        var data = new object(); visual.DataContext = data;
        return (new WeakReference(visual),new WeakReference(data));
    }
}

public partial class GeneratedTemplateLifetimeView : UserControl
{
    public GeneratedTemplateLifetimeView() => InitializeComponent();
}
