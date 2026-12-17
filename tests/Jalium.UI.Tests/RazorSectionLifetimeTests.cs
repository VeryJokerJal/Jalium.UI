using System.Runtime.CompilerServices;
using Jalium.UI.Controls;
using Jalium.UI.Markup;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class RazorSectionLifetimeTests
{
    [Fact]
    public void LiveHostsReceiveFreshSectionsWithoutRootingDiscardedHosts()
    {
        var name = Guid.NewGuid().ToString();
        try
        {
            var first = new RazorSectionHost { SectionName = name };
            var discarded = CreateHost(name);
            RazorExpressionRegistry.RegisterSectionFactory(name, static () => new Border());
            var previous = Assert.IsType<Border>(first.Content);
            var second = new RazorSectionHost { SectionName = name };
            Assert.NotSame(previous, Assert.IsType<Border>(second.Content));

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.False(discarded.IsAlive);

            RazorExpressionRegistry.RegisterSectionFactory(name, static () => new Grid());
            Assert.NotSame(Assert.IsType<Grid>(first.Content), Assert.IsType<Grid>(second.Content));
            RazorExpressionRegistry.UnregisterSection(name);
            Assert.Null(first.Content);
            Assert.Null(second.Content);
        }
        finally
        {
            RazorExpressionRegistry.UnregisterSection(name);
        }
    }

    [Fact]
    public void UnregisteredFactoryIsNotReusedWhenCreatingNewHost()
    {
        var name = Guid.NewGuid().ToString();
        RazorExpressionRegistry.RegisterSectionFactory(name, static () => new Border());
        RazorExpressionRegistry.UnregisterSection(name);
        Assert.Null(new RazorSectionHost { SectionName = name }.Content);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateHost(string name) =>
        new(new RazorSectionHost { SectionName = name });
}
