using System.Runtime.InteropServices;
using System.Windows.Input;
using Jalium.UI.Media;

namespace Jalium.UI.Input;

/// <summary>
/// Provides command related utility methods that register CommandBinding and InputBinding objects.
/// </summary>
public sealed class CommandManager
{
    private static readonly object s_routedRequeryLock = new();
    private static readonly List<WeakReference<RoutedCommand>> s_routedCommands = [];

    internal static void RegisterRoutedCommand(RoutedCommand command)
    {
        lock (s_routedRequeryLock)
            s_routedCommands.Add(new WeakReference<RoutedCommand>(command));
    }

    private CommandManager()
    {
    }

    private static readonly object _syncLock = new();
    private static readonly Dictionary<Type, List<CommandBinding>> _classCommandBindings = new();
    private static readonly Dictionary<Type, List<InputBinding>> _classInputBindings = new();

    /// <summary>
    /// Occurs when the command manager detects conditions that might change
    /// the ability of a command to execute.
    /// </summary>
    public static event EventHandler? RequerySuggested;

    /// <summary>
    /// Identifies the PreviewExecuted attached event.
    /// </summary>
    public static readonly RoutedEvent PreviewExecutedEvent = RoutedCommand.PreviewExecutedEvent;

    /// <summary>
    /// Identifies the Executed attached event.
    /// </summary>
    public static readonly RoutedEvent ExecutedEvent = RoutedCommand.ExecutedEvent;

    /// <summary>
    /// Identifies the PreviewCanExecute attached event.
    /// </summary>
    public static readonly RoutedEvent PreviewCanExecuteEvent = RoutedCommand.PreviewCanExecuteEvent;

    /// <summary>
    /// Identifies the CanExecute attached event.
    /// </summary>
    public static readonly RoutedEvent CanExecuteEvent = RoutedCommand.CanExecuteEvent;

    /// <summary>
    /// Forces the CommandManager to raise the RequerySuggested event.
    /// </summary>
    public static void InvalidateRequerySuggested()
    {
        List<RoutedCommand> commands = [];
        lock (s_routedRequeryLock)
        {
            for (int i = s_routedCommands.Count - 1; i >= 0; i--)
            {
                if (s_routedCommands[i].TryGetTarget(out var command))
                    commands.Add(command);
                else
                    s_routedCommands.RemoveAt(i);
            }
        }
        foreach (var command in commands)
            command.RaiseCanExecuteChanged();
        RequerySuggested?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// Registers a CommandBinding for a specified type.
    /// </summary>
    /// <param name="type">The type for which to register the command binding.</param>
    /// <param name="commandBinding">The command binding to register.</param>
    public static void RegisterClassCommandBinding(Type type, CommandBinding commandBinding)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(commandBinding);

        lock (_syncLock)
        {
            if (!_classCommandBindings.TryGetValue(type, out var bindings))
                _classCommandBindings[type] = bindings = [];
            bindings.Add(commandBinding);
        }

    }

    /// <summary>
    /// Registers an InputBinding for a specified type.
    /// </summary>
    /// <param name="type">The type for which to register the input binding.</param>
    /// <param name="inputBinding">The input binding to register.</param>
    public static void RegisterClassInputBinding(Type type, InputBinding inputBinding)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(inputBinding);

        lock (_syncLock)
        {
            if (!_classInputBindings.TryGetValue(type, out var bindings))
                _classInputBindings[type] = bindings = [];
            bindings.Add(inputBinding);
        }
    }

    /// <summary>
    /// Adds a handler for the PreviewExecuted attached event.
    /// </summary>
    public static void AddPreviewExecutedHandler(UIElement element, ExecutedRoutedEventHandler handler)
    {
        element?.AddHandler(PreviewExecutedEvent, handler);
    }

    /// <summary>
    /// Removes a handler for the PreviewExecuted attached event.
    /// </summary>
    public static void RemovePreviewExecutedHandler(UIElement element, ExecutedRoutedEventHandler handler)
    {
        element?.RemoveHandler(PreviewExecutedEvent, handler);
    }

    /// <summary>
    /// Adds a handler for the Executed attached event.
    /// </summary>
    public static void AddExecutedHandler(UIElement element, ExecutedRoutedEventHandler handler)
    {
        element?.AddHandler(ExecutedEvent, handler);
    }

    /// <summary>
    /// Removes a handler for the Executed attached event.
    /// </summary>
    public static void RemoveExecutedHandler(UIElement element, ExecutedRoutedEventHandler handler)
    {
        element?.RemoveHandler(ExecutedEvent, handler);
    }

    /// <summary>
    /// Adds a handler for the PreviewCanExecute attached event.
    /// </summary>
    public static void AddPreviewCanExecuteHandler(UIElement element, CanExecuteRoutedEventHandler handler)
    {
        element?.AddHandler(PreviewCanExecuteEvent, handler);
    }

    /// <summary>
    /// Removes a handler for the PreviewCanExecute attached event.
    /// </summary>
    public static void RemovePreviewCanExecuteHandler(UIElement element, CanExecuteRoutedEventHandler handler)
    {
        element?.RemoveHandler(PreviewCanExecuteEvent, handler);
    }

    /// <summary>
    /// Adds a handler for the CanExecute attached event.
    /// </summary>
    public static void AddCanExecuteHandler(UIElement element, CanExecuteRoutedEventHandler handler)
    {
        element?.AddHandler(CanExecuteEvent, handler);
    }

    /// <summary>
    /// Removes a handler for the CanExecute attached event.
    /// </summary>
    public static void RemoveCanExecuteHandler(UIElement element, CanExecuteRoutedEventHandler handler)
    {
        element?.RemoveHandler(CanExecuteEvent, handler);
    }

    private static TBinding[] GetClassBindings<TBinding>(Dictionary<Type, List<TBinding>> registry,
        Type type, bool newestFirst = false)
    {
        List<TBinding>? snapshot = null;
        lock (_syncLock)
        {
            for (Type? current = type; current != null; current = current.BaseType)
            {
                if (!registry.TryGetValue(current, out var bindings)) continue;
                snapshot ??= [];
                if (newestFirst)
                    for (int i = bindings.Count - 1; i >= 0; i--) snapshot.Add(bindings[i]);
                else snapshot.AddRange(bindings);
            }
        }
        return snapshot?.ToArray() ?? [];
    }

    internal static void InvokeCommandBindings(UIElement element, object sender, RoutedEventArgs args,
        CommandBindingCollection? instanceBindings)
    {
        if (args.Handled || !args.IsCommandInputCurrent) return;
        ICommand? command = args switch
        {
            CanExecuteRoutedEventArgs query when args.RoutedEvent == CanExecuteEvent || args.RoutedEvent == PreviewCanExecuteEvent => query.Command,
            ExecutedRoutedEventArgs execution when args.RoutedEvent == ExecutedEvent || args.RoutedEvent == PreviewExecutedEvent => execution.Command,
            _ => null
        };
        if (command == null) return;
        // Capture registrations before user handlers run, and release the lock
        // before any command or gesture callback can register another binding.
        var local = instanceBindings?.Cast<CommandBinding>().ToArray() ?? [];
        var inherited = GetClassBindings(_classCommandBindings, element.GetType());
        foreach (var binding in local.Concat(inherited))
        {
            if (args.Handled || !args.IsCommandInputCurrent) return;
            if (!ReferenceEquals(binding.Command, command)) continue;
            if (args is CanExecuteRoutedEventArgs query)
            {
                if (args.RoutedEvent == PreviewCanExecuteEvent) binding.OnPreviewCanExecute(sender, query);
                else binding.OnCanExecute(sender, query);
            }
            else if (args is ExecutedRoutedEventArgs execution)
            {
                if (args.RoutedEvent == PreviewExecutedEvent) binding.OnPreviewExecuted(sender, execution);
                else binding.OnExecuted(sender, execution);
            }
        }
    }

    /// <summary>
    /// Processes input for commands.
    /// </summary>
    /// <param name="element">The element that received the input.</param>
    /// <param name="args">The input event arguments.</param>
    /// <param name="isInputCurrent">Rechecks the caller's captured input lifetime.</param>
    /// <param name="keyBindingScope">Optional ancestor boundary for native key bindings.</param>
    /// <param name="commandRouteScope">Optional modal boundary for routed command events.</param>
    /// <returns>True if the input was processed by a command; otherwise, false.</returns>
    internal static bool ProcessInput(UIElement element, InputEventArgs args, Func<bool>? isInputCurrent = null,
        UIElement? keyBindingScope = null, UIElement? commandRouteScope = null)
    {
        var mouseInput = (args as MouseEventArgs)?.CommandInput;
        commandRouteScope ??= mouseInput?.CommandScope;
        var commandFocus = FocusService.FocusedElement;
        var inputTarget = mouseInput?.Target ?? element;
        var inputRoot = args is MouseEventArgs ? GetInputRoot(element) : null;
        var keyRoute = args is KeyEventArgs && keyBindingScope != null
            ? CaptureKeyBindingRoute(element, keyBindingScope) : null;
        var lifetime = new InputLifetime(element, isInputCurrent, mouseInput, commandFocus, inputRoot, keyRoute);
        if (!lifetime.IsCurrent()) return mouseInput != null;

        // Each node resolves its own instance/class bindings before moving to
        // an ancestor. The command target remains the original input target.
        ReadOnlySpan<Visual> owners = mouseInput != null
            ? mouseInput.OwnersAt(element)
            : keyRoute != null ? CollectionsMarshal.AsSpan(keyRoute) : [element];
        if (owners.IsEmpty) return false;
        foreach (var visual in owners)
        {
            if (visual is not UIElement owner) continue;
            var candidate = FindInputCommand(owner, args, in lifetime);
            if (!lifetime.IsCurrent()) return true;
            if (candidate.Command == null) continue;
            var target = candidate.Command is RoutedCommand ? candidate.Target ?? inputTarget : inputTarget;
            var commandCurrent = CaptureCommandLifetime(target, commandRouteScope, lifetime.IsCurrent);
            if (!commandCurrent()) return true;
            bool canExecute;
            bool continueRouting = false;
            if (candidate.Command is RoutedCommand routed)
                canExecute = routed.CanExecute(candidate.Parameter, target, commandCurrent, out continueRouting, commandRouteScope);
            else canExecute = candidate.Command.CanExecute(candidate.Parameter);
            if (!commandCurrent()) return true;
            if (canExecute)
            {
                if (candidate.Command is RoutedCommand command)
                    command.Execute(candidate.Parameter, target, commandCurrent, commandRouteScope);
                else candidate.Command.Execute(candidate.Parameter);
                return true;
            }
            // A disabled mouse mapping leaves ordinary clicks available. At
            // an overlay bridge, continue through the omitted logical owners
            // just as separate physical ancestors receive the unhandled event.
            if (!continueRouting && mouseInput == null) return false;
        }

        // Retain the existing shared application gestures for commands exposed
        // by routed event handlers rather than a CommandBinding collection.
        Func<bool>? defaultCommandCurrent = commandRouteScope == null
            ? null
            : CaptureCommandLifetime(inputTarget, commandRouteScope, lifetime.IsCurrent);
        if (!(defaultCommandCurrent?.Invoke() ?? lifetime.IsCurrent())) return true;
        foreach (var command in GetAllRoutedCommands())
        {
            foreach (var gesture in command.InputGestures.GetDispatchSnapshot())
            {
                // KeyGesture is sealed and returns immediately for mouse input.
                if (args is MouseEventArgs && gesture is KeyGesture) continue;
                bool matches = gesture.Matches(element, args);
                if (!(defaultCommandCurrent?.Invoke() ?? lifetime.IsCurrent())) return true;
                if (!matches) continue;
                defaultCommandCurrent ??= lifetime.IsCurrent;
                bool canExecute = command.CanExecute(null, inputTarget, defaultCommandCurrent, out _, commandRouteScope);
                if (!defaultCommandCurrent()) return true;
                if (canExecute)
                {
                    command.Execute(null, inputTarget, defaultCommandCurrent, commandRouteScope);
                    return true;
                }
            }
        }
        return false;
    }

    // Keep ordinary input matching on the stack. Routed command callbacks
    // still receive the captured validation when a gesture reaches them.
    private readonly struct InputLifetime(
        UIElement element, Func<bool>? isInputCurrent, MouseCommandInput? mouseInput,
        IInputElement? commandFocus, Visual? inputRoot, List<Visual>? keyRoute)
    {
        internal bool IsCurrent() => (isInputCurrent?.Invoke() ?? true) &&
            (mouseInput == null || mouseInput.IsCurrent() && ReferenceEquals(commandFocus, FocusService.FocusedElement)) &&
            (keyRoute == null || IsKeyBindingRouteCurrent(keyRoute)) &&
            (inputRoot == null || element.IsVisible && element.IsEnabled &&
             ReferenceEquals(GetInputRoot(element), inputRoot) &&
             (inputRoot is not UIElement root || root.IsVisible && root.IsEnabled));
    }

    private readonly record struct InputCommand(ICommand? Command, IInputElement? Target, object? Parameter);

    private static Func<bool> CaptureCommandLifetime(IInputElement target, UIElement? scope, Func<bool> isInputCurrent)
    {
        if (scope == null) return isInputCurrent;
        return target is UIElement element ? CaptureScopedCommandLifetime(element, scope, isInputCurrent) : static () => false;
    }

    private static Func<bool> CaptureScopedCommandLifetime(UIElement element, UIElement scope, Func<bool> isInputCurrent)
    {
        var route = CaptureKeyBindingRoute(element, scope);
        // Explicit targets also retain their captured parent chain. The input
        // focus alone cannot detect that a different command target was moved.
        return () => isInputCurrent() && element.IsEnabled && element.IsVisible &&
            scope.IsEnabled && scope.IsVisible &&
            !Jalium.UI.Styling.CssDisplayProperties.IsExitInert(element) &&
            !Jalium.UI.Styling.CssDisplayProperties.IsExitInert(scope) && IsKeyBindingRouteCurrent(route);
    }

    private static InputCommand FindInputCommand(UIElement owner, InputEventArgs args, in InputLifetime lifetime)
    {
        var classInputs = GetClassBindings(_classInputBindings, owner.GetType(), newestFirst: true);
        var localCommands = owner.ExistingCommandBindings?.Cast<CommandBinding>().ToArray() ?? [];
        var classCommands = GetClassBindings(_classCommandBindings, owner.GetType());
        InputBinding? binding = null;
        if (owner.ExistingInputBindings is { Count: > 0 } localInputs)
        {
            binding = localInputs.FindMatch(owner, args, lifetime.IsCurrent);
            if (!lifetime.IsCurrent()) return default;
        }
        if (binding?.Command is not { } command)
        {
            binding = null;
            foreach (var candidate in classInputs)
            {
                bool matches = candidate.Gesture?.Matches(owner, args) == true;
                if (!lifetime.IsCurrent()) return default;
                if (matches && candidate.Command != null) { binding = candidate; break; }
            }
        }
        if (binding?.Command is { } bound)
            return new(bound, binding.CommandTarget, binding.CommandParameter);

        foreach (var candidate in localCommands.Concat(classCommands))
        {
            if (candidate.Command is not RoutedCommand routed) continue;
            foreach (var gesture in routed.InputGestures.GetDispatchSnapshot())
            {
                if (args is MouseEventArgs && gesture is KeyGesture) continue;
                bool matches = gesture.Matches(owner, args);
                if (!lifetime.IsCurrent()) return default;
                if (matches) return new(routed, null, null);
            }
        }
        return default;
    }

    private static List<Jalium.UI.Media.Visual> CaptureKeyBindingRoute(UIElement element, UIElement scope)
        => InputRoute.Capture(element, scope);

    private static bool IsKeyBindingRouteCurrent(List<Jalium.UI.Media.Visual> route)
        => InputRoute.IsCurrent(route);

    private static Jalium.UI.Media.Visual GetInputRoot(UIElement element)
    {
        Jalium.UI.Media.Visual current = element;
        while (current.VisualParent is { } parent)
            current = parent;
        return current;
    }

    private static IEnumerable<RoutedCommand> GetAllRoutedCommands()
    {
        // Return all application commands
        yield return ApplicationCommands.Cut;
        yield return ApplicationCommands.Copy;
        yield return ApplicationCommands.Paste;
        yield return ApplicationCommands.Delete;
        yield return ApplicationCommands.Undo;
        yield return ApplicationCommands.Redo;
        yield return ApplicationCommands.SelectAll;
        yield return ApplicationCommands.New;
        yield return ApplicationCommands.Open;
        yield return ApplicationCommands.Save;
        yield return ApplicationCommands.SaveAs;
        yield return ApplicationCommands.Close;
        yield return ApplicationCommands.Print;
        yield return ApplicationCommands.Find;
        yield return ApplicationCommands.Replace;
        yield return ApplicationCommands.Help;
    }
}
