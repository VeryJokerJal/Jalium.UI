using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Jalium.UI.Interop;
using Xunit.Abstractions;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class WindowEmptyStorageTests : IDisposable
{
    private readonly ITestOutputHelper _output;

    public WindowEmptyStorageTests(ITestOutputHelper output)
    {
        _output = output;
        RenderContextEmptyWindowTests.DrainAllContexts();
    }

    public void Dispose() => RenderContextEmptyWindowTests.DrainAllContexts();

    [RequiresWindowsBackendFact(RenderBackend.Software)]
    public void IdleWindow_CompactsFromItsNativeTimer_AndReadbackRestoresIdenticalPixels()
        => AssertIdleCompaction(postNativeActivation: false);

    [RequiresWindowsBackendFact(RenderBackend.Software)]
    public void NativeActivationRefresh_PresentsBeforeTheIdleTimerCompactsItsFramebuffer()
        => AssertIdleCompaction(postNativeActivation: true);

    private void AssertIdleCompaction(bool postNativeActivation)
    {
        var window = new Window { Title = "Idle framebuffer round trip", Width = 800, Height = 600 };
        try
        {
            window.Show();
            window.ForceRenderFrame();
            var target = Assert.IsType<RenderTarget>(window.RenderTarget);
            Assert.Equal(RenderBackend.Software, target.Backend);
            byte[] before = ReadPixels(target);
            ulong denseBytes = QueryOwnedBytes(target);
            Assert.True(denseBytes >= 1024u * 1024u);
            var timerStates = new List<string> { "initial: " + DescribeIdleState(window, target) };
            int timerMessages = 0;
            long presentedBeforePump = window.SuccessfulPresentCount;

            if (postNativeActivation)
            {
                // Posting to this HWND exercises OnActivateChanged's real
                // dispatcher render handoff without changing desktop focus.
                Assert.True(PostMessage(window.Handle, 0x0006, new nint(1), nint.Zero));
            }

            // PeekMessage can dispatch sent activation/window-position messages
            // even when its filter asks only for WM_TIMER. Those messages can
            // queue a full redraw; starving ProcessRender then correctly makes
            // the idle timer refuse compaction forever. Pump this HWND and its
            // dispatcher as the real message loop does. No forced frames, manual
            // compaction, application timer or collection satisfy the assertion.
            var clock = Stopwatch.StartNew();
            while (QueryOwnedBytes(target) >= denseBytes && clock.Elapsed < TimeSpan.FromSeconds(3))
            {
                window.Dispatcher.ProcessQueue();
                while (PeekMessage(out var message, window.Handle, 0, 0, 1))
                {
                    bool idleTimer = message.message == 0x0113 && message.wParam == new nint(0x4A4D454D);
                    if (idleTimer)
                        timerMessages++;
                    if (timerStates.Count < 24)
                        timerStates.Add($"before message 0x{message.message:X}: " + DescribeIdleState(window, target));
                    _ = TranslateMessage(in message);
                    _ = DispatchMessage(in message);
                    if (timerStates.Count < 24)
                        timerStates.Add($"after message 0x{message.message:X}: " + DescribeIdleState(window, target));
                }
                window.Dispatcher.ProcessQueue();
                Thread.Sleep(5);
            }

            ulong compactBytes = QueryOwnedBytes(target);
            _output.WriteLine($"Idle framebuffer: dense={denseBytes}, compact={compactBytes}, " +
                $"uniformSuffixBytes={UniformSuffixBytes(before, target.Width, target.Height)}, timerMessages={timerMessages}.");
            foreach (string state in timerStates)
                _output.WriteLine(state);
            _output.WriteLine("final: " + DescribeIdleState(window, target));
            Assert.True(denseBytes >= compactBytes + 1024u * 1024u,
                $"The idle timer did not reclaim one MiB: dense={denseBytes}, compact={compactBytes}, " +
                $"uniformSuffixBytes={UniformSuffixBytes(before, target.Width, target.Height)}, " +
                $"timerMessages={timerMessages}. {string.Join("; ", timerStates)}; " +
                "final: " + DescribeIdleState(window, target));
            Assert.True(timerMessages > 0, "The HWND's own idle timer must perform the compaction.");
            if (postNativeActivation)
                Assert.True(window.SuccessfulPresentCount > presentedBeforePump,
                    "The activation refresh must be presented before its framebuffer is compacted.");
            Assert.Same(target, window.RenderTarget);
            Assert.True(window.IsVisible);
            Assert.Equal(before, ReadPixels(target));
            Assert.True(QueryOwnedBytes(target) >= (ulong)target.Width * (ulong)target.Height * 4u);
        }
        finally
        {
            window.Close();
        }
    }

    [RequiresWindowsBackendFact(RenderBackend.Software)]
    public void ClosingBeforeIdleTimer_ReleasesTheTargetWithoutWaitingForTheTimer()
    {
        var window = new Window { Width = 800, Height = 600 };
        try
        {
            window.Show();
            window.ForceRenderFrame();
            var target = Assert.IsType<RenderTarget>(window.RenderTarget);
            Assert.True(QueryOwnedBytes(target) > 0);

            window.Close();

            Assert.False(target.IsValid);
            Assert.Null(window.RenderTarget);
            Assert.False(window.UsesAutomaticEmptySoftwareContext);
        }
        finally
        {
            window.Close();
        }
    }

    [RequiresWindowsBackendFact(RenderBackend.Software)]
    public void PendingVisualUpdate_DoesNotCompactImmediatelyBeforeItsNextDraw()
    {
        var window = new Window { Width = 800, Height = 600 };
        try
        {
            window.Show();
            window.ForceRenderFrame();
            var target = Assert.IsType<RenderTarget>(window.RenderTarget);
            ulong denseBytes = QueryOwnedBytes(target);
            window.RequestFullInvalidation();
            window.InvalidateWindow();

            // Make the already-armed one-shot due while the next frame is still
            // banked. No dispatcher pumping or forced collection is necessary.
            typeof(Window).GetField("_emptyStorageDueTick", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, 0L);
            typeof(Window).GetMethod("OnEmptyStorageTimer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, null);

            Assert.Equal(denseBytes, QueryOwnedBytes(target));
            Assert.Null(typeof(Window).GetField("_emptyStorageTarget", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window));
        }
        finally { window.Close(); }
    }

    private static ulong QueryOwnedBytes(RenderTarget target)
    {
        Assert.Equal(0, NativeMethods.RenderTargetQueryMainFramebufferOwnedBytes(target.Handle, out ulong bytes));
        return bytes;
    }

    private static string DescribeIdleState(Window window, RenderTarget target)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object? Value(string name) => typeof(Window).GetField(name, flags)!.GetValue(window);
        var layout = (LayoutManager)Value("_layoutManager")!;
        var dirty = (System.Collections.ICollection)Value("_dirtyElements")!;
        var free = (System.Collections.ICollection)Value("_dirtyFreeRects")!;
        return $"automatic={window.UsesAutomaticEmptySoftwareContext}, emptyState={window.CurrentEmptyRenderingState}, active={window.IsActive}, " +
            $"timerWindow={Value("_emptyStorageTimerWindow")}, dueIn={(long)Value("_emptyStorageDueTick")! - Environment.TickCount64}, " +
            $"timerTargetMatches={ReferenceEquals(Value("_emptyStorageTarget"), target)}, " +
            $"generation={Value("_renderLifecycleGeneration")}/{Value("_emptyStorageLifecycle")}, " +
            $"valid={target.IsValid}, drawing={target.IsDrawing}, layoutPending={layout.HasPendingLayout}, " +
            $"full={Value("_fullInvalidation")}, dirty={dirty.Count}, free={free.Count}, " +
            $"resize={Value("_hasPendingResize")}, sizing={Value("_isSizing")}, renderState={Value("_renderState")}, " +
            $"renderThread={Value("_rtActive")}, closing={Value("_isClosing")}, teardown={Value("_managedTeardownStarted")}, " +
            $"presents={window.SuccessfulPresentCount}";
    }

    private static ulong UniformSuffixBytes(byte[] pixels, int width, int height)
    {
        int stride = checked(width * 4);
        int color = pixels.Length - 4;
        int rows = 0;
        for (int y = height - 1; y >= 0; y--)
        {
            for (int x = 0; x < stride; x++)
                if (pixels[y * stride + x] != pixels[color + x % 4])
                    return (ulong)rows * (ulong)stride;
            rows++;
        }
        return (ulong)rows * (ulong)stride;
    }

    private static byte[] ReadPixels(RenderTarget target)
    {
        target.BeginDraw();
        Assert.Equal(JaliumResult.Ok, target.RequestReadback());
        target.EndDraw();
        byte[] pixels = new byte[checked(target.Width * target.Height * 4)];
        Assert.Equal(JaliumResult.Ok, target.FetchReadback(pixels, checked((uint)target.Width * 4u), out int width, out int height));
        Assert.Equal(target.Width, width);
        Assert.Equal(target.Height, height);
        return pixels;
    }

    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out MSG message, nint window, uint minimum, uint maximum, uint remove);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(in MSG message);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern nint DispatchMessage(in MSG message);
}
