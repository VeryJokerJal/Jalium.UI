using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Jalium.UI.Interop;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class RenderContextDevicePrewarmTests : IDisposable
{
    private static readonly object ContextGate = typeof(RenderContext)
        .GetField("s_sync", BindingFlags.NonPublic | BindingFlags.Static)!
        .GetValue(null)!;

    private static readonly FieldInfo ActiveResourceCountField = typeof(RenderContext)
        .GetField("_activeRenderTargetCount", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private readonly Dictionary<string, string?> _environment = new(StringComparer.Ordinal)
    {
        [RenderBackendSelector.BackendOverrideEnvironmentVariable] =
            Environment.GetEnvironmentVariable(RenderBackendSelector.BackendOverrideEnvironmentVariable),
        [RenderBackendSelector.GpuPreferenceEnvironmentVariable] =
            Environment.GetEnvironmentVariable(RenderBackendSelector.GpuPreferenceEnvironmentVariable),
        [RenderBackendSelector.EngineOverrideEnvironmentVariable] =
            Environment.GetEnvironmentVariable(RenderBackendSelector.EngineOverrideEnvironmentVariable),
    };

    public RenderContextDevicePrewarmTests()
    {
        foreach (var name in _environment.Keys)
            Environment.SetEnvironmentVariable(name, null);
        DrainAllContexts();
    }

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public async Task D3D12Prewarm_CanCreateTargetAndRenderTextAfterCompletion()
    {
        using var context = CreateD3D12Context();
        var handle = context.Handle;
        var generation = context.Generation;

        Assert.True(await WaitForPrewarm(context.PrewarmDeviceAsync()));

        Assert.Equal(handle, context.Handle);
        Assert.Equal(generation, context.Generation);
        Assert.Same(context, RenderContext.Current);
        Assert.Equal(0, GetActiveResourceCount(context));
        VerifyRenderedText(context);
        Assert.Equal(0, GetActiveResourceCount(context));
        context.Dispose();
        // A cached successful task cannot make a disposed context usable again.
        Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = context.PrewarmDeviceAsync();
        });
    }

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public async Task D3D12Prewarm_AndImmediateTargetCreation_KeepBothTargetsUsable()
    {
        using var context = CreateD3D12Context();
        var handle = context.Handle;
        var prewarm = context.PrewarmDeviceAsync();
        try
        {
            // Start the normal UI path without waiting for the background device
            // operation. Each HWND is created, used and destroyed on this thread.
            VerifyRenderedText(context, prewarm);
            Assert.True(await WaitForPrewarm(prewarm));
            VerifyRenderedText(context);

            Assert.Equal(handle, context.Handle);
            Assert.Same(context, RenderContext.Current);
            Assert.Equal(0, GetActiveResourceCount(context));
        }
        finally
        {
            await WaitForPrewarm(prewarm);
        }
    }

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public async Task D3D12Prewarm_ConcurrentRequests_ReuseTaskAndReleaseOneLease()
    {
        using var context = CreateD3D12Context();
        var requests = new Task<bool>[16];
        try
        {
            // Holding the existing lifetime gate prevents the worker from
            // releasing its lease, regardless of how quickly native work ends.
            lock (ContextGate)
            {
                requests[0] = context.PrewarmDeviceAsync();
                requests[1] = context.PrewarmDeviceAsync();
                Assert.Same(requests[0], requests[1]);
                Assert.False(requests[0].IsCompleted);
                Assert.Equal(1, GetActiveResourceCount(context));
            }

            Parallel.For(2, requests.Length, index =>
                requests[index] = context.PrewarmDeviceAsync());

            Assert.All(requests, request => Assert.Same(requests[0], request));
            Assert.True(await WaitForPrewarm(requests[0]));
            Assert.Same(requests[0], context.PrewarmDeviceAsync());
            Assert.Equal(0, GetActiveResourceCount(context));
        }
        finally
        {
            await Task.WhenAll(requests.Where(request => request is not null))
                .WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public async Task D3D12Prewarm_DisposeWhilePending_KeepsNativeAliveUntilCompletion()
    {
        using var context = CreateD3D12Context();
        var handle = context.Handle;
        Task<bool>? prewarm = null;
        try
        {
            lock (ContextGate)
            {
                prewarm = context.PrewarmDeviceAsync();
                Assert.Equal(1, GetActiveResourceCount(context));

                context.Dispose();

                Assert.False(context.IsValid);
                Assert.Equal(handle, context.Handle);
                Assert.Null(RenderContext.Current);
                Assert.Equal(1, GetActiveResourceCount(context));
                Assert.False(prewarm.IsCompleted);
            }

            // Disposal can make the now-unneeded optimization return false.
            // Either result must finish only after releasing the native pin.
            await WaitForPrewarm(prewarm);
            Assert.True(prewarm.IsCompletedSuccessfully);
            Assert.Equal(nint.Zero, context.Handle);
            Assert.Equal(0, GetActiveResourceCount(context));
            Assert.Null(RenderContext.Current);
            Assert.Throws<ObjectDisposedException>(() =>
            {
                _ = context.PrewarmDeviceAsync();
            });
        }
        finally
        {
            if (prewarm is not null)
                await WaitForPrewarm(prewarm);
        }
    }

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public async Task D3D12Prewarm_ForceReplaceWhilePending_DoesNotResurrectRetiredContext()
    {
        using var first = CreateD3D12Context();
        var handle = first.Handle;
        RenderContext? replacement = null;
        Task<bool>? prewarm = null;
        try
        {
            lock (ContextGate)
            {
                prewarm = first.PrewarmDeviceAsync();
                replacement = RenderContext.GetOrCreateCurrent(
                    RenderBackend.D3D12, GpuPreference.HighPerformance, forceReplace: true);

                Assert.NotSame(first, replacement);
                Assert.Same(replacement, RenderContext.Current);
                Assert.True(first.IsValid);
                Assert.Equal(handle, first.Handle);
                Assert.Equal(1, GetActiveResourceCount(first));
                Assert.False(prewarm.IsCompleted);
            }

            await WaitForPrewarm(prewarm);
            Assert.False(first.IsValid);
            Assert.Equal(nint.Zero, first.Handle);
            Assert.Equal(0, GetActiveResourceCount(first));
            Assert.Same(replacement, RenderContext.Current);
            Assert.Same(replacement, RenderContext.GetOrCreateCurrent());

            Assert.True(await WaitForPrewarm(replacement.PrewarmDeviceAsync()));
            VerifyRenderedText(replacement);
        }
        finally
        {
            try
            {
                if (prewarm is not null)
                    await WaitForPrewarm(prewarm);
            }
            finally
            {
                replacement?.Dispose();
            }
        }
    }

    [RequiresBackendFact(RenderBackend.Software)]
    public void Prewarm_DisposedContext_ThrowsBeforeScheduling()
    {
        using var context = new RenderContext(RenderBackend.Software);
        context.Dispose();

        Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = context.PrewarmDeviceAsync();
        });
        Assert.Equal(0, GetActiveResourceCount(context));
        Assert.Equal(nint.Zero, context.Handle);
        Assert.Null(RenderContext.Current);
    }

    [RequiresWindowsBackendFact(RenderBackend.D3D12)]
    public async Task Prewarm_ExplicitAutoGpuPreference_DoesNotCommitDeviceWithoutWindow()
    {
        // D3D12 normally normalizes Auto to HighPerformance. This explicit
        // environment choice retains monitor/OS affinity until an HWND exists.
        Environment.SetEnvironmentVariable(
            RenderBackendSelector.GpuPreferenceEnvironmentVariable, "auto");
        using var context = new RenderContext(RenderBackend.D3D12, GpuPreference.Auto);
        Assert.Equal(GpuPreference.Auto, context.GpuPreference);

        var prewarm = context.PrewarmDeviceAsync();

        Assert.True(prewarm.IsCompletedSuccessfully);
        Assert.False(await WaitForPrewarm(prewarm));
        Assert.Equal(0, GetActiveResourceCount(context));
        Assert.Same(context, RenderContext.Current);
        VerifyRenderedText(context);
    }

    [RequiresWindowsBackendFact(RenderBackend.Software)]
    public async Task Prewarm_SoftwareContext_ReturnsFalseAndSynchronousRenderingStillWorks()
    {
        using var context = new RenderContext(RenderBackend.Software);
        Assert.Equal(RenderBackend.Software, context.Backend);

        var prewarm = context.PrewarmDeviceAsync();

        Assert.True(prewarm.IsCompletedSuccessfully);
        Assert.False(await WaitForPrewarm(prewarm));
        Assert.Equal(0, GetActiveResourceCount(context));
        VerifyRenderedText(context);
        Assert.Equal(0, GetActiveResourceCount(context));
    }

    [RequiresLegacyDevicePrewarmCoreFact]
    public async Task Prewarm_LegacyCoreWithoutEntryPoint_ReturnsFalseAndSynchronousRenderingStillWorks()
    {
        using var context = CreateD3D12Context();
        var handle = context.Handle;

        Assert.False(await WaitForPrewarm(context.PrewarmDeviceAsync()));
        Assert.Equal(0, GetActiveResourceCount(context));
        // An unsupported optimization can be retried without leaking a lease.
        Assert.False(await WaitForPrewarm(context.PrewarmDeviceAsync()));
        Assert.Equal(0, GetActiveResourceCount(context));
        Assert.Equal(handle, context.Handle);
        Assert.Same(context, RenderContext.Current);
        VerifyRenderedText(context);
    }

    private static RenderContext CreateD3D12Context()
    {
        var context = new RenderContext(
            RenderBackend.D3D12, GpuPreference.HighPerformance, RenderingEngine.Impeller);
        Assert.Equal(RenderBackend.D3D12, context.Backend);
        return context;
    }

    private static Task<bool> WaitForPrewarm(Task<bool> task)
        => task.WaitAsync(TimeSpan.FromSeconds(30));

    private static int GetActiveResourceCount(RenderContext context)
    {
        lock (ContextGate)
            return (int)ActiveResourceCountField.GetValue(context)!;
    }

    private static void VerifyRenderedText(RenderContext context, Task<bool>? concurrentPrewarm = null)
    {
        const int width = 192, height = 64;
        using var window = new HiddenNativeWindow(width, height);
        using var target = context.CreateRenderTarget(window.Hwnd, width, height);
        using var white = context.CreateSolidBrush(1, 1, 1);
        using var format = context.CreateTextFormat("Segoe UI", 16);
        Assert.True(target.IsValid);
        Assert.Same(context, target.OwnerContext);
        Assert.True(format.IsValid);
        var metrics = format.MeasureText("Jalium ready", width, height);
        Assert.True(metrics.LineHeight > 0);
        Assert.True(metrics.WidthIncludingTrailingWhitespace > 0);
        target.SetDpi(96, 96);

        for (var frame = 0; frame < 2; frame++)
        {
            if (frame == 1 && concurrentPrewarm is not null)
            {
                // Keep the first target alive across completion, then draw it
                // again. Replacing its device during a racing initialization
                // must not leave an apparently successful but unusable target.
                // Staying on this thread also preserves HWND ownership.
                Assert.True(SpinWait.SpinUntil(
                    () => concurrentPrewarm.IsCompleted, TimeSpan.FromSeconds(30)),
                    "Device preparation did not finish while the target was alive.");
            }
            target.SetFullInvalidation();
            var wait = Stopwatch.StartNew();
            while (!target.TryBeginDraw())
            {
                Assert.True(wait.ElapsedMilliseconds < 5000, "The prewarmed target did not become drawable.");
                Thread.Sleep(1);
            }
            target.Clear(0, 0, 0, 1);
            target.DrawText("Jalium ready", format, 8, 8, width - 16, height - 16, white);
            if (frame == 1)
                Assert.Equal(JaliumResult.Ok, target.RequestReadback());
            Assert.Equal(JaliumResult.Ok, target.TryEndDraw());
        }

        var pixels = new byte[width * height * 4];
        Assert.Equal(JaliumResult.Ok,
            target.FetchReadback(pixels, width * 4u, out var actualWidth, out var actualHeight));
        Assert.Equal(width, actualWidth);
        Assert.Equal(height, actualHeight);
        var visibleTextPixels = Enumerable.Range(0, width * height).Count(pixel =>
            pixels[pixel * 4] > 32 && pixels[pixel * 4 + 1] > 32 && pixels[pixel * 4 + 2] > 32);
        Assert.True(visibleTextPixels > 30,
            $"Expected visible text after device initialization; found {visibleTextPixels} bright pixels.");
    }

    public void Dispose()
    {
        try
        {
            DrainAllContexts();
        }
        finally
        {
            foreach (var (name, value) in _environment)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    private static void DrainAllContexts()
    {
        RenderContext.Current?.Dispose();
        var pool = typeof(RenderContext).GetField(
            "_emptyWindowSoftwareContext", BindingFlags.NonPublic | BindingFlags.Static);
        (pool?.GetValue(null) as RenderContext)?.Dispose();
        var retired = typeof(RenderContext).GetField(
            "_retiredContexts", BindingFlags.NonPublic | BindingFlags.Static);
        if (retired?.GetValue(null) is IEnumerable contexts)
            foreach (var context in contexts.Cast<RenderContext>().ToArray())
                context.Dispose();
    }
}

// The normal cohort runs against the new export. A separate copy of the test
// output can load an older, matching native DLL set to exercise compatibility.
internal sealed class RequiresLegacyDevicePrewarmCoreFactAttribute : FactAttribute
{
    public RequiresLegacyDevicePrewarmCoreFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "The legacy core fixture requires Windows D3D12.";
        else if (!BackendAvailabilityProbe.IsAvailable(RenderBackend.D3D12, out var reason))
            Skip = reason;
        else
        {
            var core = GetModuleHandle("jalium.native.core.dll");
            if (core == nint.Zero)
                Skip = "The backend probe did not load jalium.native.core.dll.";
            else if (NativeLibrary.TryGetExport(core, "jalium_context_prewarm_device", out _))
                Skip = "This case requires a legacy native core without jalium_context_prewarm_device.";
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string moduleName);
}
