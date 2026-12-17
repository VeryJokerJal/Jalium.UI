using System.Runtime.CompilerServices;
using System.Windows.Input;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Ribbon;
using Jalium.UI.Input;
using Xunit;

namespace Jalium.UI.Tests;

public sealed class CommandSubscriptionLifetimeTests
{
    [Theory]
    [InlineData("button")]
    [InlineData("menu")]
    [InlineData("split")]
    [InlineData("dialog")]
    [InlineData("nested")]
    public void SharedCommandDoesNotKeepDiscardedViewsAlive(string kind)
    {
        var command = new TestCommand();
        var discarded = CreateView(kind, command);
        Collect();
        Assert.False(discarded.IsAlive);
        command.Raise(command);
        GC.KeepAlive(command);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateView(string kind, ICommand command)
    {
        object view = kind switch
        {
            "button" => new Button { Content = new TextBlock(), Command = command },
            "menu" => new MenuItem { Command = command },
            "split" => new RibbonSplitButton { Command = command },
            "dialog" => new ContentDialog { PrimaryButtonCommand = command, SecondaryButtonCommand = command },
            "nested" => new XamlUICommand { Command = command },
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return new WeakReference(view);
    }

    [Fact]
    public void SharedCommandMatchesItsSourceEvenForNullOrForwardedSenders()
    {
        var a = new TestCommand();
        var b = new TestCommand();
        var first = new Button { Command = a };
        var second = new Button { Command = a };
        var other = new MenuItem { Command = b };
        Assert.Equal(1, a.Subscriptions);
        Collect();

        a.Allowed = b.Allowed = false;
        a.Raise(b);
        Assert.False(first.IsEnabled);
        Assert.False(second.IsEnabled);
        Assert.True(other.IsEnabled);
        b.Raise(null);
        Assert.False(other.IsEnabled);

        first.Command = b;
        a.Allowed = true;
        a.Raise(null);
        Assert.True(second.IsEnabled);
        Assert.False(first.IsEnabled);
        second.Command = null;
        Assert.Equal(0, a.Subscriptions);
        b.Allowed = true;
        b.Raise(b);
        Assert.True(first.IsEnabled);
        Assert.True(other.IsEnabled);
        first.Command = null;
        other.Command = null;
        Assert.Equal(0, b.Subscriptions);
    }

    [Fact]
    public void DuplicateRegistrationsSurviveRemovalAndCollection()
    {
        var command = new TestCommand();
        var counter = new Counter();
        AddAndRemoveDuplicate(command, counter);
        Collect();
        command.Raise(command);
        Assert.Equal(1, counter.Count);
        CanExecuteChangedEventManager.RemoveHandler(command, counter.OnChanged);
        Assert.Equal(0, command.Subscriptions);
    }

    [Fact]
    public void RemovingAnUnregisteredMethodDoesNotDropAnotherHandlerOnTheSameObject()
    {
        var command = new TestCommand();
        var counter = new Counter();
        RegisterAndRemoveDifferentMethod(command, counter);
        Collect();
        command.Raise(command);
        Assert.Equal(1, counter.Count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RegisterAndRemoveDifferentMethod(ICommand command, Counter counter)
    {
        CanExecuteChangedEventManager.AddHandler(command, counter.OnChanged);
        CanExecuteChangedEventManager.RemoveHandler(command, counter.Unused);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddAndRemoveDuplicate(ICommand command, Counter counter)
    {
        CanExecuteChangedEventManager.AddHandler(command, counter.OnChanged);
        CanExecuteChangedEventManager.AddHandler(command, counter.OnChanged);
        CanExecuteChangedEventManager.RemoveHandler(command, counter.OnChanged);
    }

    [Fact]
    public void NestedCommandReleasesOldSourceAndRefreshesLiveButton()
    {
        var a = new TestCommand();
        var b = new TestCommand { Allowed = false };
        var wrapper = new XamlUICommand { Command = a };
        var button = new Button { Command = wrapper };
        Assert.True(button.IsEnabled);
        wrapper.Command = b;
        Assert.False(button.IsEnabled);
        Assert.Equal(0, a.Subscriptions);
        Collect();
        b.Allowed = true;
        b.Raise(null);
        Assert.True(button.IsEnabled);
    }

    [Fact]
    public void GlobalRequeryDoesNotRootCommandWhenItForwardsSubscriptions()
    {
        var hub = new TestCommand();
        var discarded = CreateForwardingCommand(hub);
        Collect();
        Assert.False(discarded.IsAlive);
        hub.Raise(null);
        GC.KeepAlive(hub);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateForwardingCommand(TestCommand hub)
    {
        var source = new ForwardingCommand(hub);
        var button = new Button { Command = source };
        GC.KeepAlive(button);
        return new WeakReference(source);
    }

    private static void Collect()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    private sealed class Counter
    {
        public int Count;
        public void OnChanged(object? sender, EventArgs args) => Count++;
        public void Unused(object? sender, EventArgs args) => throw new InvalidOperationException();
    }

    private sealed class TestCommand : ICommand
    {
        public bool Allowed = true;
        public event EventHandler? CanExecuteChanged;
        public int Subscriptions => CanExecuteChanged?.GetInvocationList().Length ?? 0;
        public void Raise(object? sender) => CanExecuteChanged?.Invoke(sender, EventArgs.Empty);
        public bool CanExecute(object? parameter) => Allowed;
        public void Execute(object? parameter) { }
    }

    private sealed class ForwardingCommand(TestCommand hub) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add => hub.CanExecuteChanged += value;
            remove => hub.CanExecuteChanged -= value;
        }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) { }
    }
}
