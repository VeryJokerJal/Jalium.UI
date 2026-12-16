using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Data;
using Jalium.UI.Interop;
using Jalium.UI.Markup;
using Jalium.UI.Media;
using Jalium.UI.Styling;
using static ControlAotSmoke;

internal static class TemplateValueAotSmoke
{
    internal static void Run()
    {
        ThemeLoader.Initialize();
        _ = Application.Current ?? new Application();
        using var native = new RenderContext(RenderBackend.Software);
        VerifyTemplateRestoration(native, deferred: false);
        VerifyTemplateRestoration(native, deferred: true);
        VerifyLocalBindingRemoval();
        VerifySliderSize(native, range: false);
        VerifySliderSize(native, range: true);
        Console.WriteLine("INTERACTION PASS template binding local override restoration, explicit binding removal and slider CSS sizing with native paint");
    }

    private static void VerifyTemplateRestoration(RenderContext native, bool deferred)
    {
        var owner = new Control { Width = 80, Height = 60 };
        var template = new ControlTemplate(typeof(Control));
        template.SetVisualTree(() =>
        {
            var chrome = new Border { Name = "PART_Chrome" };
            Bind(chrome, Border.BackgroundProperty, Control.BackgroundProperty, deferred);
            Bind(chrome, Border.BorderBrushProperty, Control.BorderBrushProperty, deferred);
            Bind(chrome, Border.BorderThicknessProperty, Control.BorderThicknessProperty, deferred);
            Bind(chrome, Border.CornerRadiusProperty, Control.CornerRadiusProperty, deferred);
            return chrome;
        });
        owner.Template = template;
        Css.SetStyle(owner, "background-color:blue;border:8px solid;border-color:red green blue yellow;border-radius:12px / 6px");
        Settle(owner, 80, 60);
        var chrome = (Border)owner.FindName("PART_Chrome")!;
        var brushExpression = BindingOperations.GetBindingExpressionBase(chrome, Border.BorderBrushProperty);
        var radiusExpression = BindingOperations.GetBindingExpressionBase(chrome, Border.CornerRadiusProperty);
        Check(brushExpression is not null && radiusExpression is not null, "Template expressions were not installed in NativeAOT");
        AssertSideColors(NativeControlRenderingSmoke.Capture(owner, native, 80, 60));

        chrome.BorderBrush = Brushes.Purple;
        chrome.CornerRadius = new CornerRadius(2);
        Settle(owner, 80, 60);
        var overridden = NativeControlRenderingSmoke.Capture(owner, native, 80, 60);
        Check(overridden[(4 * 80 + 40) * 4] == 128 && overridden[(4 * 80 + 40) * 4 + 2] == 128,
            "A local template-part border did not override the CSS projection");

        chrome.ClearValue(Border.BorderBrushProperty);
        chrome.ClearValue(Border.CornerRadiusProperty);
        Settle(owner, 80, 60);
        Check(ReferenceEquals(brushExpression, BindingOperations.GetBindingExpressionBase(chrome, Border.BorderBrushProperty)) &&
            ReferenceEquals(radiusExpression, BindingOperations.GetBindingExpressionBase(chrome, Border.CornerRadiusProperty)),
            "ClearValue removed a template expression instead of its local override");
        Check(chrome.CornerRadius == new CornerRadius(12), "Clearing a local radius did not restore the template value");
        AssertSideColors(NativeControlRenderingSmoke.Capture(owner, native, 80, 60));

        owner.CornerRadius = new CornerRadius(9);
        Check(chrome.CornerRadius == new CornerRadius(9), "The restored template expression stopped receiving source changes");
        BindingOperations.ClearBinding(chrome, Border.CornerRadiusProperty);
        Check(BindingOperations.GetBindingExpressionBase(chrome, Border.CornerRadiusProperty) is null && chrome.CornerRadius == default,
            "ClearBinding did not explicitly remove the template expression and value");
        owner.CornerRadius = new CornerRadius(5);
        Check(chrome.CornerRadius == default, "An explicitly removed template expression still received source changes");
    }

    private static void Bind(Border target, DependencyProperty property, DependencyProperty source, bool deferred)
    {
        if (deferred) target.SetBinding(property, new DeferredTemplateBinding(source.Name));
        else target.SetTemplateBinding(property, source);
    }

    private static void VerifyLocalBindingRemoval()
    {
        var source = new Border { Opacity = 0.6 };
        var target = new Border();
        target.SetBinding(UIElement.OpacityProperty, new Binding(nameof(UIElement.Opacity)) { Source = source, Mode = BindingMode.OneWay });
        Check(target.Opacity == 0.6, "A local dependency-property binding did not resolve");
        target.SetCurrentValue(UIElement.OpacityProperty, 0.3);
        target.ClearValue(UIElement.OpacityProperty);
        source.Opacity = 0.8;
        Check(target.Opacity == 1 && !BindingOperations.IsDataBound(target, UIElement.OpacityProperty),
            "ClearValue retained a local binding or its current value");
    }

    private static void VerifySliderSize(RenderContext native, bool range)
    {
        Control slider = range ? new RangeSlider { Width = 100 } : new Slider { Width = 100 };
        var host = new Grid { Width = 100, Height = 80 };
        host.Children.Add(slider);
        Css.SetStyle(slider, "border:8px solid transparent;padding:4px");
        Settle(host, 100, 80);
        Check(slider.DesiredSize.Height >= 48 && slider.RenderSize.Height >= 48,
            "The theme fixed the slider height and removed room for CSS edges");
        var thumb = (FrameworkElement)slider.FindName(range ? "PART_StartThumb" : "PART_Thumb")!;
        Check(thumb.RenderSize.Height >= 16, "CSS edges collapsed the themed slider thumb");
        Check(NativeControlRenderingSmoke.HasInk(NativeControlRenderingSmoke.Capture(host, native, 100, 80)),
            "The resized slider did not paint its native track and thumb");
        slider.Height = 60;
        Settle(host, 100, 80);
        Check(slider.RenderSize.Height == 60, "The slider did not preserve an explicit user height");
        slider.ClearValue(FrameworkElement.HeightProperty);
        Css.SetStyle(slider, string.Empty);
        Settle(host, 100, 80);
        Check(double.IsNaN(slider.Height) && slider.MinHeight == 32 && slider.DesiredSize.Height == 32,
            "Removing CSS did not restore the ordinary minimum slider height");
    }

    private static void Settle(FrameworkElement element, double width, double height)
    {
        for (var i = 0; i < 4; i++)
        {
            element.Measure(new Size(width, height));
            element.Arrange(new Rect(0, 0, width, height));
            element.UpdateLayout();
        }
    }

    private static void AssertSideColors(byte[] pixels)
    {
        Check(pixels[(4 * 80 + 40) * 4 + 2] == 255 && pixels[(30 * 80 + 76) * 4 + 1] == 128 &&
            pixels[(56 * 80 + 40) * 4] == 255 && pixels[(30 * 80 + 4) * 4 + 1] == 255,
            "The restored template did not paint its four CSS border colors");
    }
}
