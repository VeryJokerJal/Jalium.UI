using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Android.App;
using Android.OS;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using Jalium.UI.Controls.Platform;
using Jalium.UI.Input.TextInput;
using Jalium.UI.Threading;

namespace Jalium.UI;

/// <summary>
/// Base <see cref="Activity"/> that bootstraps the Jalium.UI framework on Android.
/// Handles SurfaceView creation, native window lifecycle, touch/key input forwarding,
/// and Android lifecycle events. Subclasses override <see cref="CreateHostedApp"/>
/// to build the Jalium.UI <see cref="JaliumApp"/> (host + application) with views,
/// services, styles, and business logic.
/// </summary>
[SupportedOSPlatform("android24.0")]
public abstract class JaliumActivity : Activity, ISurfaceHolderCallback2, IAndroidSoftKeyboardController
{
    private SurfaceView? _surfaceView;
    private long _activityGeneration;
    private bool _awaitingSurface;
    private int _surfaceCheckVersion;

    private JaliumTextInputView? _inputView;
    private InputMethodManager? _inputMethodManager;
    private JaliumKeyboardObserver? _keyboardObserver;
    private JaliumInputDeviceObserver? _inputDeviceObserver;
    private JaliumPowerObserver? _powerObserver;
    private JaliumBackCallback? _backCallback;
    private bool _listeningForBack;
    private bool _handlesBack;
    private (TextInputContentType, bool, TextInputReturnKeyType, bool, bool, bool) _lastImeShape;
    private bool _hasImeShape;
    private bool _imeShowQueued;

    private static readonly object s_appThreadGate = new();
    private static Thread? s_jaliumThread;
    private static AppStartup? s_session;
    private static WeakReference<JaliumActivity>? s_pendingActivity;

    /// <summary>
    /// Builds the <see cref="JaliumApp"/> that drives this activity. Typically this
    /// invokes <see cref="AppBuilder.CreateBuilder()"/>, registers services, calls
    /// <see cref="AppBuilder.Build"/>, then runs post-Build <c>app.UseApplication&lt;T&gt;()</c>
    /// / <c>app.UseDevTools()</c> / etc. Called on the dedicated Jalium UI thread,
    /// not the Android main thread.
    /// </summary>
    protected abstract JaliumApp CreateHostedApp();

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        _activityGeneration = AndroidActivityBridge.RegisterActivity();

        var metrics = Resources!.DisplayMetrics!;
        float density = metrics.Density;
        int refreshRate = 60;
        if (WindowManager?.DefaultDisplay != null)
            refreshRate = (int)WindowManager.DefaultDisplay.RefreshRate;

        AndroidActivityBridge.Initialize(density, refreshRate);

        try
        {
            Java.Interop.JniEnvironment.References.GetJavaVM(out nint javaVm);
            if (javaVm != nint.Zero)
                AndroidActivityBridge.SetJniEnv(javaVm, Handle);
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("JaliumUI", $"Unable to initialize JNI bridge: {ex.Message}");
        }

        _surfaceView = new SurfaceView(this);
        _surfaceView.Holder!.SetFormat(Android.Graphics.Format.Rgba8888);
        _surfaceView.Holder!.AddCallback(this);

        // The render Surface and an invisible IME anchor share a FrameLayout.
        // The anchor never receives touch (the Activity consumes it at dispatch);
        // it exists only to host the system soft keyboard for self-drawn editors.
        _inputView = new JaliumTextInputView(this, _activityGeneration);
        _inputView.EditorAction += OnImeEditorAction;

        var contentRoot = new FrameLayout(this);
        contentRoot.AddView(
            _surfaceView,
            new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        contentRoot.AddView(
            _inputView,
            new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        SetContentView(contentRoot);

        _inputMethodManager = (InputMethodManager?)GetSystemService(InputMethodService);
        AndroidActivityBridge.SetSoftKeyboardController(this);

        // Report keyboard height + safe-area insets so the framework can shrink
        // content and keep the focused editor visible.
        _keyboardObserver = new JaliumKeyboardObserver(this, contentRoot, _activityGeneration);
        _keyboardObserver.Attach();
        _inputDeviceObserver = new JaliumInputDeviceObserver(this, _activityGeneration);
    }

    public void SurfaceCreated(ISurfaceHolder holder)
    {
        _awaitingSurface = false;
    }

    public void SurfaceRedrawNeeded(ISurfaceHolder holder)
    {
        // API 24-25 only provide this synchronous hook. SurfaceChanged already
        // requested a redraw. Never wait for the UI worker on Android's Looper.
    }

    public void SurfaceRedrawNeededAsync(ISurfaceHolder holder, Java.Lang.IRunnable drawingFinished)
    {
        // SurfaceChanged can return while the app is still building its first
        // window. Keep the launch surface visible until a buffer is submitted.
        // Warm resumes and resizes must not wait for another startup frame.
        var frame = GetStartupFrame();
        if (frame != null && !frame.Task.IsCompleted)
            _ = FinishStartupRedrawAsync(frame, drawingFinished);
        else
            FinishRedraw(drawingFinished);
    }

    private TaskCompletionSource? GetStartupFrame()
    {
        lock (s_appThreadGate)
            return s_session?.Generation == _activityGeneration ? s_session.InitialFrame : null;
    }

    private static async Task FinishStartupRedrawAsync(TaskCompletionSource frame, Java.Lang.IRunnable drawingFinished)
    {
        try
        {
            // A custom app can start without showing a window. Bound the wait
            // even in that case and retire any other callbacks for this launch.
            await frame.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            frame.TrySetResult();
        }
        finally
        {
            FinishRedraw(drawingFinished);
        }
    }

    private static void FinishRedraw(Java.Lang.IRunnable drawingFinished)
    {
        try { drawingFinished.Run(); }
        catch (Exception ex) { Android.Util.Log.Warn("JaliumUI", $"Surface redraw completion failed: {ex}"); }
    }

    public void SurfaceChanged(ISurfaceHolder holder, Android.Graphics.Format format, int width, int height)
    {
        if (width <= 0 || height <= 0 || !AndroidActivityBridge.IsCurrentActivity(_activityGeneration))
            return;

        nint nativeWindow = nint.Zero;
        bool accepted = false;
        try
        {
            if (holder.Surface is not { IsValid: true } surface || surface.Handle == nint.Zero)
                return;
            nativeWindow = ANativeWindow_fromSurface(Android.Runtime.JNIEnv.Handle, surface.Handle);
            GC.KeepAlive(surface);

            // Pass the authoritative post-rotation surface dimensions through.
            // The bridge synchronously serializes replacement/resize onto the
            // Jalium UI thread once its dispatcher is ready.
            accepted = AndroidActivityBridge.OnNativeWindowCreated(
                nativeWindow, width, height, _activityGeneration);
        }
        catch (Exception ex)
        {
            // Never let a lifecycle exception escape Android's main Looper.
            // The bridge has already put the window into a detached-safe state
            // when an attach operation fails.
            Android.Util.Log.Error("JaliumUI", $"SurfaceChanged failed: {ex}");
        }
        finally
        {
            // ANativeWindow_fromSurface() acquired this temporary reference.
            // The native platform bridge acquires its own reference before the
            // synchronous call returns, so the Activity must always release its
            // copy (including stale-generation and failure paths).
            if (nativeWindow != nint.Zero)
            {
                try { ANativeWindow_release(nativeWindow); }
                catch (Exception ex) { Android.Util.Log.Error("JaliumUI", $"ANativeWindow_release failed: {ex}"); }
            }
        }

        if (accepted)
            EnsureJaliumThreadStarted();
    }

    public void SurfaceDestroyed(ISurfaceHolder holder)
    {
        _awaitingSurface = true;
        ++_surfaceCheckVersion;
        GetStartupFrame()?.TrySetResult();
        // This call is deliberately synchronous. The Jalium UI thread must
        // stop drawing and drop the swapchain and Surface before we return.
        try
        {
            _ = AndroidActivityBridge.OnNativeWindowDestroyed(_activityGeneration);
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error("JaliumUI", $"SurfaceDestroyed failed: {ex}");
        }
    }

    private void EnsureJaliumThreadStarted()
    {
        lock (s_appThreadGate)
        {
            s_pendingActivity = new WeakReference<JaliumActivity>(this);
            if (s_session != null)
                return;

            if (AndroidActivityBridge.TryReserveUiThreadStart(_activityGeneration))
                StartSessionLocked(this);
        }
    }

    private static void StartSessionLocked(JaliumActivity activity)
    {
        s_session = new AppStartup(activity);
        if (s_jaliumThread != null)
        {
            Monitor.Pulse(s_appThreadGate);
            return;
        }

        var thread = new Thread(RunUiThread)
        {
            Name = "JaliumUI",
            IsBackground = true
        };
        s_jaliumThread = thread;
        try
        {
            // The process-wide worker must not inherit Activity-local state.
            thread.UnsafeStart();
        }
        catch (Exception ex)
        {
            s_jaliumThread = null;
            s_session = null;
            AndroidActivityBridge.CancelUiThreadStart(activity._activityGeneration);
            Android.Util.Log.Error("JaliumUI", $"Unable to start JaliumUI thread: {ex}");
        }
    }

    private static void RunUiThread()
    {
        // Shared themes and deferred styles are bound to the thread that built
        // them. Reuse that thread across full app restarts, with a fresh queue
        // and execution context per host. No timer runs while the host is closed.
        var cleanContext = ExecutionContext.Capture()!;
        while (true)
        {
            AppStartup session;
            lock (s_appThreadGate)
            {
                while (s_session == null)
                    Monitor.Wait(s_appThreadGate);
                session = s_session;
            }

            ExecutionContext.Run(cleanContext, static state => RunJaliumApp((AppStartup)state!), session);
        }
    }

    private sealed class AppStartup(JaliumActivity activity)
    {
        private JaliumActivity? _owner = activity;
        internal long Generation { get; } = activity._activityGeneration;
        internal TaskCompletionSource InitialFrame { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void ReleaseOwner() => _owner = null;

        internal JaliumApp Build()
        {
            var owner = _owner!;
            _owner = null;
            return owner.CreateHostedApp();
        }
    }

    private static void RunJaliumApp(AppStartup startup)
    {
        Dispatcher? dispatcher = null;
        JaliumApp? app = null;
        ExitEventHandler? exitHandler = null;
        bool bridgeReady = false;
        bool exitedNormally = false;
        try
        {
            // Activity callbacks must target this dedicated UI dispatcher, not
            // Android's main thread (and not a stale dispatcher from a prior run).
            Dispatcher.SetAsMainThread();
            dispatcher = Dispatcher.CurrentDispatcher;
            if (!AndroidActivityBridge.MarkUiThreadReady(startup.Generation))
            {
                Android.Util.Log.Warn(
                    "JaliumUI",
                    $"UI thread start rejected for stale or unavailable Activity generation {startup.Generation}.");
                return;
            }
            bridgeReady = true;
            app = startup.Build();
            app.Application.AndroidStartupFrame = startup.InitialFrame;
            exitHandler = static (_, _) =>
                AndroidActivityBridge.MarkUiThreadStopping(terminalOnFailure: true);
            app.Application.Exit += exitHandler;
            app.Run();
            exitedNormally = true;
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error("JaliumUI", $"JaliumApp.Run FATAL: {ex}");

            // Swallowing this exception leaves a live process behind a
            // permanently black Surface (every CreateHostedApp/Application/
            // Window.Show failure funnels through here). Rethrow on the
            // Android main thread instead so the process dies as a standard,
            // diagnosable Android crash with the original stack intact.
            var fatal = ExceptionDispatchInfo.Capture(ex);
            bool postedToMainThread = false;
            try
            {
                using var handler = new Handler(Looper.MainLooper!);
                postedToMainThread = handler.Post(fatal.Throw);
            }
            catch
            {
                // Activity already torn down — no main-thread handler exists.
            }

            if (!postedToMainThread)
            {
                // Propagates out of this thread's entry point after the finally
                // block below has released the bridge/dispatcher state.
                fatal.Throw();
            }
        }
        finally
        {
            startup.InitialFrame.TrySetResult();
            // A stale Surface can reject startup before Build consumes the owner.
            startup.ReleaseOwner();
            // Exit normally marks Stopping before Application.Cleanup. This is
            // also a direct same-thread fallback for unexpected loop exits.
            bool stoppedSafely;
            if (bridgeReady)
            {
                stoppedSafely = AndroidActivityBridge.MarkUiThreadStopping(terminalOnFailure: true);
                if (!stoppedSafely)
                {
                    // Publish Failed before host/application disposal. Those can
                    // block, while Android's main thread may already be delivering
                    // another synchronous Surface callback.
                    AndroidActivityBridge.MarkUiThreadStopFailed();
                }
            }
            else
            {
                AndroidActivityBridge.CancelUiThreadStart(startup.Generation);
                stoppedSafely = true;
            }

            if (app != null && exitHandler != null)
            {
                try { app.Application.Exit -= exitHandler; }
                catch { /* application cleanup may already have detached state */ }
            }

            try { app?.Dispose(); }
            catch (Exception ex) { Android.Util.Log.Error("JaliumUI", $"JaliumApp.Dispose failed: {ex}"); }

            if (bridgeReady && stoppedSafely)
            {
                AndroidActivityBridge.MarkUiThreadStopped();
            }
            else if (bridgeReady)
            {
                Android.Util.Log.Error(
                    "JaliumUI",
                    "UI loop exited before Android Surface/Window teardown completed; replacement thread suppressed.");
            }

            if (dispatcher != null)
            {
                try { dispatcher.CoreDispatcher.DisposeForHostRestart(); }
                catch (Exception ex) { Android.Util.Log.Error("JaliumUI", $"Dispatcher dispose failed: {ex}"); }
            }

            WeakReference<JaliumActivity>? exitingHost = null;
            lock (s_appThreadGate)
            {
                s_session = null;

                // If a new Activity appeared while the previous application was
                // already shutting down, make sure its one SurfaceChanged callback
                // is sufficient to start a replacement host.
                if (stoppedSafely &&
                    s_pendingActivity?.TryGetTarget(out var pending) == true &&
                    AndroidActivityBridge.IsCurrentActivity(pending._activityGeneration) &&
                    AndroidActivityBridge.TryReserveUiThreadStart(pending._activityGeneration))
                {
                    StartSessionLocked(pending);
                }
                else if (stoppedSafely)
                {
                    if (exitedNormally)
                        exitingHost = s_pendingActivity;
                    s_pendingActivity = null;
                }
            }
            if (exitingHost != null)
                FinishStoppedHost(exitingHost);
        }
    }

    private static void FinishStoppedHost(WeakReference<JaliumActivity> host)
    {
        // Closing the main Window or calling Application.Shutdown ends the
        // Jalium loop. Leaving its Activity on screen would show the last
        // buffer indefinitely, with no dispatcher to process further input.
        try
        {
            using var handler = new Handler(Looper.MainLooper!);
            handler.Post(() =>
            {
                if (!host.TryGetTarget(out var activity) ||
                    !AndroidActivityBridge.IsStoppedActivity(activity._activityGeneration) ||
                    activity._surfaceView == null || activity.Handle == nint.Zero)
                    return;
                try
                {
                    if (!activity.IsFinishing && !activity.IsDestroyed && !activity.IsChangingConfigurations)
                        activity.Finish();
                }
                catch (Java.Lang.RuntimeException ex)
                {
                    Android.Util.Log.Warn("JaliumUI", $"Unable to finish stopped host: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("JaliumUI", $"Unable to schedule host finish: {ex.Message}");
        }
    }

    #region Input Forwarding

    public override bool DispatchTouchEvent(MotionEvent? e)
    {
        if (e != null)
            ForwardTouchEvent(e);
        return true;
    }

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e?.KeyCode == Keycode.Back)
            return base.DispatchKeyEvent(e);
        if (e != null)
            ForwardKeyEvent(e);
        return true;
    }

    public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
    {
        if (keyCode == Keycode.Back)
            return base.OnKeyDown(keyCode, e);
        if (e != null)
            ForwardKeyEvent(e);
        return true;
    }

    public override bool OnKeyUp(Keycode keyCode, KeyEvent? e)
    {
        if (keyCode == Keycode.Back)
            return base.OnKeyUp(keyCode, e);
        if (e != null)
            ForwardKeyEvent(e);
        return true;
    }

    // Also covers legacy hosts that explicitly opt out of predictive Back.
    [ObsoletedOSPlatform("android33.0", "Use OnBackInvokedDispatcher.")]
    public override void OnBackPressed()
    {
        if (_handlesBack)
            AndroidActivityBridge.OnBackInvoked(_activityGeneration);
        else
            base.OnBackPressed();
    }

    private void UpdateBackNavigation(bool enabled) => RunOnUiThread(() =>
    {
        if (_listeningForBack && AndroidActivityBridge.IsCurrentActivity(_activityGeneration))
            SetHandlesBack(enabled);
    });

    private void SetHandlesBack(bool enabled)
    {
        if (_handlesBack == enabled) return;
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            try
            {
                if (enabled)
                {
                    _backCallback ??= new JaliumBackCallback(_activityGeneration);
                    // Normal priority lets the IME dismiss itself first.
                    OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(
                        Android.Window.IOnBackInvokedDispatcher.PriorityDefault, _backCallback);
                }
                else if (_backCallback != null)
                {
                    OnBackInvokedDispatcher.UnregisterOnBackInvokedCallback(_backCallback);
                }
            }
            catch (Java.Lang.RuntimeException ex)
            {
                Android.Util.Log.Warn("JaliumUI", $"System Back registration failed: {ex.Message}");
            }
        }
        _handlesBack = enabled;
    }

    private void StopListeningForBack()
    {
        if (!_listeningForBack) return;
        _listeningForBack = false;
        AndroidActivityBridge.SetBackNavigationListener(_activityGeneration, null);
        SetHandlesBack(false);
    }

    public override bool DispatchGenericMotionEvent(MotionEvent? e)
    {
        if (e != null)
        {
            var source = e.Source;
            if ((source & InputSourceType.Mouse) == InputSourceType.Mouse ||
                (source & InputSourceType.Touchpad) == InputSourceType.Touchpad)
            {
                int actionMasked = (int)e.ActionMasked;
                if (actionMasked == (int)MotionEventActions.HoverMove)
                {
                    AndroidActivityBridge.InjectTouch(
                        0, e.GetX(0), e.GetY(0), 0f,
                        2, AndroidActivityBridge.PointerTypeMouse, GetModifiers(e),
                        e.EventTime);
                    return true;
                }
                else if (actionMasked == (int)MotionEventActions.Scroll)
                {
                    return true;
                }
            }
        }

        return base.DispatchGenericMotionEvent(e);
    }

    private static void ForwardTouchEvent(MotionEvent e)
    {
        int actionMasked = (int)e.ActionMasked;
        int pointerIndex = e.ActionIndex;

        int bridgeAction = actionMasked switch
        {
            (int)MotionEventActions.Down or
            (int)MotionEventActions.PointerDown => 0,
            (int)MotionEventActions.Up or
            (int)MotionEventActions.PointerUp => 1,
            (int)MotionEventActions.Move => 2,
            (int)MotionEventActions.Cancel => 3,
            _ => -1
        };

        if (bridgeAction < 0)
            return;

        int modifiers = GetModifiers(e);
        long eventTimeMillis = e.EventTime;

        if (bridgeAction == 2 || bridgeAction == 3)
        {
            for (int i = 0; i < e.PointerCount; i++)
            {
                AndroidActivityBridge.InjectTouch(
                    e.GetPointerId(i),
                    e.GetX(i), e.GetY(i),
                    e.GetPressure(i),
                    bridgeAction, MapToolType(e.GetToolType(i)), modifiers,
                    eventTimeMillis);
            }
        }
        else
        {
            AndroidActivityBridge.InjectTouch(
                e.GetPointerId(pointerIndex),
                e.GetX(pointerIndex), e.GetY(pointerIndex),
                e.GetPressure(pointerIndex),
                bridgeAction, MapToolType(e.GetToolType(pointerIndex)), modifiers,
                eventTimeMillis);
        }
    }

    private static void ForwardKeyEvent(KeyEvent e)
    {
        int action = e.Action == KeyEventActions.Down ? 0 : 1;
        AndroidActivityBridge.InjectKey((int)e.KeyCode, e.ScanCode, action, (int)e.MetaState, e.RepeatCount);

        if (e.Action == KeyEventActions.Down)
        {
            int unicodeChar = e.GetUnicodeChar((MetaKeyStates)e.MetaState);
            if (unicodeChar > 0)
                AndroidActivityBridge.InjectChar((uint)unicodeChar);
        }
    }

    private static int GetModifiers(MotionEvent e)
    {
        int metaState = (int)e.MetaState;
        int modifiers = 0;
        if ((metaState & (int)MetaKeyStates.ShiftOn) != 0) modifiers |= 0x01;
        if ((metaState & (int)MetaKeyStates.CtrlOn) != 0) modifiers |= 0x02;
        if ((metaState & (int)MetaKeyStates.AltOn) != 0) modifiers |= 0x04;
        if ((metaState & (int)MetaKeyStates.MetaOn) != 0) modifiers |= 0x08;
        return modifiers;
    }

    private static int MapToolType(MotionEventToolType toolType)
    {
        return toolType switch
        {
            MotionEventToolType.Finger => AndroidActivityBridge.PointerTypeTouch,
            MotionEventToolType.Stylus or
            MotionEventToolType.Eraser => AndroidActivityBridge.PointerTypePen,
            MotionEventToolType.Mouse => AndroidActivityBridge.PointerTypeMouse,
            _ => AndroidActivityBridge.PointerTypeTouch
        };
    }

    #endregion

    #region Soft Keyboard

    void IAndroidSoftKeyboardController.UpdateImeState(AndroidImeState state)
    {
        // Called on the Jalium UI thread; InputMethodManager work must run on the
        // Android main thread.
        RunOnUiThread(() => ApplyImeStateOnUi(state));
    }

    private void ApplyImeStateOnUi(AndroidImeState state)
    {
        if (_inputView == null || _inputMethodManager == null ||
            !AndroidActivityBridge.IsCurrentActivity(_activityGeneration))
            return;

        bool wasEditing = _inputView.CurrentState.Enabled;
        bool sameState = _inputView.CurrentState == state;
        _inputView.ApplyState(state);

        if (state.Enabled)
        {
            if (!_inputView.IsFocused)
                _inputView.RequestFocus();

            // Re-read EditorInfo (keyboard type / Return key) only when the input
            // shape changed; a mere caret/selection move just updates selection.
            var shape = (state.ContentType, state.Multiline, state.ReturnKeyType,
                state.ShowSuggestions, state.AutoCapitalization, state.Uppercase);
            bool configure = !_hasImeShape || !shape.Equals(_lastImeShape);
            if (configure)
            {
                _hasImeShape = true;
                _lastImeShape = shape;
                _inputMethodManager.RestartInput(_inputView);
            }

            // Window suppresses identical updates except for a user tap on
            // the focused editor (e.g. after Back). Typing or moving a caret
            // only updates the mirror and selection of an open keyboard.
            if ((configure || sameState) && !_imeShowQueued && _keyboardObserver?.CanRequestShow == true)
            {
                _imeShowQueued = _inputView.Post(ShowKeyboardIfNeeded);
            }
            _inputMethodManager.UpdateSelection(
                _inputView, state.SelectionStart, state.SelectionEnd, -1, -1);
        }
        else
        {
            _hasImeShape = false;
            _keyboardObserver?.CancelPendingShow();
            if (wasEditing && _inputView.WindowToken != null)
            {
                _inputMethodManager.HideSoftInputFromWindow(
                    _inputView.WindowToken, HideSoftInputFlags.None);
                // The Android focus stays on our anchor. Hiding the keyboard
                // alone leaves the previous EditorInfo active, so a hardware
                // Space on a button or picker can bring the IME back.
                _inputMethodManager.RestartInput(_inputView);
            }
        }
    }

    private void ShowKeyboardIfNeeded()
    {
        _imeShowQueued = false;
        if (_inputView is { CurrentState.Enabled: true, IsFocused: true } &&
            _inputMethodManager != null && AndroidActivityBridge.IsCurrentActivity(_activityGeneration))
        {
            _keyboardObserver?.ShowIfHidden(_inputMethodManager, _inputView);
        }
    }

    private void OnImeEditorAction(TextInputReturnKeyType action)
    {
        // Next/Previous move focus to a sibling editor which re-shows the
        // keyboard; terminal actions (Done/Go/Send/Search) dismiss it.
        if (action is TextInputReturnKeyType.Next or TextInputReturnKeyType.Previous)
            return;

        if (_inputView?.WindowToken != null)
        {
            _inputMethodManager?.HideSoftInputFromWindow(
                _inputView.WindowToken, HideSoftInputFlags.None);
        }
    }

    #endregion

    #region Lifecycle

    protected override void OnPause()
    {
        ++_surfaceCheckVersion;
        StopListeningForBack();
        _powerObserver?.Detach();
        _inputDeviceObserver?.Detach();
        base.OnPause();
        AndroidActivityBridge.OnPause(_activityGeneration);
    }

    protected override void OnResume()
    {
        base.OnResume();
        _listeningForBack = true;
        AndroidActivityBridge.SetBackNavigationListener(_activityGeneration, UpdateBackNavigation);
        _inputDeviceObserver?.Attach();
        _powerObserver ??= new JaliumPowerObserver(this, _activityGeneration);
        _powerObserver.Attach();
        AndroidActivityBridge.OnResume(_activityGeneration);
        CheckSurfaceAfterResume();
    }

    private void CheckSurfaceAfterResume()
    {
        // Android 9 can resume a visible Activity after repeated screen-off
        // cycles without recreating its SurfaceView's destroyed surface.
        if (Android.OS.Build.VERSION.SdkInt != BuildVersionCodes.P || !_awaitingSurface ||
            _surfaceView is not { IsAttachedToWindow: true } view)
            return;

        // Let Android's next traversal create the surface normally. Check once
        // after that traversal, outside layout, and retire this work on pause,
        // a later surface loss, or replacement of the Activity.
        int version = _surfaceCheckVersion;
        view.PostOnAnimation(new Java.Lang.Runnable(() =>
        {
            if (version == _surfaceCheckVersion && _awaitingSurface && view.IsAttachedToWindow)
                view.Post(RecoverIfMissing);
        }));

        void RecoverIfMissing()
        {
            if (version != _surfaceCheckVersion || !_awaitingSurface || IsFinishing || IsDestroyed ||
                !ReferenceEquals(view, _surfaceView) || !AndroidActivityBridge.IsCurrentActivity(_activityGeneration) ||
                !view.IsAttachedToWindow || !view.IsShown || view.WindowVisibility != ViewStates.Visible ||
                view.Holder?.Surface is not { IsValid: false } || view.Parent is not ViewGroup parent)
                return;

            // Reattach only the existing drawing view. Keep the IME anchor,
            // focus, and window alive. Normal holder callbacks own the native handle.
            int index = parent.IndexOfChild(view);
            if (index < 0)
                return;

            parent.RemoveViewAt(index);
            parent.AddView(view, index);
        }
    }

    protected override void OnDestroy()
    {
        StopListeningForBack();
        _backCallback = null;
        if (_surfaceView?.Holder is { } holder)
        {
            // Some hosts remove the view after OnDestroy. Retire any live
            // surface before dropping the callback, in either ordering.
            SurfaceDestroyed(holder);
            holder.RemoveCallback(this);
        }
        _surfaceView = null;
        _powerObserver?.Detach();
        _powerObserver = null;
        _inputDeviceObserver?.Detach();
        _inputDeviceObserver = null;
        // Configuration replacement keeps the process-level Jalium application
        // alive.  A late destroy from the old Activity generation must not shut
        // down a newer Activity or detach its Surface.
        if (!IsChangingConfigurations)
            AndroidActivityBridge.OnDestroy(_activityGeneration);

        if (_inputView != null)
        {
            _inputView.EditorAction -= OnImeEditorAction;
            _inputView.ApplyState(AndroidImeState.Disabled);
        }
        _keyboardObserver?.Detach();
        _keyboardObserver = null;

        // Null these so any UpdateImeState already queued onto the main thread
        // becomes a clean no-op instead of touching a detached view.
        _inputView = null;
        _inputMethodManager = null;

        // A late destroy must not remove the replacement Activity's controller.
        if (AndroidActivityBridge.IsCurrentActivity(_activityGeneration))
            AndroidActivityBridge.SetSoftKeyboardController(null);

        base.OnDestroy();
    }

    public override void OnLowMemory()
    {
        base.OnLowMemory();
        AndroidActivityBridge.OnLowMemory(_activityGeneration);
    }

    public override void OnTrimMemory(Android.Content.TrimMemory level)
    {
        base.OnTrimMemory(level);
        if (level < Android.Content.TrimMemory.RunningLow || level == Android.Content.TrimMemory.UiHidden)
            return;

        // BACKGROUND can simply mean the process joined Android's cached
        // list. Surface destruction already freed the swapchain, uploads
        // and scratch images. On a healthy device avoid recompiling all
        // pipelines on return. Stronger signals always release the device.
        if (level == Android.Content.TrimMemory.Background && CanKeepDetachedDevice())
            AndroidActivityBridge.TrimBackgroundCaches(_activityGeneration);
        else
            AndroidActivityBridge.OnLowMemory(_activityGeneration);
    }

    private bool CanKeepDetachedDevice()
    {
        try
        {
            if (GetSystemService(ActivityService) is not ActivityManager manager || manager.IsLowRamDevice)
                return false;

            using var info = new ActivityManager.MemoryInfo();
            manager.GetMemoryInfo(info);
            return !info.LowMemory && info.Threshold > 0 && info.AvailMem > info.Threshold;
        }
        catch (Java.Lang.RuntimeException)
        {
            // Unavailable vendor services must not prevent memory reclamation.
            return false;
        }
    }

    #endregion

    [DllImport("android")]
    private static extern nint ANativeWindow_fromSurface(nint jniEnv, nint surface);

    [DllImport("android")]
    private static extern void ANativeWindow_release(nint nativeWindow);
}
