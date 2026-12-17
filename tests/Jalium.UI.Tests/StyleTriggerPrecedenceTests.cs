using Jalium.UI;
using Jalium.UI.Data;

namespace Jalium.UI.Tests;

public class StyleTriggerPrecedenceTests
{
    [Theory]
    [InlineData("condition", 2)]
    [InlineData("multi", 2)]
    [InlineData("setter", 1)]
    [InlineData("trigger-setter", 1)]
    public void RecreatedStylesReuseShadowPropertiesAcrossTargetsAndAfterRemoval(string kind, int slots)
    {
        var reused = new TriggerProbeElement();
        DependencyProperty[]? first = null;
        for (var i = 0; i < 32; i++)
        {
            var target = i % 2 == 0 ? reused : new TriggerProbeElement();
            target.DataContext = new BindingProbe { Token = "current" };
            target.SetValue(TriggerProbeElement.FlagProperty, true);
            var style = new Style(typeof(TriggerProbeElement));
            var token = TriggerProbeElement.TokenProperty;
            static Binding BindToken() => new(nameof(BindingProbe.Token));
            switch (kind)
            {
                case "condition":
                    foreach (var value in new[] { "other", "current" })
                    {
                        var data = new DataTrigger { Binding = BindToken(), Value = value };
                        data.Setters.Add(new Setter(token, value));
                        style.Triggers.Add(data);
                    }
                    break;
                case "multi":
                    var multi = new MultiDataTrigger();
                    multi.Conditions.Add(new Condition(BindToken(), "current"));
                    multi.Conditions.Add(new Condition(BindToken(), "current"));
                    multi.Setters.Add(new Setter(token, "current"));
                    style.Triggers.Add(multi);
                    break;
                case "setter":
                    style.Setters.Add(new Setter(token, BindToken()));
                    break;
                default:
                    var trigger = new Trigger { Property = TriggerProbeElement.FlagProperty, Value = true };
                    trigger.Setters.Add(new Setter(token, BindToken()));
                    style.Triggers.Add(trigger);
                    break;
            }

            target.Style = style;
            Assert.Equal("current", target.GetValue(token));
            var properties = target.GetBindingExpressionsInternal()
                .Select(expression => expression.TargetProperty).OrderBy(p => p.GlobalIndex).ToArray();
            Assert.Equal(slots, properties.Length);
            first ??= properties;
            Assert.Equal(first, properties);
            target.Style = null;
            Assert.Empty(target.GetBindingExpressionsInternal());
            Assert.Equal("Default", target.GetValue(token));
        }
    }

    [Fact]
    public void OutOfOrderDetachCanReuseOneSlotWithoutDisturbingOtherConditions()
    {
        var target = new TriggerProbeElement { DataContext = new BindingProbe { Token = "a" } };
        var first = new DataTrigger { Binding = new Binding("Token"), Value = "a" };
        var other = new DataTrigger { Binding = new Binding("Token"), Value = "b" };
        var replacement = new DataTrigger { Binding = new Binding("Token"), Value = "c" };
        first.Attach(target);
        var slot = Assert.Single(target.GetBindingExpressionsInternal()).TargetProperty;
        other.Attach(target);
        Assert.True(first.IsActiveForElement(target));
        first.Detach(target);
        replacement.Attach(target);
        Assert.True(target.HasBindingInternal(slot));
        target.DataContext = new BindingProbe { Token = "b" };
        Assert.True(other.IsActiveForElement(target));
        Assert.False(replacement.IsActiveForElement(target));
        target.DataContext = new BindingProbe { Token = "c" };
        Assert.False(other.IsActiveForElement(target));
        Assert.True(replacement.IsActiveForElement(target));
        other.Detach(target);
        replacement.Detach(target);
        Assert.Empty(target.GetBindingExpressionsInternal());
    }

    [Fact]
    public void StyleTrigger_ShouldOverrideStyleSetter_AndRestoreOnDeactivate()
    {
        var element = new TriggerProbeElement();
        element.Style = BuildStyle();

        Assert.Equal("Style", element.GetValue(TriggerProbeElement.TokenProperty));
        Assert.Equal(BaseValueSource.Style, DependencyPropertyHelper.GetValueSource(element, TriggerProbeElement.TokenProperty).BaseValueSource);

        element.SetValue(TriggerProbeElement.FlagProperty, true);
        Assert.Equal("Flag", element.GetValue(TriggerProbeElement.TokenProperty));
        Assert.Equal(BaseValueSource.StyleTrigger, DependencyPropertyHelper.GetValueSource(element, TriggerProbeElement.TokenProperty).BaseValueSource);

        element.SetValue(TriggerProbeElement.FlagProperty, false);
        Assert.Equal("Style", element.GetValue(TriggerProbeElement.TokenProperty));
        Assert.Equal(BaseValueSource.Style, DependencyPropertyHelper.GetValueSource(element, TriggerProbeElement.TokenProperty).BaseValueSource);
    }

    [Fact]
    public void MultipleActiveTriggers_OnSameProperty_ShouldRespectActivationAndReapply()
    {
        var element = new TriggerProbeElement();
        element.Style = BuildStyle();

        element.SetValue(TriggerProbeElement.FlagProperty, true);
        Assert.Equal("Flag", element.GetValue(TriggerProbeElement.TokenProperty));

        element.SetValue(TriggerProbeElement.AltFlagProperty, true);
        Assert.Equal("Alt", element.GetValue(TriggerProbeElement.TokenProperty));

        element.SetValue(TriggerProbeElement.AltFlagProperty, false);
        Assert.Equal("Flag", element.GetValue(TriggerProbeElement.TokenProperty));

        element.SetValue(TriggerProbeElement.FlagProperty, false);
        Assert.Equal("Style", element.GetValue(TriggerProbeElement.TokenProperty));
    }

    [Fact]
    public void BasedOnAndDerivedTriggers_ShouldUseCompleteAppliedStyleOrder()
    {
        var baseStyle = new Style(typeof(TriggerProbeElement));
        baseStyle.Setters.Add(new Setter(TriggerProbeElement.TokenProperty, "BaseStyle"));
        var baseTrigger = new Trigger
        {
            Property = TriggerProbeElement.FlagProperty,
            Value = true
        };
        baseTrigger.Setters.Add(new Setter(TriggerProbeElement.TokenProperty, "BaseTrigger"));
        baseStyle.Triggers.Add(baseTrigger);

        var derivedStyle = new Style(typeof(TriggerProbeElement), baseStyle);
        derivedStyle.Setters.Add(new Setter(TriggerProbeElement.TokenProperty, "DerivedStyle"));
        var derivedTrigger = new Trigger
        {
            Property = TriggerProbeElement.AltFlagProperty,
            Value = true
        };
        derivedTrigger.Setters.Add(new Setter(TriggerProbeElement.TokenProperty, "DerivedTrigger"));
        derivedStyle.Triggers.Add(derivedTrigger);

        var element = new TriggerProbeElement { Style = derivedStyle };
        Assert.Equal("DerivedStyle", element.GetValue(TriggerProbeElement.TokenProperty));

        element.SetValue(TriggerProbeElement.AltFlagProperty, true);
        Assert.Equal("DerivedTrigger", element.GetValue(TriggerProbeElement.TokenProperty));

        // Activating the base trigger later must not overwrite the later, derived trigger.
        element.SetValue(TriggerProbeElement.FlagProperty, true);
        Assert.Equal("DerivedTrigger", element.GetValue(TriggerProbeElement.TokenProperty));

        element.SetValue(TriggerProbeElement.AltFlagProperty, false);
        Assert.Equal("BaseTrigger", element.GetValue(TriggerProbeElement.TokenProperty));

        element.SetValue(TriggerProbeElement.FlagProperty, false);
        Assert.Equal("DerivedStyle", element.GetValue(TriggerProbeElement.TokenProperty));
    }

    [Fact]
    public void StackedStyles_ShouldResolveTriggersByActualApplicationOrder()
    {
        var lowerStyle = new Style(typeof(TriggerProbeElement));
        var lowerTrigger = new Trigger
        {
            Property = TriggerProbeElement.FlagProperty,
            Value = true
        };
        lowerTrigger.Setters.Add(new Setter(TriggerProbeElement.TokenProperty, "LowerTrigger"));
        lowerStyle.Triggers.Add(lowerTrigger);

        var upperStyle = new Style(typeof(TriggerProbeElement));
        var upperTrigger = new Trigger
        {
            Property = TriggerProbeElement.AltFlagProperty,
            Value = true
        };
        upperTrigger.Setters.Add(new Setter(TriggerProbeElement.TokenProperty, "UpperTrigger"));
        upperStyle.Triggers.Add(upperTrigger);

        var element = new TriggerProbeElement();
        lowerStyle.Apply(element);
        upperStyle.Apply(element);

        element.SetValue(TriggerProbeElement.AltFlagProperty, true);
        element.SetValue(TriggerProbeElement.FlagProperty, true);
        Assert.Equal("UpperTrigger", element.GetValue(TriggerProbeElement.TokenProperty));

        element.SetValue(TriggerProbeElement.AltFlagProperty, false);
        Assert.Equal("LowerTrigger", element.GetValue(TriggerProbeElement.TokenProperty));

        upperStyle.Remove(element);
        lowerStyle.Remove(element);
    }

    [Fact]
    public void SharedBindingTrigger_ShouldAttachSafelyAcrossConcurrentElements()
    {
        var style = new Style(typeof(TriggerProbeElement));
        var trigger = new Trigger
        {
            Property = TriggerProbeElement.FlagProperty,
            Value = true
        };
        trigger.Setters.Add(new Setter(
            TriggerProbeElement.TokenProperty,
            new Binding(nameof(BindingProbe.Token))));
        style.Triggers.Add(trigger);
        style.Seal();

        var values = new string?[64];
        Parallel.For(0, values.Length, index =>
        {
            var expected = $"value-{index}";
            var element = new TriggerProbeElement
            {
                DataContext = new BindingProbe { Token = expected }
            };
            element.SetValue(TriggerProbeElement.FlagProperty, true);
            element.Style = style;
            values[index] = element.GetValue(TriggerProbeElement.TokenProperty) as string;
        });

        for (var index = 0; index < values.Length; index++)
        {
            Assert.Equal($"value-{index}", values[index]);
        }
    }

    [Fact]
    public void LocalValue_ShouldOutrankStyleTrigger()
    {
        var element = new TriggerProbeElement();
        element.Style = BuildStyle();
        element.SetValue(TriggerProbeElement.FlagProperty, true);

        element.SetValue(TriggerProbeElement.TokenProperty, "Local");
        Assert.Equal("Local", element.GetValue(TriggerProbeElement.TokenProperty));
        Assert.Equal(BaseValueSource.Local, DependencyPropertyHelper.GetValueSource(element, TriggerProbeElement.TokenProperty).BaseValueSource);

        element.ClearValue(TriggerProbeElement.TokenProperty);
        Assert.Equal("Flag", element.GetValue(TriggerProbeElement.TokenProperty));
        Assert.Equal(BaseValueSource.StyleTrigger, DependencyPropertyHelper.GetValueSource(element, TriggerProbeElement.TokenProperty).BaseValueSource);
    }

    private static Style BuildStyle()
    {
        var style = new Style(typeof(TriggerProbeElement));
        style.Setters.Add(new Setter(TriggerProbeElement.TokenProperty, "Style"));

        var trigger1 = new Trigger
        {
            Property = TriggerProbeElement.FlagProperty,
            Value = true
        };
        trigger1.Setters.Add(new Setter(TriggerProbeElement.TokenProperty, "Flag"));
        style.Triggers.Add(trigger1);

        var trigger2 = new Trigger
        {
            Property = TriggerProbeElement.AltFlagProperty,
            Value = true
        };
        trigger2.Setters.Add(new Setter(TriggerProbeElement.TokenProperty, "Alt"));
        style.Triggers.Add(trigger2);

        return style;
    }

    private sealed class TriggerProbeElement : FrameworkElement
    {
        public static readonly DependencyProperty TokenProperty =
            DependencyProperty.Register(
                "Token",
                typeof(string),
                typeof(TriggerProbeElement),
                new PropertyMetadata("Default"));

        public static readonly DependencyProperty FlagProperty =
            DependencyProperty.Register(
                "Flag",
                typeof(bool),
                typeof(TriggerProbeElement),
                new PropertyMetadata(false));

        public static readonly DependencyProperty AltFlagProperty =
            DependencyProperty.Register(
                "AltFlag",
                typeof(bool),
                typeof(TriggerProbeElement),
                new PropertyMetadata(false));
    }

    private sealed class BindingProbe
    {
        public string? Token { get; init; }
    }
}
