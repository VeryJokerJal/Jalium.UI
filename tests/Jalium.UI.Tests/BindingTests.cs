using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Data;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Jalium.UI.Tests;

/// <summary>
/// 数据绑定测试
/// </summary>
public class BindingTests
{
    [Fact]
    public void Binding_OneWay_ShouldUpdateTarget()
    {
        // Arrange
        var source = new TestViewModel { Name = "Initial" };
        var target = new TestFrameworkElement();
        var binding = new Binding("Name") { Source = source };

        // Act
        target.SetBinding(TestFrameworkElement.TextProperty, binding);

        // Assert
        Assert.Equal("Initial", target.GetValue(TestFrameworkElement.TextProperty));
    }

    [Fact]
    public void Binding_OneWay_ShouldUpdateOnSourceChange()
    {
        // Arrange
        var source = new TestViewModel { Name = "Initial" };
        var target = new TestFrameworkElement();
        var binding = new Binding("Name") { Source = source };
        target.SetBinding(TestFrameworkElement.TextProperty, binding);

        // Act
        source.Name = "Updated";

        // Assert
        Assert.Equal("Updated", target.GetValue(TestFrameworkElement.TextProperty));
    }

    [Fact]
    public void Binding_FormerSourceStopsUpdatingARecycledTarget()
    {
        var first = new TestViewModel { Name = "First" };
        var second = new TestViewModel { Name = "Second" };
        var target = new TestFrameworkElement { DataContext = first };
        target.SetBinding(TestFrameworkElement.TextProperty, new Binding(nameof(TestViewModel.Name)));

        for (int i = 0; i < 3; i++)
        {
            target.DataContext = null;
            target.DataContext = second;
            Assert.Equal(second.Name, target.GetValue(TestFrameworkElement.TextProperty));

            first.Name = $"Former {i}";
            Assert.Equal(second.Name, target.GetValue(TestFrameworkElement.TextProperty));
            second.Name = $"Current {i}";
            Assert.Equal(second.Name, target.GetValue(TestFrameworkElement.TextProperty));
            target.DataContext = first;
            Assert.Equal(first.Name, target.GetValue(TestFrameworkElement.TextProperty));
        }
    }

    [Fact]
    public void Binding_DependencyPropertyListenerFollowsTheRecycledTarget()
    {
        var current = new TestFrameworkElement { Text = "First" };
        var former = new TestFrameworkElement { Text = "Second" };
        var target = new TestFrameworkElement { DataContext = current };
        var converter = new CountingConverter();
        target.SetBinding(TestFrameworkElement.TextProperty, new Binding(nameof(TestFrameworkElement.Text))
        {
            Converter = converter
        });

        for (int index = 0; index < 4; index++)
        {
            (current, former) = (former, current);
            target.DataContext = current;
            Assert.Equal(current.Text, target.Text);

            int transfers = converter.TransferCount;
            former.Text = $"Former {index}";
            Assert.Equal(transfers, converter.TransferCount);

            current.Text = $"Current {index}";
            Assert.Equal(transfers + 1, converter.TransferCount);
            Assert.Equal(current.Text, target.Text);
        }
    }

    [Fact]
    public void Binding_InheritedContextChangesTransferOnceBeforeNotifyingDescendants()
    {
        var first = new TestFrameworkElement { Text = "First" };
        var second = new TestFrameworkElement { Text = "Second" };
        var host = new StackPanel { DataContext = first };
        var target = new TestFrameworkElement();
        host.Children.Add(target);
        var observedValues = new List<string?>();
        target.DataContextChanged += (_, _) => observedValues.Add(target.Text);
        var converter = new CountingConverter();
        target.SetBinding(TestFrameworkElement.TextProperty, new Binding(nameof(TestFrameworkElement.Text))
        {
            Converter = converter
        });
        Assert.Equal("First", target.Text);
        int transfers = converter.TransferCount;

        host.DataContext = second;

        Assert.Equal(transfers + 1, converter.TransferCount);
        Assert.Equal("Second", target.Text);
        Assert.Equal("Second", Assert.Single(observedValues));
        first.Text = "Unbound";
        Assert.Equal(transfers + 1, converter.TransferCount);
        second.Text = "Current";
        Assert.Equal(transfers + 2, converter.TransferCount);
        Assert.Equal("Current", target.Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".")]
    public void Binding_WholeDependencyObjectFollowsDataContextWithoutWatchingItsProperties(string? path)
    {
        var first = new TestFrameworkElement { Text = "First" };
        var second = new TestFrameworkElement { Text = "Second" };
        var target = new TestFrameworkElement { DataContext = first };
        var binding = path is null ? new Binding() : new Binding(path);
        var expression = Assert.IsType<BindingExpression>(
            target.SetBinding(FrameworkElement.TagProperty, binding));
        var subscription = typeof(BindingExpression).GetField(
            "_dependencySourceSubscription", BindingFlags.Instance | BindingFlags.NonPublic)!;

        Assert.Same(first, target.Tag);
        Assert.Null(subscription.GetValue(expression));

        target.DataContext = second;
        first.Text = "Former item";
        second.Text = "Current item";
        Assert.Same(second, target.Tag);
        Assert.Null(subscription.GetValue(expression));
    }

    [Fact]
    public void Binding_DependencyPropertySourcesDoNotKeepARecycledTargetAlive()
    {
        var first = new TestFrameworkElement { Text = "First" };
        var second = new TestFrameworkElement { Text = "Second" };
        var target = BindAndRecycleTarget(first, second);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(target.IsAlive);
        first.Text = "Former source updated";
        second.Text = "Current source updated";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference BindAndRecycleTarget(TestFrameworkElement first, TestFrameworkElement second)
    {
        var target = new TestFrameworkElement { DataContext = first };
        target.SetBinding(TestFrameworkElement.TextProperty, new Binding(nameof(TestFrameworkElement.Text)));
        target.DataContext = second;
        return new WeakReference(target);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Binding_RebuildingTemplatesPrunesDeadCallbacksEvenWhenSourceNeverChanges(bool explicitSource)
    {
        var source = new TestFrameworkElement { Text = "Initial" };
        var live = BindText(source, explicitSource);
        var retired = WatchRetiredBinding(source, explicitSource);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(retired.Target.IsAlive);

        // No property change on the source to wake a dead weak subscription.
        var more = Enumerable.Range(0, 96).Select(_ => BindText(source, explicitSource)).ToArray();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(retired.Callback.IsAlive);
        source.Text = "Updated";
        Assert.Equal("Updated", live.Text);
        Assert.All(more, target => Assert.Equal("Updated", target.Text));
    }

    private static TestFrameworkElement BindText(TestFrameworkElement source, bool explicitSource)
    {
        var target = new TestFrameworkElement();
        var binding = new Binding(nameof(TestFrameworkElement.Text)) { Mode = BindingMode.OneWay };
        if (explicitSource) binding.Source = source;
        else target.DataContext = source;
        target.SetBinding(TestFrameworkElement.TextProperty, binding);
        return target;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Target, WeakReference Callback) WatchRetiredBinding(
        TestFrameworkElement source, bool explicitSource)
    {
        var target = BindText(source, explicitSource);
        var expression = target.GetBindingExpression(TestFrameworkElement.TextProperty);
        var subscription = typeof(BindingExpression).GetField(
            "_dependencySourceSubscription", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(expression);
        Assert.NotNull(subscription);
        return (new(target), new(subscription));
    }

    [Fact]
    public void Binding_PrunesRetiredPathsWithoutLosingLiveIntermediateSubscriptions()
    {
        var child = new TestFrameworkElement { Text = "First" };
        var source = new TestFrameworkElement { Child = child };
        TestFrameworkElement BindPath()
        {
            var target = new TestFrameworkElement();
            target.SetBinding(TestFrameworkElement.TextProperty, new Binding("Child.Text") { Source = source });
            return target;
        }

        var retained = BindPath();
        for (int i = 0; i < 96; ++i) BindPath();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var additional = Enumerable.Range(0, 96).Select(_ => BindPath()).ToArray();
        child.Text = "Updated";
        Assert.Equal("Updated", retained.Text);
        Assert.All(additional, target => Assert.Equal("Updated", target.Text));
        source.Child = new TestFrameworkElement { Text = "Replacement" };
        child.Text = "Former";
        Assert.Equal("Replacement", retained.Text);
        Assert.All(additional, target => Assert.Equal("Replacement", target.Text));
    }

    [Fact]
    public void Binding_LostFocusCommitsToTheCurrentSourceAfterRebinding()
    {
        var first = new TestViewModel { Name = "First" };
        var second = new TestViewModel { Name = "Second" };
        var target = new TestFrameworkElement { DataContext = first };
        target.SetBinding(TestFrameworkElement.TextProperty, new Binding(nameof(TestViewModel.Name))
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.LostFocus
        });

        target.DataContext = second;
        target.Text = "Edited";
        Assert.Equal("Second", second.Name);
        target.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent, target));
        Assert.Equal("Edited", second.Name);
        Assert.Equal("First", first.Name);
    }

    [Fact]
    public void Binding_ClearedDuringDataContextChanged_StaysInactive()
    {
        var target = new TestFrameworkElement
        {
            DataContext = new TestViewModel { Name = "Initial" }
        };
        target.DataContextChanged += (_, _) => BindingOperations.ClearBinding(target, TestFrameworkElement.TextProperty);
        target.SetBinding(TestFrameworkElement.TextProperty, new Binding(nameof(TestViewModel.Name)));
        var expression = Assert.IsType<BindingExpression>(target.GetBindingExpression(TestFrameworkElement.TextProperty));

        target.DataContext = new TestViewModel { Name = "Replacement" };

        Assert.False(expression.IsActive);
        Assert.False(BindingOperations.IsDataBound(target, TestFrameworkElement.TextProperty));
    }

    [Fact]
    public void Binding_OneTime_ShouldIgnoreNestedNotificationsAndResolveAReplacedContext()
    {
        var source = new TestViewModel { Name = "Initial" };
        var target = new TestFrameworkElement();
        target.SetBinding(TestFrameworkElement.TextProperty, new Binding("Child.Name") { Mode = BindingMode.OneTime });
        target.DataContext = new { Child = source };
        Assert.Equal("Initial", target.GetValue(TestFrameworkElement.TextProperty));
        source.Name = "Changed";
        Assert.Equal("Initial", target.GetValue(TestFrameworkElement.TextProperty));
        target.DataContext = new { Child = new TestViewModel { Name = "Replacement" } };
        Assert.Equal("Replacement", target.GetValue(TestFrameworkElement.TextProperty));
    }

    [Fact]
    public void Binding_OneTime_ShouldIgnoreDependencyPropertySourceChanges()
    {
        var source = new TestFrameworkElement();
        source.SetValue(TestFrameworkElement.TextProperty, "Initial");
        var target = new TestFrameworkElement();
        target.SetBinding(TestFrameworkElement.TextProperty, new Binding("Text") { Source = source, Mode = BindingMode.OneTime });
        source.SetValue(TestFrameworkElement.TextProperty, "Changed");
        Assert.Equal("Initial", target.GetValue(TestFrameworkElement.TextProperty));
    }

    [Fact]
    public void NestedDependencyBindingsDetachIndependentlyFromASharedSource()
    {
        var shared = new TestFrameworkElement { Text = "Shared" };
        var sources = Enumerable.Range(0, 5)
            .Select(_ => new TestFrameworkElement { Child = shared }).ToArray();
        var targets = sources.Select(source =>
        {
            var target = new TestFrameworkElement();
            target.SetBinding(TestFrameworkElement.TextProperty, new Binding("Child.Text")
            {
                Source = source,
                FallbackValue = "Missing",
            });
            return target;
        }).ToArray();
        Assert.All(targets, target => Assert.Equal("Shared", target.Text));

        var replacement = new TestFrameworkElement { Text = "Replacement" };
        sources[1].Child = replacement;
        sources[3].Child = null;
        targets[4].ClearBinding(TestFrameworkElement.TextProperty);
        shared.Text = "Updated";
        replacement.Text = "New value";

        Assert.Equal(new[] { "Updated", "New value", "Updated", "Missing", "" },
            targets.Select(target => target.Text));

        sources[3].Child = shared;
        shared.Text = "Reattached";
        Assert.Equal(new[] { "Reattached", "New value", "Reattached", "Reattached", "" },
            targets.Select(target => target.Text));
    }

    [Fact]
    public void Binding_TwoWay_ShouldUpdateSource()
    {
        // Arrange
        var source = new TestViewModel { Name = "Initial" };
        var target = new TestFrameworkElement();
        var binding = new Binding("Name")
        {
            Source = source,
            Mode = BindingMode.TwoWay
        };
        target.SetBinding(TestFrameworkElement.TextProperty, binding);

        // Act
        target.SetValue(TestFrameworkElement.TextProperty, "FromTarget");

        // Assert
        Assert.Equal("FromTarget", source.Name);
    }

    [Fact]
    public void Binding_WithConverter_ShouldConvertValue()
    {
        // Arrange
        var source = new TestViewModel { Count = 42 };
        var target = new TestFrameworkElement();
        var binding = new Binding("Count")
        {
            Source = source,
            Converter = new IntToStringConverter()
        };

        // Act
        target.SetBinding(TestFrameworkElement.TextProperty, binding);

        // Assert
        Assert.Equal("42", target.GetValue(TestFrameworkElement.TextProperty));
    }

    [Fact]
    public void Binding_WithoutConverter_ShouldConvertNonStringSourceToStringTarget()
    {
        var source = new TestViewModel { Count = 42 };
        var target = new TestFrameworkElement();
        var binding = new Binding("Count") { Source = source };

        target.SetBinding(TestFrameworkElement.TextProperty, binding);

        Assert.Equal("42", target.GetValue(TestFrameworkElement.TextProperty));

        source.Count = 108;
        Assert.Equal("108", target.GetValue(TestFrameworkElement.TextProperty));
    }

    [Fact]
    public void Binding_TwoWay_WithoutConverter_ShouldConvertStringTargetBackToIntSource()
    {
        var source = new TestViewModel { Count = 1 };
        var target = new TestFrameworkElement();
        var binding = new Binding("Count")
        {
            Source = source,
            Mode = BindingMode.TwoWay
        };

        target.SetBinding(TestFrameworkElement.TextProperty, binding);
        target.SetValue(TestFrameworkElement.TextProperty, "256");

        Assert.Equal(256, source.Count);
    }

    private class TestViewModel : INotifyPropertyChanged
    {
        private string _name = string.Empty;
        private int _count;

        public string Name
        {
            get => _name;
            set
            {
                _name = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        }

        public int Count
        {
            get => _count;
            set
            {
                _count = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private class TestFrameworkElement : FrameworkElement
    {
        public static readonly DependencyProperty ChildProperty =
            DependencyProperty.Register(nameof(Child), typeof(TestFrameworkElement), typeof(TestFrameworkElement));

        public TestFrameworkElement? Child
        {
            get => (TestFrameworkElement?)GetValue(ChildProperty);
            set => SetValue(ChildProperty, value);
        }

        public static readonly DependencyProperty TextProperty =
            DependencyProperty.Register("Text", typeof(string), typeof(TestFrameworkElement),
                new PropertyMetadata(string.Empty));
        public string? Text
        {
            get => (string?)GetValue(TextProperty);
            set => SetValue(TextProperty, value);
        }
    }

    private class IntToStringConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        {
            return value?.ToString();
        }

        public object? ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        {
            if (value is string str && int.TryParse(str, out var result))
                return result;
            return 0;
        }
    }

    private sealed class CountingConverter : IValueConverter
    {
        public int TransferCount { get; private set; }

        public object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        {
            TransferCount++;
            return value;
        }

        public object? ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
            => throw new NotSupportedException();
    }
}
