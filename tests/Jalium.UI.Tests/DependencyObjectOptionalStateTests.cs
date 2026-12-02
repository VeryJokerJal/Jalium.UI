using System.Runtime.CompilerServices;
using Jalium.UI.Data;
using Xunit.Abstractions;

namespace Jalium.UI.Tests;

public sealed class DependencyObjectOptionalStateTests(ITestOutputHelper output)
{
    private static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        "OptionalStateValue", typeof(double), typeof(Probe), new PropertyMetadata(0d));
    private static readonly DependencyProperty MiddleProperty = DependencyProperty.Register(
        "OptionalStateMiddle", typeof(double), typeof(Probe), new PropertyMetadata(0d));
    private static readonly DependencyProperty TailProperty = DependencyProperty.Register(
        "OptionalStateTail", typeof(double), typeof(Probe), new PropertyMetadata(0d));

    [Fact]
    public void ReactivateBindings_PreservesSnapshotDuringNestedRebinding()
    {
        static Binding From(ValueSource source) =>
            new(nameof(ValueSource.Value)) { Source = source, Mode = BindingMode.OneWay };

        var owner = new Probe();
        var nested = new Probe();
        var trigger = new ValueSource { Value = 1 };
        var original = new ValueSource { Value = 2 };
        var replacement = new ValueSource { Value = 3 };
        var tail = new ValueSource { Value = 4 };
        owner.SetBinding(ValueProperty, From(trigger));
        var retired = owner.SetBinding(MiddleProperty, From(original));
        owner.SetBinding(TailProperty, From(tail));
        nested.SetBinding(ValueProperty, From(trigger));
        nested.SetBinding(MiddleProperty, From(original));
        nested.SetBinding(TailProperty, From(tail));

        BindingExpressionBase? current = null;
        owner.PropertyChangedInternal += (property, _, _) =>
        {
            if (property != ValueProperty) return;
            current = owner.SetBinding(MiddleProperty, From(replacement));
            nested.ReactivateBindings();
            replacement.Value = 8;
        };

        trigger.Value = 5;
        original.Value = 6;
        tail.Value = 7;
        owner.ReactivateBindings();

        Assert.NotNull(current);
        Assert.Same(current, owner.GetBindingExpression(MiddleProperty));
        Assert.False(retired.IsActive);
        Assert.Equal(3d, owner.GetValue(MiddleProperty));
        Assert.Equal(7d, owner.GetValue(TailProperty));
        Assert.Equal(5d, nested.GetValue(ValueProperty));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ObjectsWithoutOptionalFeatures_StayWithinAllocationBudget(bool query)
    {
        var previousEpoch = DependencyObject.BeginBindingReactivationEpoch();
        try
        {
            var warmup = new Probe();
            if (query) QueryAndClearAbsentFeatures(warmup);
            const int count = 2_000;
            var retained = new Probe[count];
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int index = 0; index < count; index++)
            {
                var instance = new Probe();
                if (query) QueryAndClearAbsentFeatures(instance);
                retained[index] = instance;
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            output.WriteLine("Query={0}: {1} bytes/object.", query, allocated / count);
            Assert.InRange(allocated, 1, count * 80L);
            foreach (var instance in retained)
            {
                Assert.Equal(0d, instance.GetValue(ValueProperty));
                if (query) Assert.True(instance.WasBindingReactivationDoneInCurrentEpoch());
            }
        }
        finally { DependencyObject.EndBindingReactivationEpoch(previousEpoch); }
    }

    private static void QueryAndClearAbsentFeatures(Probe instance)
    {
        _ = instance.GetValue(ValueProperty);
        _ = instance.GetValueSourceInternal(ValueProperty);
        _ = instance.HasLocalOrAnimatedValue(ValueProperty);
        _ = instance.GetBindingExpression(ValueProperty);
        _ = instance.GetBindingExpressionsInternal();
        instance.ClearBinding(ValueProperty);
        instance.ClearAllBindings();
        instance.ClearAnimatedValue(ValueProperty);
        instance.DiscardAllAnimatedValues();
        instance.ClearAllCssAnimatedValues();
        instance.SetBindingMentor(null);
        instance.ReactivateBindings();
        instance.PropertyChangedInternal -= null;
        instance.CssCornerRadiusPresentationChanged -= null;
        instance.CssBorderPresentationChanged -= null;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Events_PreserveDuplicatesOrderRemovalAndReentrantSubscriptions(int kind)
    {
        var owner = new Probe();
        var calls = new List<string>();
        var third = new Listener(() => calls.Add("third"));
        var second = new Listener(() => calls.Add("second"));
        var retained = new Listener(() => calls.Add("retained"));
        bool update = true;
        var first = new Listener(() =>
        {
            calls.Add("first");
            if (!update) return;
            update = false;
            Subscribe(owner, kind, third);
            Unsubscribe(owner, kind, second);
        });
        Subscribe(owner, kind, first);
        Subscribe(owner, kind, first);
        Subscribe(owner, kind, second);
        Subscribe(owner, kind, retained);
        Unsubscribe(owner, kind, first);
        Raise(owner, kind, 1);
        Assert.Equal(new[] { "first", "second", "retained" }, calls);
        calls.Clear();
        Raise(owner, kind, 2);
        Assert.Equal(new[] { "first", "retained", "third" }, calls);
        Unsubscribe(owner, kind, first);
        Unsubscribe(owner, kind, third);
        Unsubscribe(owner, kind, retained);
        calls.Clear();
        Raise(owner, kind, 3);
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ConcurrentEventSubscription_DoesNotLoseHandlers(int kind)
    {
        for (int repeat = 0; repeat < 8; repeat++)
        {
            var owner = new Probe();
            int calls = 0;
            var listeners = Enumerable.Range(0, 64)
                .Select(_ => new Listener(() => Interlocked.Increment(ref calls))).ToArray();
            Parallel.For(0, listeners.Length, index => Subscribe(owner, kind, listeners[index]));
            Raise(owner, kind, 1);
            Assert.Equal(listeners.Length, calls);
            Parallel.For(0, listeners.Length, index => Unsubscribe(owner, kind, listeners[index]));
            Raise(owner, kind, 2);
            Assert.Equal(listeners.Length, calls);
        }
    }

    [Fact]
    public void PropertyChanged_RemovesTheLastMatchingMulticastSequence()
    {
        var owner = new Probe();
        var calls = new List<int>();
        var first = new Listener(() => calls.Add(1)).PropertyCallback;
        var second = new Listener(() => calls.Add(2)).PropertyCallback;
        var separator = new Listener(() => calls.Add(3)).PropertyCallback;
        var combined = first + second;

        owner.PropertyChangedInternal += combined;
        owner.AddBindingPropertyChangedHandler(separator);
        owner.PropertyChangedInternal += combined;
        owner.PropertyChangedInternal -= combined;
        Raise(owner, 0, 1);
        Assert.Equal(new[] { 1, 2, 3 }, calls);

        owner.PropertyChangedInternal -= combined;
        calls.Clear();
        Raise(owner, 0, 2);
        Assert.Equal(new[] { 3 }, calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void RemovedEventHandler_DoesNotKeepSubscriberAlive(int kind)
    {
        var owner = new Probe();
        var subscriber = AttachAndRemove(owner, kind);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(subscriber.IsAlive);
        GC.KeepAlive(owner);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference AttachAndRemove(Probe owner, int kind)
    {
        var subscriber = new Subscriber();
        var listener = new Listener(subscriber.Signal);
        Subscribe(owner, kind, listener);
        Unsubscribe(owner, kind, listener);
        return new WeakReference(subscriber);
    }

    private static void Subscribe(Probe owner, int kind, Listener listener)
    {
        if (kind == 0) owner.PropertyChangedInternal += listener.PropertyCallback;
        else if (kind == 1) owner.CssCornerRadiusPresentationChanged += listener.Callback;
        else if (kind == 3) owner.AddBindingPropertyChangedHandler(listener.PropertyCallback);
        else owner.CssBorderPresentationChanged += listener.Callback;
    }

    private static void Unsubscribe(Probe owner, int kind, Listener listener)
    {
        if (kind is 0 or 3) owner.PropertyChangedInternal -= listener.PropertyCallback;
        else if (kind == 1) owner.CssCornerRadiusPresentationChanged -= listener.Callback;
        else owner.CssBorderPresentationChanged -= listener.Callback;
    }

    private static void Raise(Probe owner, int kind, int value)
    {
        if (kind is 0 or 3) owner.SetValue(ValueProperty, (double)value);
        else if (kind == 1) owner.NotifyCssCornerRadiusPresentationChanged();
        else owner.NotifyCssBorderPresentationChanged();
    }

    private sealed class Listener
    {
        public readonly Action Callback;
        public readonly Action<DependencyProperty, object?, object?> PropertyCallback;
        public Listener(Action callback)
        {
            Callback = callback;
            PropertyCallback = (_, _, _) => callback();
        }
    }

    private sealed class Subscriber { public void Signal() { } }
    private sealed class ValueSource { public double Value { get; set; } }
    private sealed class Probe : DependencyObject;
}
