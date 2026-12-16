using System.Runtime.CompilerServices;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Data;
using Jalium.UI.Interop;
using Jalium.UI.Styling;
using static ControlAotSmoke;

internal static class SharedRuntimeAotSmoke
{
    internal static void Run()
    {
        VerifyResourceOwners();
        using var native = new RenderContext(RenderBackend.Software);
        VerifyReplacedAccessibility(native);
        VerifyTranslucentThumbTemplate(native);
        Console.WriteLine("INTERACTION PASS shared resource owner collection, live resource replacement, replaced-content accessibility and single-pass translucent thumb native paint");
    }

    private static void VerifyResourceOwners()
    {
        var shared = new ResourceDictionary { ["Size"] = 16d };
        var child = new TextBlock { Text = "Live resource" };
        var owner = new Border { Resources = shared, Child = child };
        child.SetResourceReference(TextBlock.FontSizeProperty, "Size");
        Check(child.FontSize == 16, "Dynamic resource did not resolve its initial owner");
        var retired = Enumerable.Range(0, 32).Select(_ => CreateRetiredOwner(shared)).ToArray();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Check(retired.All(reference => !reference.TryGetTarget(out _)),
            "A shared resource dictionary retained retired content owners in NativeAOT");
        shared["Size"] = 20d;
        Check(child.FontSize == 20, "A live detached owner lost its weak resource event");
        owner.Resources = new ResourceDictionary { ["Size"] = 24d };
        Check(child.FontSize == 24, "Replacing the resource dictionary retained a stale lookup");
        shared["Size"] = 28d;
        Check(child.FontSize == 24, "An obsolete resource source changed the current value");
        owner.Resources["Size"] = 30d;
        Check(child.FontSize == 30, "The replacement resource source did not update the child");
        GC.KeepAlive(owner);
        GC.KeepAlive(shared);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<ContentPresenter> CreateRetiredOwner(ResourceDictionary shared)
    {
        var presenter = new ContentPresenter { Resources = shared, Content = new TextBlock { Text = "Retired" } };
        Layout(presenter);
        return new WeakReference<ContentPresenter>(presenter);
    }

    private static void VerifyTranslucentThumbTemplate(RenderContext native)
    {
        foreach (bool borderOnly in new[] { false, true })
        {
            var thumb = new Thumb { Width = 60, Height = 40, ShowGrip = false, CornerRadius = new CornerRadius(0) };
            var template = new ControlTemplate(typeof(Thumb));
            template.SetVisualTree(() =>
            {
                var chrome = new Border();
                chrome.SetTemplateBinding(Border.BackgroundProperty, Control.BackgroundProperty);
                chrome.SetTemplateBinding(Border.BorderBrushProperty, Control.BorderBrushProperty);
                chrome.SetTemplateBinding(Border.BorderThicknessProperty, Control.BorderThicknessProperty);
                return chrome;
            });
            thumb.Template = template;
            Css.SetStyle(thumb, borderOnly
                ? "background:none;border:8px solid rgb(0 255 0 / 50%)"
                : "background-color:rgb(255 0 0 / 50%);border:0");
            thumb.Measure(new Size(60, 40));
            thumb.Arrange(new Rect(0, 0, 60, 40));
            thumb.UpdateLayout();
            var pixels = NativeControlRenderingSmoke.Capture(thumb, native, 60, 40);
            int sample = (20 * 60 + (borderOnly ? 4 : 30)) * 4;
            Check(pixels[sample + 3] == 128,
                "An unnamed Thumb template composited its translucent brush more than once");
        }
    }

    private static void VerifyReplacedAccessibility(RenderContext native)
    {
        var child = new TextBlock { Text = "Original child" };
        var owner = new Border { Child = child };
        var root = new ContentControl { Content = owner };
        Layout(root);
        var rootPeer = root.GetAutomationPeer()!;
        var childPeer = child.GetAutomationPeer()!;
        Check(!(owner.GetAutomationPeer()?.IsControlElement() ?? false),
            "An anonymous layout container entered the accessibility control view");
        rootPeer.GetChildren();
        Css.SetStyle(owner, "content:linear-gradient(green,green) / 'Replacement';width:80px;height:30px;");
        Layout(root);
        var peer = owner.GetAutomationPeer();
        Check(peer is not null && peer.IsControlElement() && peer.IsContentElement() &&
            peer.GetName() == "Replacement" && peer.GetChildren().Count == 0,
            "CSS replaced content did not expose its accessible alternative");
        Check(rootPeer.GetChildren().Contains(peer!) && childPeer.IsOffscreen(),
            "Replacing content did not refresh the cached accessibility ancestor");
        var pixels = NativeControlRenderingSmoke.Capture(root, native);
        Check(Enumerable.Range(0, pixels.Length / 4).Any(index =>
            pixels[index * 4 + 1] > pixels[index * 4] + 40 &&
            pixels[index * 4 + 1] > pixels[index * 4 + 2] + 40),
            "CSS replacement did not paint its native green image");
        Css.SetStyle(owner, "content:normal;");
        Layout(root);
        Check(ReferenceEquals(peer, owner.GetAutomationPeer()) && !peer!.IsControlElement() &&
            peer.GetChildren().Contains(childPeer) && !childPeer.IsOffscreen(),
            "Restoring replaced content lost the original peer or child identity");
    }
}
