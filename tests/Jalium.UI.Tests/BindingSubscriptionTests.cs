using System.ComponentModel;
using System.Globalization;
using Jalium.UI.Controls;
using Jalium.UI.Data;
using Jalium.UI.Markup;

namespace Jalium.UI.Tests;

public sealed class BindingSubscriptionTests
{
    [Fact]
    public void SourceConverterAndParameterStayLiveUntilTheBindingIsCleared()
    {
        var source = new LabelPart("A");
        var converter = new LabelConverter();
        var parameter = new LabelPart("B");
        var target = new TextBlock();
        target.SetBinding(TextBlock.TextProperty, new Binding(nameof(LabelPart.Text))
        {
            Source = source,
            Converter = converter,
            ConverterParameter = parameter,
            Mode = BindingMode.OneWay
        });
        Assert.Equal("A-B", target.Text);

        // Weak event managers must still have a live delegate for each subscription.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        source.Text = "C";
        Assert.Equal("C-B", target.Text);
        converter.Text = "/";
        Assert.Equal("C/B", target.Text);
        parameter.Text = "D";
        Assert.Equal("C/D", target.Text);

        target.ClearBinding(TextBlock.TextProperty);
        var calls = converter.Calls;
        source.Text = "E";
        converter.Text = " ";
        parameter.Text = "F";
        Assert.Equal(calls, converter.Calls);
        GC.KeepAlive(target);
    }

    [Fact]
    public void ValidationErrorsObtainedBeforeFirstErrorRemainALiveView()
    {
        var target = new TextBlock();
        var expression = target.SetBinding(TextBlock.TextProperty, new Binding(nameof(LabelPart.Text))
        {
            Source = new LabelPart("A")
        });
        var errors = expression.ValidationErrors;
        Assert.Empty(errors);
        Assert.Null(expression.ValidationError);
        var error = new ValidationError("invalid");
        expression.AddValidationErrorState(error);
        Assert.Same(error, Assert.Single(errors));
        Assert.Same(error, expression.ValidationError);
        expression.SetValidationErrorState(false);
        Assert.Empty(errors);
        expression.AddValidationErrorState(error);
        expression.ClearValidationErrorState();
        Assert.Empty(errors);
        Assert.Null(expression.ValidationError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TemplateListenersFollowRepeatedParentChangesAndDetachIndividually(bool deferred)
    {
        var a = new TextBlock { Text = "A" };
        var b = new TextBlock { Text = "B" };
        var children = Enumerable.Range(0, 12).Select(_ => new TextBlock()).ToArray();
        foreach (var child in children)
        {
            BindingBase binding = deferred
                ? new DeferredTemplateBinding(nameof(TextBlock.Text))
                : new TemplateBinding(TextBlock.TextProperty);
            child.SetBinding(TextBlock.TextProperty, binding);
            child.SetTemplatedParent(a);
        }

        for (var i = 0; i < 4; i++)
        {
            foreach (var child in children.Skip(2))
                child.SetTemplatedParent(b);
            a.Text = $"first {i}";
            b.Text = $"second {i}";
            Assert.All(children.Take(2), child => Assert.Equal(a.Text, child.Text));
            Assert.All(children.Skip(2), child => Assert.Equal(b.Text, child.Text));

            foreach (var child in children.Skip(2))
                child.SetTemplatedParent(a);
            b.Text = "detached";
            Assert.All(children, child => Assert.Equal(a.Text, child.Text));
        }

        children[3].ClearBinding(TextBlock.TextProperty);
        children[3].Text = "local";
        a.Text = "final";
        Assert.Equal("local", children[3].Text);
        Assert.All(children.Where((_, i) => i != 3), child => Assert.Equal("final", child.Text));
    }

    private class LabelPart(string text) : INotifyPropertyChanged
    {
        public string Text
        {
            get => text;
            set
            {
                text = value;
                PropertyChanged?.Invoke(this, new(nameof(Text)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class LabelConverter() : LabelPart("-"), IValueConverter
    {
        public int Calls { get; private set; }

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            Calls++;
            return $"{value}{Text}{((LabelPart)parameter!).Text}";
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
