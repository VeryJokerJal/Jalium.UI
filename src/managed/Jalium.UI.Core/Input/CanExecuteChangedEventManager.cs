using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Jalium.UI.Input;

/// <summary>
/// Provides weak subscriptions to <see cref="ICommand.CanExecuteChanged"/>.
/// </summary>
public sealed class CanExecuteChangedEventManager : WeakEventManager
{
    private static readonly CanExecuteChangedEventManager CurrentManager = new();
    private readonly ConditionalWeakTable<ICommand, EventHandler> _forwarders = new();

    private CanExecuteChangedEventManager()
    {
    }

    public static void AddHandler(ICommand source, EventHandler handler)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(handler);
        CurrentManager.ProtectedAddHandler(source, handler);
    }

    public static void RemoveHandler(ICommand source, EventHandler handler)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(handler);
        CurrentManager.ProtectedRemoveHandler(source, handler);
    }

    public static void AddListener(ICommand source, IWeakEventListener listener)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(listener);
        CurrentManager.ProtectedAddListener(source, listener);
    }

    public static void RemoveListener(ICommand source, IWeakEventListener listener)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(listener);
        CurrentManager.ProtectedRemoveListener(source, listener);
    }

    protected override void StartListening(object source)
    {
        // A command can forward a shared requery event with a null or unrelated
        // sender. Route by the original command without letting that global
        // event keep the command (and its owning ViewModel) alive.
        var command = (ICommand)source;
        var weak = new WeakReference<ICommand>(command);
        EventHandler forward = (_, args) =>
        {
            if (weak.TryGetTarget(out var owner))
                DeliverEvent(owner, args);
        };
        command.CanExecuteChanged += forward;
        // A command can itself store handlers weakly, e.g. RoutedCommand.
        _forwarders.Add(command, forward);
    }

    protected override void StopListening(object source)
    {
        var command = (ICommand)source;
        if (_forwarders.TryGetValue(command, out var forward))
        {
            command.CanExecuteChanged -= forward;
            _forwarders.Remove(command);
        }
    }
}
