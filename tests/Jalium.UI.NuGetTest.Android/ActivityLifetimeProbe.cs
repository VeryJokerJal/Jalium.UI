using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Views.InputMethods;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Notifications;
using Jalium.UI.Threading;
using Window = Jalium.UI.Window;

namespace Jalium.UI.NuGetTest.Android;

// Opt-in test APK only. Exercise actual Activity replacement, including the
// managed/Java GC bridge supplied by the consumer's Android workload.
[SupportedOSPlatform("android24.0")]
public partial class MainActivity
{
    private static readonly List<WeakReference<MainActivity>> Instances = new();
    private static readonly List<WeakReference<Window>> Windows = new();
    private static readonly System.Threading.AsyncLocal<bool> HasHost = new();
    private static WeakReference<Dispatcher>? s_previousDispatcher;
    private static int s_ownerThread;
    private int _number;

    static partial void TrackWindow(Window window)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        if (HasHost.Value || dispatcher.HasShutdownStarted ||
            !ReferenceEquals(Dispatcher.MainDispatcher, dispatcher) ||
            (s_previousDispatcher?.TryGetTarget(out var previous) == true &&
             (ReferenceEquals(previous, dispatcher) || !previous.HasShutdownFinished)))
            throw new InvalidOperationException("Android host inherited a previous session.");
        if (s_ownerThread != 0 && s_ownerThread != System.Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Android host changed its theme owner thread.");
        s_ownerThread = System.Environment.CurrentManagedThreadId;
        s_previousDispatcher = new(dispatcher);
        HasHost.Value = true;
        CheckUnavailableNotifications();
        // This APK ships no MDL2 font. A private-use glyph in an Android
        // fallback font would render an empty button.
        var icon = new Controls.SymbolIcon(Controls.Symbol.Save);
        if (icon.UsesGlyph || icon.Geometry is null)
            throw new InvalidOperationException("Expected the built-in Save outline on Android.");
        Log.Info("JaliumLifetime", "Symbol outline passed");
        lock (Instances)
            Windows.Add(new(window));
    }

    private static void CheckUnavailableNotifications()
    {
        using var backend = new AndroidNotificationBackend();
        if (backend.IsSupported) return;
        backend.Initialize("com.jalium.ui.nugettest", "NuGet Test");
        var handle = backend.Show(new NotificationContent { Title = "Test", Tag = "probe" });
        backend.Hide(handle);
        backend.Remove("probe", null);
        backend.ClearAll();
        Log.Info("JaliumLifetime", "Unsupported notification fallback passed");
    }

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        lock (Instances)
        {
            Instances.Add(new(this));
            _number = Instances.Count;
            Log.Info("JaliumLifetime", $"created={_number}");
        }
    }

    protected override void OnDestroy()
    {
        bool finishing = IsFinishing;
        base.OnDestroy();
        if (finishing) Log.Info("JaliumLifetime", $"finished={_number}");
    }

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e?.KeyCode == Keycode.F9)
        {
            if (e.Action == KeyEventActions.Up)
                CheckRetiredInputConnections();
            return true;
        }
        if (e?.KeyCode is Keycode.F10 or Keycode.F11)
        {
            if (e.Action == KeyEventActions.Up)
            {
                int number = _number;
                bool close = e.KeyCode == Keycode.F11;
                Dispatcher.MainDispatcher?.InvokeAsync(() =>
                {
                    if (global::Jalium.UI.Application.Current?.MainWindow is not { IsLoaded: true } window) return;
                    if (close) window.Close();
                    else Log.Info("JaliumLifetime", $"ready={number}");
                });
            }
            return true;
        }
        if (e?.KeyCode != Keycode.F12) return base.DispatchKeyEvent(e);
        if (e.Action == KeyEventActions.Up)
        {
            // Mono can conservatively scan a reused worker's stack, including
            // targets observed by TryGetTarget in an earlier measurement.
            // End the sampling thread (and its stack) after every count.
            new Thread(CountSurvivors) { IsBackground = true, Name = "JaliumCount" }.UnsafeStart();
        }
        return true;
    }

    // Exercise the same virtual editor that the system uses, without relying
    // on a particular IME or the timing of its asynchronous callbacks.
    private void CheckRetiredInputConnections()
    {
        var controller = (IAndroidSoftKeyboardController)this;
        var state = AndroidImeState.Disabled with
        {
            Enabled = true, SurroundingText = "输入", SelectionStart = 1, SelectionEnd = 1
        };
        try
        {
            controller.UpdateImeState(state);
            var view = CurrentFocus ?? throw new InvalidOperationException("Missing IME anchor");
            using var info = new EditorInfo();
            var first = view.OnCreateInputConnection(info)!;
            var second = view.OnCreateInputConnection(info)!;
            using var text = new Java.Lang.String("迟到");
            if (first.SetSelection(0, 0) || first.CommitText(text, 1) ||
                first.GetTextAfterCursorFormatted(1, 0) != null || !second.SetSelection(1, 1))
                throw new InvalidOperationException("Replaced input connection is still active");
            first.CloseConnection();
            if (!second.SetSelection(1, 1))
                throw new InvalidOperationException("Closing the old connection retired its replacement");
            controller.UpdateImeState(AndroidImeState.Disabled);
            if (view.OnCreateInputConnection(info) != null || second.SetComposingText(text, 1) ||
                second.FinishComposingText() || second.DeleteSurroundingText(1, 1) ||
                second.PerformEditorAction(ImeAction.Next) || second.GetTextBeforeCursorFormatted(1, 0) != null)
                throw new InvalidOperationException("Disabled input connection is still active");
            Log.Info("JaliumLifetime", $"Retired IME connections passed activity={_number}");
        }
        finally
        {
            controller.UpdateImeState(AndroidImeState.Disabled);
        }
    }

    private static void CountSurvivors()
    {
        // Collect away from both UI threads and allow finalizers and the
        // Android main looper to finish dropping references between passes.
        for (int pass = 0; pass < 4; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Java.Lang.JavaSystem.Gc();
            Thread.Sleep(400);
        }

        int watchers = 0;
        foreach (string task in Directory.EnumerateDirectories("/proc/self/task"))
        {
            try
            {
                if (File.ReadAllText(Path.Combine(task, "comm")).StartsWith(".NET File Watch", StringComparison.Ordinal))
                    ++watchers;
            }
            catch (IOException) { /* thread exited between enumeration and read */ }
        }
        lock (Instances)
        {
            int live = 0;
            foreach (var instance in Instances)
                if (instance.TryGetTarget(out _)) ++live;
            int liveWindows = 0;
            foreach (var window in Windows)
                if (window.TryGetTarget(out _)) ++liveWindows;
            Log.Info("JaliumLifetime",
                $"total={Instances.Count} live={live} watchers={watchers} windows={liveWindows}/{Windows.Count}");
        }
    }
}
