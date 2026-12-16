using System.Runtime.InteropServices;
using Jalium.UI.Interop;
using static Jalium.UI.Interop.Win32.Win32Constants;
using static Jalium.UI.Interop.Win32.Win32GdiMethods;
using static Jalium.UI.Interop.Win32.Win32Methods;

namespace Jalium.UI;

public partial class Window
{
    private const string LiveResizeEdgeProperty = "Jalium.UI.LiveResizeEdge";
    private const string LiveResizeCaptionHeightProperty = "Jalium.UI.LiveResizeCaptionHeight";
    private int _nativeResizeEdge;
    private int _nativeResizeCaptionHeight;
    private bool _nativeResizeEdgeHintPublished;

    private void PublishLiveResizeEdge(int edge)
    {
        if (edge is < 1 or > 8 || Handle == 0)
            return;
        int captionHeight = edge is 3 or 4 or 5 && IsTitleBarVisible() && TitleBar is { } caption
            ? (int)Math.Clamp(Math.Ceiling((caption.VisualBounds.Y + GetCurrentTitleBarHeightDip()) * _dpiScale), 0, int.MaxValue)
            : 0;
        if (_nativeResizeEdgeHintPublished && _nativeResizeEdge == edge && _nativeResizeCaptionHeight == captionHeight)
            return;
        if (captionHeight != _nativeResizeCaptionHeight)
        {
            if (captionHeight == 0)
                _ = RemoveWin32WindowProperty(Handle, LiveResizeCaptionHeightProperty);
            else if (!SetWin32WindowProperty(Handle, LiveResizeCaptionHeightProperty, captionHeight))
                captionHeight = _nativeResizeCaptionHeight;
            _nativeResizeCaptionHeight = captionHeight;
        }
        if (SetWin32WindowProperty(Handle, LiveResizeEdgeProperty, edge))
        {
            _nativeResizeEdge = edge;
            _nativeResizeEdgeHintPublished = true;
        }
    }

    private void ClearLiveResizeEdge()
    {
        if (_nativeResizeEdgeHintPublished && Handle != 0)
            _ = RemoveWin32WindowProperty(Handle, LiveResizeEdgeProperty);
        if (_nativeResizeCaptionHeight != 0 && Handle != 0)
            _ = RemoveWin32WindowProperty(Handle, LiveResizeCaptionHeightProperty);
        _nativeResizeCaptionHeight = 0;
        _nativeResizeEdge = 0;
        _nativeResizeEdgeHintPublished = false;
    }

    [LibraryImport("user32.dll", EntryPoint = "SetPropW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWin32WindowProperty(nint window, string name, nint value);

    [LibraryImport("user32.dll", EntryPoint = "RemovePropW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint RemoveWin32WindowProperty(nint window, string name);

    internal static int ComputeLiveResizePreservation(
        (int left, int top, int right, int bottom) oldClient,
        (int left, int top, int right, int bottom) newClient)
    {
        if (!IsValidRect(oldClient) || !IsValidRect(newClient))
            return WVR_REDRAW;

        // USER32's retained composition image must use the same stationary
        // edges as the renderer. Invalidating that image with WVR_REDRAW can
        // briefly expose the desktop before the new client clip is published.
        // Framework layout/render invalidation is still requested separately.
        bool fixedRight = newClient.right == oldClient.right && newClient.left != oldClient.left;
        bool fixedBottom = newClient.bottom == oldClient.bottom && newClient.top != oldClient.top;
        return (fixedRight ? WVR_ALIGNRIGHT : WVR_ALIGNLEFT) |
               (fixedBottom ? WVR_ALIGNBOTTOM : WVR_ALIGNTOP);
    }

    private void UpdateLiveResizeImagePreservation(nint windowPosition)
    {
        if (!_isSizing || windowPosition == nint.Zero ||
            RenderTarget is not { Backend: RenderBackend.D3D12, IsCompositionTarget: true })
            return;

        var position = Marshal.PtrToStructure<LiveResizeWindowPosition>(windowPosition);
        if ((position.Flags & SWP_NOSIZE) != 0)
            return;

        if (_suppressNativeCaptionForLiveResize)
        {
            // With the native caption absent, retain the existing client image
            // using NCCALCSIZE's stationary-edge alignment until the new frame.
            position.Flags &= ~SWP_NOCOPYBITS;
            Marshal.StructureToPtr(position, windowPosition, false);
            return;
        }

        // The compositor follows the stationary edge itself. Copying the old
        // HWND bitmap over it during SetWindowPos can expose a shifted native
        // caption and a wide strip of stale pixels before the next GPU frame.
        position.Flags |= SWP_NOCOPYBITS;
        Marshal.StructureToPtr(position, windowPosition, false);
    }

    private void PrepareLiveResizeBackground()
    {
        if (RenderTarget?.Backend != RenderBackend.D3D12 || Handle == 0 || _isClosing ||
            (GetWindowLong(Handle, GWL_EXSTYLE) & WS_EX_NOREDIRECTIONBITMAP) != 0)
            return;

        // Seed the GDI background for HWNDs that still use redirection. The
        // compositor can anchor the displayed frame without a synchronous redraw.
        nint backgroundDc = GetDC(Handle);
        try { EraseBackgroundToWindowColor(backgroundDc); }
        finally { if (backgroundDc != nint.Zero) _ = ReleaseDC(Handle, backgroundDc); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LiveResizeWindowPosition
    {
        public nint Window;
        public nint InsertAfter;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public uint Flags;
    }
}
