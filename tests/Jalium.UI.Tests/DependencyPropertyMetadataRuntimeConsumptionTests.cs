namespace Jalium.UI.Tests;

public sealed class DependencyPropertyMetadataRuntimeConsumptionTests
{
    [Fact]
    public void DerivedMetadataCoerceCallbackParticipatesInEffectiveValue()
    {
        var element = new CoercingElement();

        element.SetValue(CoerceOwner.ValueProperty, 4);
        element.ResetCoerceInvocationCount();

        Assert.Equal(5, element.GetValue(CoerceOwner.ValueProperty));
        Assert.Equal(1, element.CoerceInvocationCount);
    }

    [Fact]
    public void ConditionalCoercionOnReadHonorsFeatureStateAndDerivedMetadata()
    {
        var element = new ConditionalCoercionOwner();
        var property = ConditionalCoercionOwner.ValueProperty;
        element.SetValue(property, 4);
        element.CoerceCalls = 0;

        Assert.Equal(4, element.GetValue(property));
        Assert.Equal(0, element.CoerceCalls);

        element.IsCoercionActive = true;
        Assert.Equal(5, element.GetValue(property));
        Assert.Equal(1, element.CoerceCalls);

        element.IsCoercionActive = false;
        Assert.Equal(4, element.GetValue(property));
        Assert.Equal(1, element.CoerceCalls);

        var derived = new ConditionalCoercionDerived();
        derived.SetValue(property, 4);
        Assert.Equal(14, derived.GetValue(property));
    }

    [Fact]
    public void DerivedFrameworkMetadataCanEnableInheritance()
    {
        var parent = new InheritingElement();
        var child = new InheritingElement();
        parent.Attach(child);
        parent.SetValue(InheritanceOwner.ValueProperty, 42);

        Assert.Equal(42, child.GetValue(InheritanceOwner.ValueProperty));
    }

    private class CoerceOwner : FrameworkElement
    {
        internal static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
            "RuntimeMetadataCoerceValue",
            typeof(int),
            typeof(CoerceOwner),
            new PropertyMetadata(0));
    }

    private sealed class CoercingElement : CoerceOwner
    {
        static CoercingElement()
        {
            ValueProperty.OverrideMetadata(
                typeof(CoercingElement),
                new PropertyMetadata(0, null, static (owner, value) =>
                {
                    ((CoercingElement)owner).CoerceInvocationCount++;
                    return (int)value! + 1;
                }));
        }

        internal int CoerceInvocationCount { get; private set; }

        internal void ResetCoerceInvocationCount() => CoerceInvocationCount = 0;
    }

    private class ConditionalCoercionOwner : FrameworkElement
    {
        internal static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
            "RuntimeConditionalCoercionValue", typeof(int), typeof(ConditionalCoercionOwner),
            new PropertyMetadata(0, null, static (element, value) =>
            {
                var owner = (ConditionalCoercionOwner)element;
                owner.CoerceCalls++;
                return owner.IsCoercionActive ? (int)value! + 1 : value;
            })).SetDefaultCoercionCondition(static owner => ((ConditionalCoercionOwner)owner).IsCoercionActive);

        internal bool IsCoercionActive { get; set; }
        internal int CoerceCalls { get; set; }
    }

    private sealed class ConditionalCoercionDerived : ConditionalCoercionOwner
    {
        static ConditionalCoercionDerived() =>
            ValueProperty.OverrideMetadata(typeof(ConditionalCoercionDerived),
                new PropertyMetadata(0, null, static (_, value) => (int)value! + 10));
    }

    private class InheritanceOwner : FrameworkElement
    {
        internal static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
            "RuntimeMetadataInheritedValue",
            typeof(int),
            typeof(InheritanceOwner),
            new FrameworkPropertyMetadata(0));
    }

    private sealed class InheritingElement : InheritanceOwner
    {
        static InheritingElement()
        {
            ValueProperty.OverrideMetadata(
                typeof(InheritingElement),
                new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.Inherits));
        }

        internal void Attach(InheritingElement child) => AddVisualChild(child);
    }
}
