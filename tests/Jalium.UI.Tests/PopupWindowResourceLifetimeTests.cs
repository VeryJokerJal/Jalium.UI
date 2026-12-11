using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Interop;
using Jalium.UI.Media;

namespace Jalium.UI.Tests;

[Collection("Application")]
public sealed class PopupWindowResourceLifetimeTests
{
    [RequiresWindowsBackendFact(RenderBackend.Software)]
    public void ClosingAPaintedPopupReleasesItsDrawingContextNativeResourcesAndBackendPins() =>
        AssertCloseReleasesResources(nativeDestroy: false);

    [RequiresWindowsBackendFact(RenderBackend.Software)]
    public void NativeDestroyOfAPaintedPopupReleasesItsDrawingContextNativeResourcesAndBackendPins() =>
        AssertCloseReleasesResources(nativeDestroy: true);

    private static void AssertCloseReleasesResources(bool nativeDestroy)
    {
        using var fixture = new PopupFixture();
        _ = fixture.PaintAndRead();
        using var retired = DrawingResources.Observe(fixture.Popup);
        var target = Assert.IsType<RenderTarget>(fixture.Popup.RenderTarget);
        var pinsBeforeClose = BackendPins(fixture.Context);
        var handle = fixture.Popup.Handle;

        if (nativeDestroy)
            Assert.True(DestroyWindow(handle));
        else
            fixture.Popup.Dispose();

        Assert.False(IsWindow(handle));
        Assert.Equal(nint.Zero, fixture.Popup.Handle);
        Assert.Null(fixture.Popup.RenderTarget);
        Assert.False(target.IsValid);
        retired.AssertResourcesReleased();
        Assert.Equal(pinsBeforeClose - retired.ResourceCount - 1, BackendPins(fixture.Context));
        Assert.True(fixture.Context.IsValid);
        Assert.Same(fixture.Context, RenderContext.Current);
        retired.AssertDrawingContextCollected();

        // Repeated disposal must not release the owner's resources or counters.
        var remainingPins = BackendPins(fixture.Context);
        fixture.Popup.Dispose();
        Assert.Equal(remainingPins, BackendPins(fixture.Context));
        Assert.True(fixture.Owner.RenderTarget!.IsValid);
    }

    [RequiresWindowsBackendFact(RenderBackend.Software)]
    public void ReplacingAPopupTargetClosesTheOldDrawingContextAndPreservesNativeContent()
    {
        using var fixture = new PopupFixture();
        var before = fixture.PaintAndRead();
        using var retired = DrawingResources.Observe(fixture.Popup);
        var oldTarget = Assert.IsType<RenderTarget>(fixture.Popup.RenderTarget);
        var pinsBeforeReplacement = BackendPins(fixture.Context);

        // Exercise the ordinary invalid-target replacement path with real
        // backend resources, not a fabricated target or context implementation.
        oldTarget.Dispose();
        Invoke(fixture.Popup, "EnsureRenderTarget", false);

        var replacement = Assert.IsType<RenderTarget>(fixture.Popup.RenderTarget);
        Assert.NotSame(oldTarget, replacement);
        Assert.True(replacement.IsValid);
        Assert.Same(fixture.Context, replacement.OwnerContext);
        retired.AssertResourcesReleased();
        Assert.Equal(pinsBeforeReplacement - retired.ResourceCount, BackendPins(fixture.Context));
        retired.AssertDrawingContextCollected();
        Assert.Equal(before, fixture.PaintAndRead());
    }

    [RequiresWindowsBackendFact(RenderBackend.Software)]
    public void RecoverablePopupFailureClosesTheDiscardedDrawingContextBeforeTheNextPresent()
    {
        using var fixture = new PopupFixture();
        var before = fixture.PaintAndRead();
        using var retired = DrawingResources.Observe(fixture.Popup);
        var target = Assert.IsType<RenderTarget>(fixture.Popup.RenderTarget);
        var pinsBeforeRecovery = BackendPins(fixture.Context);
        var failure = new RenderPipelineException(
            "End", JaliumResult.InvalidState, (int)JaliumResult.InvalidState,
            fixture.Popup.Handle, target.Width, target.Height, 96, 96,
            RenderBackend.Software.ToString());

        // Enter the same recovery handler as a recoverable native present
        // failure. The resources and both surrounding presents remain real.
        Assert.True((bool)Invoke(fixture.Popup, "TryRecoverFromRenderPipelineFailure", failure, "test")!);

        Assert.Same(target, fixture.Popup.RenderTarget);
        Assert.True(target.IsValid);
        retired.AssertResourcesReleased();
        Assert.Equal(pinsBeforeRecovery - retired.ResourceCount, BackendPins(fixture.Context));
        retired.AssertDrawingContextCollected();
        Assert.Equal(before, fixture.PaintAndRead());
    }

    private sealed class PopupFixture : IDisposable
    {
        internal RenderContext Context { get; }
        internal Window Owner { get; }
        internal PopupWindow Popup { get; }
        private readonly PopupRoot _root;

        internal PopupFixture()
        {
            RenderContextEmptyWindowTests.DrainAllContexts();
            Context = RenderContext.GetOrCreateCurrent(RenderBackend.Software);
            Owner = new Window
            {
                Width = 240,
                Height = 120,
                Title = "Popup lifetime owner",
                TitleBarStyle = WindowTitleBarStyle.Native,
                ShowActivated = false,
            };
            PopupWindow? createdPopup = null;
            try
            {
                Owner.Show();
                var popup = new Popup { StaysOpen = true, IsHitTestVisible = false };
                _root = new PopupRoot(popup, new NativeInk(), isLightDismiss: false);
                Popup = createdPopup = new PopupWindow(Owner, _root);
                Popup.Show(40, 40, 160, 56);
                Assert.Equal(RenderBackend.Software, Popup.RenderTarget!.Backend);
                Assert.Same(Context, Popup.RenderTarget.OwnerContext);
            }
            catch
            {
                try { createdPopup?.Dispose(); }
                finally
                {
                    Owner.Close();
                    RenderContextEmptyWindowTests.DrainAllContexts();
                }
                throw;
            }
        }

        internal byte[] PaintAndRead()
        {
            var previousPresents = Popup.SuccessfulPresentCount;
            Invoke(Popup, "RenderFrame");
            Assert.True(Popup.SuccessfulPresentCount > previousPresents,
                "The real popup surface did not complete a native present.");
            var target = Assert.IsType<RenderTarget>(Popup.RenderTarget);
            target.BeginDraw();
            Assert.Equal(JaliumResult.Ok, target.RequestReadback());
            target.EndDraw();
            var pixels = new byte[target.Width * target.Height * 4];
            Assert.Equal(JaliumResult.Ok,
                target.FetchReadback(pixels, (uint)target.Width * 4, out var width, out var height));
            Assert.Equal(target.Width, width);
            Assert.Equal(target.Height, height);

            var glyphPixels = 0;
            for (var i = 0; i < pixels.Length; i += 4)
                if (pixels[i] > 160 && pixels[i + 1] > 160 && pixels[i + 2] > 160)
                    glyphPixels++;
            Assert.True(glyphPixels > 20, $"The popup's native text had only {glyphPixels} visible pixels.");
            return pixels;
        }

        public void Dispose()
        {
            try { Popup.Dispose(); }
            finally
            {
                _root.Detach();
                Owner.Close();
                RenderContextEmptyWindowTests.DrainAllContexts();
            }
        }
    }

    private sealed class NativeInk : FrameworkElement
    {
        private readonly FormattedText _text = new("Popup native ink", "Segoe UI", 18)
        {
            Foreground = Brushes.White,
        };

        protected override Size MeasureOverride(Size availableSize) => new(160, 56);

        protected override void OnRender(DrawingContext drawing)
        {
            drawing.DrawRectangle(Brushes.Black, null, new Rect(RenderSize));
            drawing.DrawText(_text, new Point(8, 8));
        }
    }

    private sealed class DrawingResources(
        WeakReference<RenderTargetDrawingContext> context,
        NativeBrush[] brushes,
        NativeTextFormat[] formats) : IDisposable
    {
        internal int ResourceCount => brushes.Length + formats.Length;

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static DrawingResources Observe(PopupWindow popup)
        {
            var drawing = Assert.IsType<RenderTargetDrawingContext>(Field(popup, "_drawingContext"));
            var observedBrushes = Assert.IsAssignableFrom<IDictionary>(Field(drawing, "_brushCache"))
                .Values.Cast<NativeBrush>().ToArray();
            var observedFormats = Assert.IsAssignableFrom<IDictionary>(Field(drawing, "_textFormatCache"))
                .Values.Cast<NativeTextFormat>().ToArray();
            Assert.NotEmpty(observedBrushes);
            Assert.NotEmpty(observedFormats);
            Assert.Equal(0, drawing.CachedBitmapCount);
            Assert.All(observedBrushes, brush => Assert.True(brush.IsValid));
            Assert.All(observedFormats, format => Assert.True(format.IsValid));
            return new(new(drawing), observedBrushes, observedFormats);
        }

        internal void AssertResourcesReleased()
        {
            Assert.All(brushes, brush => Assert.False(brush.IsValid));
            Assert.All(formats, format => Assert.False(format.IsValid));
        }

        internal void AssertDrawingContextCollected()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.False(context.TryGetTarget(out _),
                "ImageSource static events retained the retired popup drawing context.");
        }

        public void Dispose()
        {
            // A failing lifetime assertion must not leak its event subscription
            // into later tests. This runs only after the actual assertions.
            if (context.TryGetTarget(out var drawing))
            {
                drawing.Close();
                drawing.ClearCache();
            }
        }
    }

    private static int BackendPins(RenderContext context) => (int)Field(context, "_activeRenderTargetCount")!;

    private static object? Field(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);

    private static object? Invoke(object target, string name, params object?[] arguments)
    {
        try
        {
            return target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(target, arguments);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);
}
