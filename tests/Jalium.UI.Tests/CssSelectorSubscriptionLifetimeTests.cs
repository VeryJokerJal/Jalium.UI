using System.Runtime.CompilerServices;
using Jalium.UI.Styling;

namespace Jalium.UI.Tests;

public sealed class CssSelectorSubscriptionLifetimeTests
{
    [Fact]
    public void ReusedSubscriptionsForgetPreviousTargetAndProperty()
    {
        var source = CssNode.Get(new DependencyObject());
        var first = CssNode.Get(new DependencyObject());
        var second = CssNode.Get(new DependencyObject());
        var firstDependent = CssSelectorDependencies.For(first);
        var secondDependent = CssSelectorDependencies.For(second);
        firstDependent.Observe(source, "First");
        firstDependent.Reset();
        secondDependent.Observe(source, "Second");

        CssSelectorDependencies.Source(source).Notify("First");
        Assert.False(first.IsCssEvaluationPending(false));
        Assert.False(second.IsCssEvaluationPending(false));
        CssSelectorDependencies.Source(source).Notify("Second");
        Assert.False(first.IsCssEvaluationPending(false));
        Assert.True(second.IsCssEvaluationPending(false));
        secondDependent.Reset();
        CssEvaluationScheduler.FlushIfPending(second.Dispatcher);
    }

    [Fact]
    public void DeadDependentsCanBeCollectedAndReplacedAfterFinalization()
    {
        var source = CssNode.Get(new DependencyObject());
        var observer = CssSelectorDependencies.Source(source);
        var weak = ObserveEphemeralNode(source);
        // Do not obtain a strong reference from the weak handle before forcing
        // collection: the Debug JIT may keep the discarded out-local alive.
        for (int i = 0; i < 3 && IsAlive(weak); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.False(weak.TryGetTarget(out _));
        observer.Notify("First");
        var live = CssNode.Get(new DependencyObject());
        var dependent = CssSelectorDependencies.For(live);
        for (int i = 0; i < 64; i++)
        {
            dependent.Observe(source, "Second");
            observer.Notify("Second");
            Assert.True(live.IsCssEvaluationPending(false));
            CssEvaluationScheduler.FlushIfPending(live.Dispatcher);
            dependent.Reset();
        }
        GC.KeepAlive(source);
        GC.KeepAlive(live);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAlive(WeakReference<CssNode> reference) => reference.TryGetTarget(out _);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<CssNode> ObserveEphemeralNode(CssNode source)
    {
        var node = CssNode.Get(new DependencyObject());
        CssSelectorDependencies.For(node).Observe(source, "First");
        return new(node);
    }
}
