using System.Diagnostics;
using System.Runtime.CompilerServices;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Media;
using Jalium.UI.Threading;

namespace Jalium.UI.Controls.Automation.Uia;

internal static partial class UiaAccessibilityBridge
{
    private readonly record struct OwnerProvider(AutomationPeer Peer, AutomationPeerProvider Provider);
    // Owner-scoped registrations keep virtual peers usable while their visual is alive.
    // Window and COM references to a provider never become roots of that visual.
    private static readonly ConditionalWeakTable<Visual, List<OwnerProvider>> s_visualProviders = new();
    private static readonly ConditionalWeakTable<Dispatcher, DetachedProviderCleanup> s_detachedVisuals = new();

    internal static AutomationPeerProvider? GetWindowRoot(nint hwnd)
    {
        lock (s_windowProvidersGate)
            return s_windowRoots.GetValueOrDefault(hwnd);
    }

    private static Visual? FindVisualOwner(AutomationPeer peer)
    {
        // Virtual item peers belong to their items control even while their containers recycle.
        if (peer is ItemAutomationPeer { ItemsControlAutomationPeer: { } itemsPeer })
            peer = itemsPeer;

        var depth = 0;
        for (var current = peer; current is not null && depth++ < 256; current = current.GetParent())
        {
            if (current.Owner is Visual owner) return owner;
        }
        return null;
    }

    private static void TrackVisualOwner(AutomationPeerProvider provider)
    {
        if (provider.VisualOwner is { } owner && provider.ManagedPeer is { } peer)
            s_visualProviders.GetValue(owner, static _ => new(1)).Add(new(peer, provider));
    }

    private static void UntrackVisualOwner(AutomationPeerProvider provider)
    {
        if (provider.VisualOwner is not { } owner) return;
        if (!s_visualProviders.TryGetValue(owner, out var providers)) return;

        for (int i = 0; i < providers.Count; i++)
        {
            if (!ReferenceEquals(providers[i].Provider, provider)) continue;
            providers.RemoveAt(i);
            break;
        }
        if (providers.Count == 0)
            s_visualProviders.Remove(owner);
    }

    internal static void QueueDetachedVisual(Visual visual, Visual previousParent)
    {
        var dispatcher = visual.Dispatcher;
        if (dispatcher.HasShutdownStarted) return;
        lock (s_windowProvidersGate)
        {
            if (s_windowProviders.Count == 0) return;
        }
        var previousWindow = Window.GetWindow(previousParent)?.Handle ?? nint.Zero;
        s_detachedVisuals.GetValue(dispatcher, static value => new(value)).Enqueue(visual, previousWindow);
    }

    private static void DisconnectIfDetached(AutomationPeerProvider provider)
    {
        var hwnd = provider.Hwnd;
        if (hwnd == nint.Zero || (provider.VisualOwner is { } owner &&
            Window.GetWindow(owner)?.Handle == hwnd))
            return;

        lock (s_windowProvidersGate)
        {
            if (!s_windowProviders.TryGetValue(hwnd, out var providers) || !providers.Remove(provider))
                return;
            if (providers.Count == 0) s_windowProviders.Remove(hwnd);
            UntrackVisualOwner(provider);
            provider.IsDisconnecting = true;
        }

        nint pointer = nint.Zero;
        try
        {
            if (provider.ManagedPeer is not null)
                pointer = UiaComInterop.ProviderToPointer(provider);
            if (pointer != nint.Zero)
            {
                var result = UiaNativeMethods.UiaDisconnectProvider(pointer);
                if (result < 0)
                    UiaTrace.Log($"DisconnectProvider failed hr=0x{result:X8}");
            }
        }
        catch (Exception ex)
        {
            if (IsMarshallingFailure(ex)) MarkComInteropUnavailable();
            UiaTrace.Log($"DisconnectProvider failed ex={ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            UiaComInterop.FreeProviderPointer(pointer);
            lock (s_windowProvidersGate)
            {
                if (provider.ManagedPeer is { } peer && s_providers.TryGetValue(peer, out var current) &&
                    ReferenceEquals(current, provider))
                    s_providers.Remove(peer);
            }
            provider.ReleaseProviderPointerForWindow(hwnd);
            provider.ClearManagedOwner();
        }
    }

    private sealed class DetachedProviderCleanup(Dispatcher dispatcher)
    {
        private readonly Queue<(WeakReference<Visual> Visual, nint PreviousWindow)> _roots = new();
        private readonly Stack<Visual> _scan = new();
        private readonly Queue<AutomationPeerProvider> _providers = new();
        private readonly HashSet<nint> _windowsToPrune = new();
        private bool _scheduled;

        internal void Enqueue(Visual visual, nint previousWindow)
        {
            _roots.Enqueue((new(visual), previousWindow));
            if (_scheduled) return;
            _scheduled = true;
            Schedule();
        }

        private void Schedule() => dispatcher.BeginInvoke(DispatcherPriority.Background, Process);

        private void Process()
        {
            // UIAutomationCore cannot make the outbound COM call during an unreplied SendMessage.
            const uint sent = 1;
            const uint replied = 8;
            if ((UiaNativeMethods.InSendMessageEx(nint.Zero) & (sent | replied)) == sent)
            {
                Schedule();
                return;
            }

            var start = Stopwatch.GetTimestamp();
            while (_roots.Count != 0 || _providers.Count != 0 || _windowsToPrune.Count != 0)
            {
                if (_roots.TryDequeue(out var branch))
                {
                    CollectBranch(branch.Visual, branch.PreviousWindow);
                }
                else if (_providers.TryDequeue(out var provider))
                {
                    DisconnectIfDetached(provider);
                }
                else
                {
                    PruneCollectedProviders();
                }

                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 2)
                    break;
            }

            _scheduled = _roots.Count != 0 || _providers.Count != 0 || _windowsToPrune.Count != 0;
            if (_scheduled) Schedule();
        }

        private void CollectBranch(WeakReference<Visual> branch, nint previousWindow)
        {
            if (!branch.TryGetTarget(out var root))
            {
                if (previousWindow != nint.Zero) _windowsToPrune.Add(previousWindow);
                return;
            }
            if (previousWindow != nint.Zero && Window.GetWindow(root)?.Handle == previousWindow)
                return;

            // Only the scan holds visuals strongly. Native calls are deferred
            // and receive provider entries that do not retain an entire view.
            _scan.Push(root);
            lock (s_windowProvidersGate)
            {
                while (_scan.TryPop(out var visual))
                {
                    if (s_visualProviders.TryGetValue(visual, out var providers))
                        foreach (var candidate in providers) _providers.Enqueue(candidate.Provider);

                    var children = visual.AttachedVisualChildren;
                    for (var i = children.Count - 1; i >= 0; i--)
                        _scan.Push(children[i]);
                }
            }
        }

        private void PruneCollectedProviders()
        {
            var hwnd = _windowsToPrune.First();
            _windowsToPrune.Remove(hwnd);
            lock (s_windowProvidersGate)
            {
                if (!s_windowProviders.TryGetValue(hwnd, out var providers)) return;
                foreach (var provider in providers)
                    if (provider.ManagedPeer is null) _providers.Enqueue(provider);
            }
        }
    }
}
