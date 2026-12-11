using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Data;
using Jalium.UI.Markup;

namespace Jalium.UI.Tests;

public class TemplateBindingPrecedenceTests
{
    [Fact]
    public void TemplateBinding_ShouldWriteParentTemplateLayer_NotLocal()
    {
        var control = new TemplateProbeControl
        {
            Width = 200,
            Height = 32,
            Tag = "First"
        };

        control.Template = BuildTemplate();
        control.Measure(new Size(300, 100));
        control.Arrange(new Rect(0, 0, 300, 100));

        var textBlock = Assert.IsType<TextBlock>(control.GetVisualChild(0));
        Assert.Equal("First", textBlock.Text);
        Assert.False(textBlock.HasLocalValue(TextBlock.TextProperty));
        Assert.Equal(BaseValueSource.ParentTemplate, DependencyPropertyHelper.GetValueSource(textBlock, TextBlock.TextProperty).BaseValueSource);

        control.Tag = "Second";
        Assert.Equal("Second", textBlock.Text);
        Assert.Equal(BaseValueSource.ParentTemplate, DependencyPropertyHelper.GetValueSource(textBlock, TextBlock.TextProperty).BaseValueSource);
    }

    [Fact]
    public void TemplateTrigger_ShouldOverrideTemplateLiteralValue()
    {
        var control = new TemplateProbeControl
        {
            Width = 200,
            Height = 32,
            Tag = "On",
            Template = BuildTemplateWithTrigger()
        };

        control.Measure(new Size(300, 100));
        control.Arrange(new Rect(0, 0, 300, 100));

        var textBlock = Assert.IsType<TextBlock>(control.GetVisualChild(0));
        Assert.Equal("Triggered", textBlock.Text);
        // TargetName 指向模板内具名部件的 trigger 是 WPF 的 ParentTemplateTrigger 级
        // （模板对自己生成物的支配），优先级仅次于 local。
        Assert.Equal(BaseValueSource.ParentTemplateTrigger, DependencyPropertyHelper.GetValueSource(textBlock, TextBlock.TextProperty).BaseValueSource);

        control.Tag = "Off";
        Assert.Equal("Base", textBlock.Text);
        Assert.Equal(BaseValueSource.ParentTemplate, DependencyPropertyHelper.GetValueSource(textBlock, TextBlock.TextProperty).BaseValueSource);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearingALocalOverridePreservesTheTemplateBinding(bool deferred)
    {
        var (parent, child) = CreateTemplatedControl("First", deferred);
        var expression = BindingOperations.GetBindingExpressionBase(child, TextBlock.TextProperty);
        Assert.NotNull(expression);
        child.Text = "Local";
        parent.Tag = "Second";
        Assert.Equal("Local", child.Text);

        child.ClearValue(TextBlock.TextProperty);

        Assert.Equal("Second", child.Text);
        Assert.False(child.HasLocalValue(TextBlock.TextProperty));
        Assert.Same(expression, BindingOperations.GetBindingExpressionBase(child, TextBlock.TextProperty));
        Assert.Equal(BaseValueSource.ParentTemplate,
            DependencyPropertyHelper.GetValueSource(child, TextBlock.TextProperty).BaseValueSource);
        parent.Tag = "Third";
        Assert.Equal("Third", child.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitClearBindingRemovesTheTemplateExpressionAndItsValue(bool deferred)
    {
        var (parent, child) = CreateTemplatedControl("First", deferred);

        BindingOperations.ClearBinding(child, TextBlock.TextProperty);

        Assert.Null(BindingOperations.GetBindingExpressionBase(child, TextBlock.TextProperty));
        Assert.Equal(string.Empty, child.Text);
        Assert.Equal(BaseValueSource.Default,
            DependencyPropertyHelper.GetValueSource(child, TextBlock.TextProperty).BaseValueSource);
        parent.Tag = "Second";
        Assert.Equal(string.Empty, child.Text);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ClearingLocalValuesPreservesStandaloneTemplateBindings(int declaration)
    {
        var parent = new Control { Tag = "First" };
        var child = new TextBlock();
        child.SetTemplatedParent(parent);
        if (declaration == 0)
            child.SetTemplateBinding(TextBlock.TextProperty, FrameworkElement.TagProperty);
        else if (declaration == 1)
            child.SetBinding(TextBlock.TextProperty, new DeferredTemplateBinding(nameof(FrameworkElement.Tag)));
        else
            child.SetBinding(TextBlock.TextProperty, new Binding(nameof(FrameworkElement.Tag))
            {
                RelativeSource = RelativeSource.TemplatedParent,
                TemplateSourceProperty = FrameworkElement.TagProperty,
                Mode = BindingMode.OneWay,
            });
        var expression = BindingOperations.GetBindingExpressionBase(child, TextBlock.TextProperty);
        Assert.Equal("First", child.Text);
        child.Text = "Local";
        parent.Tag = "Second";
        Assert.Equal("Local", child.Text);

        child.ClearValue(TextBlock.TextProperty);

        Assert.Equal("Second", child.Text);
        Assert.Same(expression, BindingOperations.GetBindingExpressionBase(child, TextBlock.TextProperty));
        Assert.Equal(BaseValueSource.ParentTemplate,
            DependencyPropertyHelper.GetValueSource(child, TextBlock.TextProperty).BaseValueSource);
        BindingOperations.ClearBinding(child, TextBlock.TextProperty);
        Assert.Equal(string.Empty, child.Text);
        parent.Tag = "Third";
        Assert.Equal(string.Empty, child.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InheritedContextRefresh_ReplacesCurrentValue(bool deferred)
    {
        var value = new string('a', 4);
        var (parent, child) = CreateTemplatedControl(value, deferred);
        Assert.Same(value, child.Text);

        child.SetCurrentValue(TextBlock.TextProperty, "Temporary");
        Assert.Equal("Temporary", child.Text);

        parent.DataContext = new object();

        Assert.Same(value, child.Text);
        Assert.Equal(BaseValueSource.ParentTemplate,
            DependencyPropertyHelper.GetValueSource(child, TextBlock.TextProperty).BaseValueSource);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InheritedContextRefresh_PreservesEqualSourceIdentityAndObservers(bool deferred)
    {
        var value = new string('a', 4);
        var (parent, child) = CreateTemplatedControl(value, deferred);
        int invalidations = 0;
        child.ValueSourceInvalidatedInternal += property =>
        {
            if (property == TextBlock.TextProperty)
                invalidations++;
        };

        var updatedValue = new string('a', 4);
        parent.Tag = updatedValue;
        Assert.Same(value, child.Text);

        parent.DataContext = new object();

        Assert.Same(updatedValue, child.Text);
        Assert.True(invalidations > 0);

        invalidations = 0;
        parent.DataContext = new object();
        Assert.True(invalidations > 0);
    }

    private static (Control Parent, TextBlock Child) CreateTemplatedControl(string value, bool deferred)
    {
        var parent = new TemplateProbeControl
        {
            Template = BuildTemplate(deferred),
            DataContext = new object(),
            Tag = value
        };
        parent.Measure(new Size(200, 50));
        parent.Arrange(new Rect(0, 0, 200, 50));
        return (parent, Assert.IsType<TextBlock>(parent.GetVisualChild(0)));
    }

    private static ControlTemplate BuildTemplate(bool deferred = false)
    {
        var template = new ControlTemplate(typeof(TemplateProbeControl));
        template.SetVisualTree(() =>
        {
            var text = new TextBlock();
            if (deferred)
            {
                text.SetBinding(TextBlock.TextProperty, new DeferredTemplateBinding(nameof(FrameworkElement.Tag)));
            }
            else
            {
                text.SetTemplateBinding(TextBlock.TextProperty, FrameworkElement.TagProperty);
            }

            return text;
        });
        return template;
    }

    private static ControlTemplate BuildTemplateWithTrigger()
    {
        var template = new ControlTemplate(typeof(TemplateProbeControl));
        template.SetVisualTree(() =>
        {
            return new TextBlock
            {
                Name = "PART_Text",
                Text = "Base"
            };
        });

        var trigger = new Trigger
        {
            Property = FrameworkElement.TagProperty,
            Value = "On"
        };
        trigger.Setters.Add(new Setter
        {
            TargetName = "PART_Text",
            Property = TextBlock.TextProperty,
            Value = "Triggered"
        });
        template.Triggers.Add(trigger);

        return template;
    }

    private sealed class TemplateProbeControl : Control
    {
    }
}
