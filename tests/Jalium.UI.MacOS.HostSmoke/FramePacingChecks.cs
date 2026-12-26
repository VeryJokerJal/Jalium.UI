using AppKit;
using Foundation;
using Jalium.UI.Controls;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.UI.Threading;
using ObjCRuntime;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Jalium.UI.MacOS;

// A short, opt-in hardware probe. Its numbers describe this simple scene and
// this device; deterministic scheduler tests cover refresh rates unavailable here.
internal static class FramePacingChecks
{
    internal static int Run()
    {
        string output = Environment.GetEnvironmentVariable("JALIUM_FRAME_PACING_OUTPUT")
            ?? throw new InvalidOperationException("Set JALIUM_FRAME_PACING_OUTPUT to the result JSON path.");
        string bridge = Environment.GetEnvironmentVariable("JALIUM_FRAME_PACING_BRIDGE")
            ?? throw new InvalidOperationException("Set JALIUM_FRAME_PACING_BRIDGE to the test instrumentation dylib.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        var application = NSApplication.SharedApplication;
        application.ActivationPolicy = NSApplicationActivationPolicy.Regular;
        using var host = new ProbeHost();
        application.Delegate = host;
        application.FinishLaunching();
        using (var launch = NSNotification.FromName(NSApplication.DidFinishLaunchingNotification, application))
            host.DidFinishLaunching(launch);

        var scene = new Scene(bridge);
        NSTimer? timer = null;
        bool finished = false;
        int result = 1;
        void Finish(Exception? error)
        {
            if (finished) return;
            finished = true;
            timer?.Invalidate();
            try { scene.Cleanup(); }
            catch (Exception cleanupError) { error ??= cleanupError; }
            try { host.Stop(); }
            catch (Exception cleanupError) { error ??= cleanupError; }
            try
            {
                var report = new
                {
                    succeeded = error is null && scene.Restored,
                    error = error?.ToString(),
                    scene.Restored,
                    processId = Environment.ProcessId,
                    os = RuntimeInformation.OSDescription,
                    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                    backend = scene.Backend,
                    renderingMode = "macOS inline recording with native asynchronous Metal presentation",
                    submittedFrameCount = (long?)null,
                    submittedFrameCountAvailable = false,
                    instrumentation = "Target CAMetalLayer.nextDrawable plus MTLDrawable.addPresentedHandler/presentedTime; restored on completion",
                    scene.Phases,
                    limitations = "A lightweight 900x560 window, one physical display, no physical input latency measurement. Presentation timestamps are Metal's reported presentation, not an external scan-out sensor."
                };
                string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(output, json);
                Console.WriteLine(json);
                result = error is null && scene.Restored ? 0 : 1;
            }
            finally
            {
                application.Stop(application);
                using var wake = NSEvent.OtherEvent(NSEventType.ApplicationDefined, default, 0, 0, 0, null, 0, 0, 0);
                application.PostEvent(wake, false);
            }
        }

        application.BeginInvokeOnMainThread(() =>
        {
            try { scene.Start(); }
            catch (Exception error) { Finish(error); }
        });
        timer = NSTimer.CreateRepeatingScheduledTimer(.025, _ =>
        {
            if (finished) return;
            try { if (scene.Advance()) Finish(null); }
            catch (Exception error) { Finish(error); }
        });
        try { application.Run(); }
        finally
        {
            if (!finished) Finish(new InvalidOperationException("The AppKit loop exited before all probe phases completed."));
            timer.Dispose();
        }
        return result;
    }

    private sealed class ProbeHost : NSApplicationDelegate
    {
        private JaliumApp? _host;
        public override void DidFinishLaunching(NSNotification notification)
        {
            if (_host is not null) return;
            _host = AppBuilder.CreateBuilder(new AppBuilderSettings { DisableDefaults = true })
                .Build().UseApplication(() => new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown });
            _host.StartHosted();
        }
        internal void Stop()
        {
            var host = _host;
            _host = null;
            host?.StopHosted();
        }
    }

    private sealed class Scene(string bridge)
    {
        private const int SampleCapacity = 16384;
        private static readonly Phase[] Plan =
        [
            new("active", 5, true, false),
            new("idle", 2, false, false),
            new("hidden", 2, true, true),
            new("resumed", 5, true, false),
        ];
        private readonly Stopwatch _lifetime = Stopwatch.StartNew();
        private readonly List<long> _clockTimes = new(SampleCapacity);
        private readonly List<long> _renderTimes = new(SampleCapacity);
        private readonly Process _process = Process.GetCurrentProcess();
        private NativePresentationProbe? _native;
        private Window? _window;
        private MovingSurface? _surface;
        private DispatcherTimer? _animation;
        private bool _started, _installed, _measuring, _draining;
        private int _phase;
        private long _phaseStart;
        private double _measureStart, _cpuStart;
        private long _drainStart;
        private double _measuredSeconds, _cpuMs, _presentationSeconds;
        private int _managedSamplesDropped;
        internal readonly List<object> Phases = [];
        internal bool Restored;
        internal string? Backend;

        internal void Start()
        {
            var context = RenderContext.GetOrCreateCurrent(RenderBackend.Metal, forceReplace: true);
            context.DefaultRenderingEngine = RenderingEngine.Impeller;
            _native = new NativePresentationProbe(bridge);
            _surface = new MovingSurface(this);
            _window = new Window
            {
                Title = "Jalium frame pacing probe",
                Width = 900,
                Height = 560,
                TitleBarStyle = WindowTitleBarStyle.Native,
                Background = new SolidColorBrush(Color.FromRgb(18, 24, 34)),
                Content = _surface,
            };
            _window.Show();
            _window.UpdateLayout();
            CompositionTarget.Rendering += OnRendering;
            _animation = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.Zero };
            _animation.Tick += (_, _) =>
            {
                _surface.MotionSeconds = _lifetime.Elapsed.TotalSeconds;
                _surface.InvalidateVisual();
            };
            if (int.TryParse(Environment.GetEnvironmentVariable("JALIUM_FRAME_PACING_MAX_FPS"), out int maximum)
                && maximum is >= 10 and <= 1000)
                SetPowerLimit(maximum);
            _started = true;
            ApplyPhase();
        }

        internal bool Advance()
        {
            if (_lifetime.Elapsed.TotalSeconds > 30)
                throw new TimeoutException("Frame pacing probe exceeded its 30-second limit.");
            if (!_started) return false;
            if (!_installed)
            {
                Backend = _window!.RenderTarget?.Backend.ToString();
                _installed = _native!.Install(_window.Handle);
                if (!_installed && _lifetime.Elapsed.TotalSeconds > 5)
                    throw new InvalidOperationException("The test window did not acquire a CAMetalLayer.");
                if (!_installed) return false;
            }

            double elapsed = Stopwatch.GetElapsedTime(_phaseStart).TotalSeconds;
            if (!_measuring && !_draining)
            {
                // Let initial pipeline creation and the idle keep-alive window
                // settle before measuring. No system display setting is changed.
                if (elapsed < (_phase == 0 ? 2 : .5)) return false;
                _clockTimes.Clear();
                _renderTimes.Clear();
                _managedSamplesDropped = 0;
                _native!.Begin();
                _process.Refresh();
                _cpuStart = _process.TotalProcessorTime.TotalMilliseconds;
                _measureStart = _lifetime.Elapsed.TotalSeconds;
                _phaseStart = Stopwatch.GetTimestamp();
                _measuring = true;
                return false;
            }

            if (!_draining)
            {
                if (elapsed < Plan[_phase].Seconds) return false;
                _measuring = false;
                _presentationSeconds = _native!.Close();
                _measuredSeconds = _lifetime.Elapsed.TotalSeconds - _measureStart;
                _process.Refresh();
                _cpuMs = _process.TotalProcessorTime.TotalMilliseconds - _cpuStart;
                _drainStart = Stopwatch.GetTimestamp();
                _draining = true;
                return false;
            }

            // Presentation callbacks can arrive after their frame was displayed.
            // Keep the scene alive briefly, then select native samples by their
            // presentation timestamp in the closed measurement window.
            if (Stopwatch.GetElapsedTime(_drainStart).TotalSeconds < .2) return false;
            var native = _native!.End();
            int refresh = GetRate("RefreshRate");
            int target = GetRate("TargetFrameRate");
            var nativeWindow = Runtime.GetNSObject<NSView>(_window!.Handle)?.Window;
            Phases.Add(new
            {
                name = Plan[_phase].Name,
                measuredSeconds = _measuredSeconds,
                presentationMeasurementSeconds = _presentationSeconds,
                presentationCallbackDrainMilliseconds = 200,
                detectedRefreshHz = refresh,
                targetFrameRate = target,
                appActive = NSApplication.SharedApplication.Active,
                windowVisible = nativeWindow?.IsVisible,
                windowMinimized = nativeWindow?.IsMiniaturized,
                windowOcclusion = nativeWindow?.OcclusionState.ToString(),
                cpuMilliseconds = _cpuMs,
                cpuPercentOfOneCore = _cpuMs / (_measuredSeconds * 10),
                workingSetBytes = _process.WorkingSet64,
                animationClock = Summarize(_clockTimes.Select(t => (double)t / Stopwatch.Frequency).ToArray(), _measuredSeconds, target),
                renderRecording = Summarize(_renderTimes.Select(t => (double)t / Stopwatch.Frequency).ToArray(), _measuredSeconds, target),
                metalPresentation = Summarize(native.Times, _presentationSeconds, target),
                native.DrawableAcquisitions,
                native.UnavailableDrawables,
                native.DroppedSamples,
                native.PendingCallbacks,
                managedSamplesDropped = _managedSamplesDropped,
            });
            if (Plan[_phase].Animate && !Plan[_phase].Hidden && native.Times.Length < 2)
                throw new InvalidOperationException("The active scene produced too few Metal presentations to measure.");
            _draining = false;
            if (++_phase == Plan.Length) return true;
            ApplyPhase();
            return false;
        }

        private void ApplyPhase()
        {
            var phase = Plan[_phase];
            if (phase.Hidden) _window!.Hide();
            else _window!.Show();
            if (phase.Animate) _animation!.Start();
            else _animation!.Stop();
            _phaseStart = Stopwatch.GetTimestamp();
        }

        private void OnRendering(object? sender, EventArgs args)
        {
            if (_measuring) Record(_clockTimes);
        }

        internal void OnRender()
        {
            if (_measuring) Record(_renderTimes);
        }

        private void Record(List<long> samples)
        {
            if (samples.Count < SampleCapacity) samples.Add(Stopwatch.GetTimestamp());
            else _managedSamplesDropped++;
        }

        internal void Cleanup()
        {
            _measuring = false;
            _animation?.Stop();
            CompositionTarget.Rendering -= OnRendering;
            try { _window?.Close(); }
            finally
            {
                Restored = _native?.Restore() ?? true;
                SetPowerLimit(null);
                _process.Dispose();
            }
        }

        private static int GetRate(string name) => (int)typeof(CompositionTarget)
            .GetProperty(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

        private static void SetPowerLimit(int? rate) => typeof(CompositionTarget)
            .GetMethod("SetPowerFrameRateLimit", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [rate, false]);
    }

    private sealed record Phase(string Name, double Seconds, bool Animate, bool Hidden);

    private static object Summarize(double[] timestamps, double elapsed, int target)
    {
        Array.Sort(timestamps);
        double[] intervals = timestamps.Zip(timestamps.Skip(1), (before, after) => (after - before) * 1000)
            .Where(interval => interval > 0).Order().ToArray();
        double? Percentile(double fraction) => intervals.Length == 0 ? null
            : intervals[(int)Math.Ceiling(fraction * intervals.Length) - 1];
        double budgetMs = 1000.0 / target;
        return new
        {
            frames = timestamps.Length,
            framesPerSecond = timestamps.Length / elapsed,
            cadenceFps = timestamps.Length < 2 || timestamps[^1] <= timestamps[0] ? (double?)null
                : (timestamps.Length - 1) / (timestamps[^1] - timestamps[0]),
            p50IntervalMs = Percentile(.5),
            p95IntervalMs = Percentile(.95),
            p99IntervalMs = Percentile(.99),
            maximumIntervalMs = intervals.Length == 0 ? (double?)null : intervals[^1],
            intervalsOverOneAndHalfBudgets = intervals.Count(interval => interval > budgetMs * 1.5),
            frameBudgetMs = budgetMs,
        };
    }

    private sealed class MovingSurface(Scene scene) : FrameworkElement
    {
        private readonly SolidColorBrush _track = new(Color.FromRgb(38, 49, 66));
        private readonly SolidColorBrush _tile = new(Color.FromRgb(55, 168, 245));
        internal double MotionSeconds;
        protected override void OnRender(DrawingContext context)
        {
            scene.OnRender();
            double width = Math.Max(1, ActualWidth - 100);
            for (int lane = 0; lane < 12; lane++)
            {
                double y = 12 + lane * 36;
                context.DrawRectangle(_track, null, new Rect(20, y, width + 60, 24));
                double x = 20 + (MotionSeconds * (130 + lane * 8) + lane * 50) % width;
                context.DrawRectangle(_tile, null, new Rect(x, y, 60, 24));
            }
        }
    }

    private unsafe sealed class NativePresentationProbe
    {
        private readonly delegate* unmanaged[Cdecl]<nint, int> _install;
        private readonly delegate* unmanaged[Cdecl]<int> _begin;
        private readonly delegate* unmanaged[Cdecl]<double> _close;
        private readonly delegate* unmanaged[Cdecl]<double*, int, ulong*, ulong*, ulong*, ulong*, int> _end;
        private readonly delegate* unmanaged[Cdecl]<int> _restore;
        internal NativePresentationProbe(string path)
        {
            nint library = NativeLibrary.Load(Path.GetFullPath(path));
            _install = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(library, "jalium_frame_probe_install");
            _begin = (delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(library, "jalium_frame_probe_begin");
            _close = (delegate* unmanaged[Cdecl]<double>)NativeLibrary.GetExport(library, "jalium_frame_probe_close");
            _end = (delegate* unmanaged[Cdecl]<double*, int, ulong*, ulong*, ulong*, ulong*, int>)NativeLibrary.GetExport(library, "jalium_frame_probe_end");
            _restore = (delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(library, "jalium_frame_probe_restore");
            // Keep this small test dylib loaded until process exit: drawable
            // handlers queued before restoration may still finish afterwards.
        }
        internal bool Install(nint view) => _install(view) == 1;
        internal void Begin()
        {
            if (_begin() != 1) throw new InvalidOperationException("Unable to start presentation instrumentation.");
        }
        internal double Close() => _close();
        internal (double[] Times, ulong DrawableAcquisitions, ulong UnavailableDrawables, ulong DroppedSamples, ulong PendingCallbacks) End()
        {
            var times = new double[65536];
            ulong acquisitions = 0, unavailable = 0, dropped = 0, pending = 0;
            int count;
            fixed (double* pointer = times)
                count = _end(pointer, times.Length, &acquisitions, &unavailable, &dropped, &pending);
            Array.Resize(ref times, count);
            return (times, acquisitions, unavailable, dropped, pending);
        }
        internal bool Restore() => _restore() == 1;
    }
}
